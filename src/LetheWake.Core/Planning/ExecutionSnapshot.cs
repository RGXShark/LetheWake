using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;

namespace LetheWake.Core.Planning;

/// <summary>
/// One content-frozen, immutable view of an already parsed <see cref="LetheWakeConfig"/>. It is the single
/// trusted boundary from which a pipeline's plan, identity, physical target and target scope are derived
/// (W1-01). All mutable graph nodes (dictionaries, lists, <see cref="JsonElement"/> values and
/// <see cref="JsonObject"/> documents) are deep-cloned at creation time, and every binding is computed
/// eagerly against the frozen copy. Mutating the caller's config or table objects afterwards can therefore
/// never change a snapshot's content, identity or target.
/// </summary>
/// <remarks>
/// Do not create a new snapshot in the middle of an execution window to "refresh" a binding: a reload is a
/// new snapshot and must be compared with the old one through <see cref="ExecutionBindingRules.Check"/>.
/// The snapshot deliberately never derives an expected identity or target from pending evidence.
/// </remarks>
public sealed class ExecutionSnapshot
{
    private readonly ExecutionPlanBinding[] _bindings;
    private readonly ReadOnlyCollection<ExecutionPlanBinding> _bindingView;
    private readonly ReadOnlyCollection<string> _tableNameView;
    private readonly LetheWakeConfig _frozen;

    private ExecutionSnapshot(LetheWakeConfig frozen, ExecutionPlanBinding[] bindings, string fingerprint)
    {
        _frozen = frozen;
        _bindings = bindings;
        ProjectName = frozen.ProjectName;
        SnapshotFingerprint = fingerprint;
        _bindingView = Array.AsReadOnly(_bindings);
        _tableNameView = Array.AsReadOnly(_bindings.Select(b => b.TableName).ToArray());
        foreach (var binding in _bindings)
        {
            binding.Attach(this);
        }
    }

    /// <summary>Project name of the frozen configuration.</summary>
    public string ProjectName { get; }

    /// <summary>
    /// SHA-256 (lowercase hex) over the ordered set of derived bindings (table index and name, identity
    /// tuple, expected target fields and the canonical target scope). It identifies binding-equivalent
    /// snapshots; it intentionally excludes credentials and unrelated configuration such as alert or log
    /// settings, so a legal credential rotation leaves it unchanged. It is <b>not</b> a recovery gate:
    /// compare persisted identities with <see cref="ExecutionBindingRules.Check"/> instead.
    /// </summary>
    public string SnapshotFingerprint { get; }

    public int TableCount => _bindings.Length;

    /// <summary>Table names in the frozen configuration order.</summary>
    public IReadOnlyList<string> TableNames => _tableNameView;

    /// <summary>All derived bindings, one per frozen table and in configuration order.</summary>
    public IReadOnlyList<ExecutionPlanBinding> Bindings => _bindingView;

    /// <summary>
    /// Deep-freezes <paramref name="config"/> and derives every table binding from the same frozen copy.
    /// Duplicate table names are rejected because <see cref="Bind(string)"/> must stay unambiguous.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="config"/> is null.</exception>
    /// <exception cref="ArgumentException">The configuration is invalid or has duplicate table names.</exception>
    public static ExecutionSnapshot Create(LetheWakeConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var frozen = Freeze(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(frozen.ProjectName);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < frozen.Tables.Count; index++)
        {
            var table = frozen.Tables[index];
            if (string.IsNullOrWhiteSpace(table.Name) || !seen.Add(table.Name))
            {
                throw new ArgumentException($"duplicate_table: {table.Name}");
            }
        }

        var data = new BindingData[frozen.Tables.Count];
        for (var index = 0; index < frozen.Tables.Count; index++)
        {
            var table = frozen.Tables[index];
            // TablePlan.Create and BatchEvidenceTarget.FromConfig run against the frozen copy only.
            // The original hash algorithm of TablePlan is untouched.
            var plan = TablePlan.Create(frozen, table);
            var target = BatchEvidenceTarget.FromConfig(plan.Identity, frozen, table);
            data[index] = new BindingData(index, table.Name, plan, target, ComputeTargetScope(target));
        }

        var fingerprint = ComputeFingerprint(frozen.ProjectName, data);
        var bindings = data.Select(d => new ExecutionPlanBinding(d.Index, d.TableName, d.Plan, d.Target, d.TargetScope))
            .ToArray();
        var snapshot = new ExecutionSnapshot(frozen, bindings, fingerprint);
        return snapshot;
    }

    /// <summary>Selects a frozen table by its stable configuration position.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="tableIndex"/> is outside the snapshot.</exception>
    public ExecutionPlanBinding Bind(int tableIndex)
    {
        if ((uint)tableIndex >= (uint)_bindings.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(tableIndex));
        }

        return _bindings[tableIndex];
    }

    /// <summary>Selects a frozen table by its exact (ordinal) logical table name.</summary>
    /// <exception cref="ArgumentException">No frozen table has that name.</exception>
    public ExecutionPlanBinding Bind(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        foreach (var binding in _bindings)
        {
            if (string.Equals(binding.TableName, tableName, StringComparison.Ordinal))
            {
                return binding;
            }
        }

        throw new ArgumentException($"snapshot_table_missing: {tableName}");
    }

    /// <summary>
    /// Convenience overload for callers that already hold a table object. Only <see cref="TableSyncConfig.Name"/>
    /// is used to select the frozen binding; every value (identity, mapping, target, scope) still comes from
    /// this snapshot, never from the supplied object.
    /// </summary>
    public ExecutionPlanBinding Bind(TableSyncConfig table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return Bind(table.Name);
    }

    /// <summary>
    /// A fresh deep copy of the frozen configuration. Mutating the returned object (including its lists,
    /// dictionaries and JSON nodes) cannot change this snapshot or any of its bindings.
    /// </summary>
    public LetheWakeConfig GetConfigCopy() => Freeze(_frozen);

    /// <summary>A fresh deep copy of one frozen table configuration.</summary>
    public TableSyncConfig GetTableCopy(int tableIndex)
    {
        if ((uint)tableIndex >= (uint)_bindings.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(tableIndex));
        }

        return CloneTable(_frozen.Tables[tableIndex]);
    }

    private static string ComputeTargetScope(BatchEvidenceTarget target)
    {
        if (!string.IsNullOrWhiteSpace(target.TargetScope))
        {
            return target.TargetScope!;
        }

        var digest = TablePlan.Hash(new
        {
            kind = "database",
            instance = target.TargetInstance,
            database = target.TargetDatabase,
            table = target.TargetTable
        });
        return "database:" + digest;
    }

    private static string ComputeFingerprint(string projectName, BindingData[] data) => TablePlan.Hash(new
    {
        project = projectName,
        tables = data.Select(d => new
        {
            index = d.Index,
            table = d.TableName,
            project = d.Plan.Identity.ProjectName,
            pipeline = d.Plan.Identity.PipelineId,
            identityTable = d.Plan.Identity.TableName,
            mappingHash = d.Plan.Identity.MappingHash,
            targetKey = d.Plan.Identity.TargetKey,
            targetKind = (int)d.Target.TargetScopeKind,
            targetInstance = d.Target.TargetInstance,
            targetDatabase = d.Target.TargetDatabase,
            targetTable = d.Target.TargetTable,
            targetScope = d.TargetScope
        }).ToArray()
    });

    private sealed record BindingData(int Index, string TableName, TablePlan Plan, BatchEvidenceTarget Target,
        string TargetScope);

    // ----- deep freeze -------------------------------------------------------------------------------------

    private static LetheWakeConfig Freeze(LetheWakeConfig config) => config with
    {
        DocumentV1 = config.DocumentV1?.DeepClone() as JsonObject,
        DocumentV2 = config.DocumentV2?.DeepClone() as JsonObject,
        Connections = CloneConnections(config.Connections),
        Sources = CloneSources(config.Sources),
        // Every nested record instance is fresh as well, so no mutable object graph node is shared with the
        // caller. (All their properties are init-only scalars; the collections are cloned explicitly below.)
        Limits = config.Limits with { },
        Doris = config.Doris with { },
        Inspection = config.Inspection with { },
        Alerts = config.Alerts with { },
        Logging = config.Logging with { },
        Watchdog = config.Watchdog with { },
        Tables = config.Tables.Select(CloneTable).ToList(),
        WideTables = config.WideTables.Select(CloneWideTable).ToList()
    };

    private static Dictionary<string, SourceConnectionConfig> CloneSources(
        Dictionary<string, SourceConnectionConfig> source)
    {
        var copy = new Dictionary<string, SourceConnectionConfig>(source.Count, source.Comparer);
        foreach (var (name, connection) in source)
        {
            copy[name] = connection with { };
        }

        return copy;
    }

    private static WideTableConfig CloneWideTable(WideTableConfig wideTable) =>
        wideTable with { UpstreamTables = [.. wideTable.UpstreamTables] };

    private static Dictionary<string, PluginConnection> CloneConnections(Dictionary<string, PluginConnection> source)
    {
        var copy = new Dictionary<string, PluginConnection>(source.Count, source.Comparer);
        foreach (var (name, connection) in source)
        {
            copy[name] = connection with { Options = CloneElement(connection.Options) };
        }

        return copy;
    }

    private static TableSyncConfig CloneTable(TableSyncConfig table) => table with
    {
        Columns = [.. table.Columns],
        PrimaryKeys = [.. table.PrimaryKeys],
        ChecksumColumns = [.. table.ChecksumColumns],
        DownstreamMaterializedViews = [.. table.DownstreamMaterializedViews],
        MappingOverrides = [.. table.MappingOverrides],
        Transforms = table.Transforms.Select(t => t with { Options = CloneElement(t.Options) }).ToList(),
        ResolvedSchema = table.ResolvedSchema is { } schema ? schema with { Columns = [.. schema.Columns] } : null
    };

    /// <summary>Returns an independent copy: the value is no longer tied to the caller's JSON document.</summary>
    private static JsonElement CloneElement(JsonElement element) =>
        element.ValueKind == JsonValueKind.Undefined ? element : element.Clone();
}

/// <summary>
/// One pipeline binding derived from exactly one <see cref="Planning.ExecutionSnapshot"/>. The binding is
/// created only by the snapshot; callers cannot supply a foreign identity or target next to it. All its
/// values are derived from the frozen snapshot, so an execution never has to combine a persisted identity
/// with a freshly parsed config/table object.
/// </summary>
public sealed record ExecutionPlanBinding
{
    private ExecutionSnapshot? _snapshot;

    internal ExecutionPlanBinding(int tableIndex, string tableName, TablePlan plan, BatchEvidenceTarget expectedTarget,
        string targetScope)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(expectedTarget);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetScope);

        TableIndex = tableIndex;
        TableName = tableName;
        Plan = plan;
        ExpectedTarget = expectedTarget;
        TargetScope = targetScope;
    }

    /// <summary>The immutable snapshot this binding belongs to.</summary>
    public ExecutionSnapshot Snapshot => _snapshot
        ?? throw new InvalidOperationException("execution_binding_detached");

    public int TableIndex { get; }
    public string TableName { get; }

    /// <summary>The complete existing plan (identity + source key); its hash algorithm is unchanged.</summary>
    public TablePlan Plan { get; }

    public PipelineIdentity Identity => Plan.Identity;
    public string MappingHash => Plan.MappingHash;
    public string TargetKey => Plan.TargetKey;
    public string SourceKey => Plan.SourceKey;

    /// <summary>The trusted expected physical target, derived from the same frozen config as the identity.</summary>
    public BatchEvidenceTarget ExpectedTarget { get; }

    public BatchEvidenceTargetScopeKind TargetScopeKind => ExpectedTarget.TargetScopeKind;

    /// <summary>
    /// Canonical non-empty physical target scope. For plugin-native targets this is exactly
    /// <see cref="BatchEvidenceTarget.TargetScope"/> (<c>plugin:{provider}:{hash}</c>); for database targets it
    /// is <c>database:</c> followed by a SHA-256 over (instance, database, table). It never contains credentials.
    /// </summary>
    public string TargetScope { get; }

    /// <summary>Fingerprint of the snapshot's derived binding set (see <see cref="ExecutionSnapshot.SnapshotFingerprint"/>).</summary>
    public string SnapshotFingerprint => Snapshot.SnapshotFingerprint;

    /// <summary>Typed evidence stream scope for a complete label; never a suffix match.</summary>
    public BatchEvidenceStream Stream(string label) => BatchEvidenceStream.For(Identity, label);

    /// <summary>Compares a persisted binding reference against this binding (single adjudication rule).</summary>
    public ExecutionBindingCheck Check(ExecutionBindingReference? persisted) =>
        ExecutionBindingRules.Check(persisted, this);

    internal void Attach(ExecutionSnapshot snapshot)
    {
        if (_snapshot is not null && !ReferenceEquals(_snapshot, snapshot))
        {
            throw new InvalidOperationException("execution_binding_snapshot_conflict");
        }

        _snapshot = snapshot;
    }
}