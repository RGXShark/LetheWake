using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Planning;
using LetheWake.Core.Transforms;
using LetheWake.Core.Translation;

namespace LetheWake.Core.Plugins;

/// <summary>One action matrix for the daemon, CLI, direct API and task queue. No connection is
/// opened while listing providers or compiling a static plan.</summary>
public static class PlanCompiler
{
    private static readonly string[] s_actions =
    [
        "check", "describe", "preview", "ddl", "sync-full", "sync-inc",
        "inspect-readonly", "inspect-heal", "heal-partition", "refresh-mv",
        "wide-run", "wide-deploy", "wide-recreate"
    ];

    public static string SourceId(LetheWakeConfig config, TableSyncConfig table) =>
        config.Connections.TryGetValue(table.SourceName, out var c) ? c.ProviderId
            : config.Sources.TryGetValue(table.SourceName, out var source) ? BuiltInIds.ForSource(source.Kind)
            : throw new ArgumentException($"source_missing: {table.SourceName}");

    public static string TargetId(LetheWakeConfig config, TableSyncConfig table) =>
        table.TargetName is null ? BuiltInIds.Doris : config.Connections.TryGetValue(table.TargetName, out var c)
            ? c.ProviderId : throw new ArgumentException("target_missing");

    public static IReadOnlyList<PlanAction> Actions(LetheWakeConfig config, TableSyncConfig table, IConnectorRegistry registry)
    {
        try
        {
            var source = registry.Resolve("source", SourceId(config, table));
            var target = registry.Resolve("sink", TargetId(config, table));
            ValidateProviders(config, table, registry, source, target);
            var s = source.Descriptor;
            var t = target.Descriptor;
            var filtering = table.Transforms.Any(x => registry.Resolve("transform", x.ProviderId).Descriptor.Has("filter"));
            var writing = t.Has("write") && t.Has("verify") && s.Has("describe") &&
                (!s.Has("delete") || s.Id == BuiltInIds.Oracle && table.IncrementalStrategy != IncrementalStrategy.OracleMlog || t.Has("delete"))
                && (!filtering || s.Has("appendOnly") || t.Has("delete"))
                && (s.Has("appendOnly") || t.Has("upsert"));
            var partition = !string.IsNullOrWhiteSpace(table.PartitionColumn) && s.Has("partition")
                && (table.Transforms.Count == 0 || table.ChecksumColumns.Count > 0 || !string.IsNullOrWhiteSpace(table.ChecksumNumericColumn))
                && t.Has("inspect") && source is BuiltInSource or IPartitionSourceConnector
                && target is BuiltInTarget or IInspectableSinkConnector;
            var strategy = table.StrategyId ?? table.IncrementalStrategy.ToString();
            return s_actions.Select(action =>
            {
                var available = action switch
                {
                    "check" => true,
                    "describe" => s.Has("describe"),
                    "preview" => s.Has("preview") && s.Has("describe"),
                    "ddl" => t.Has("ddl") && s.Has("describe"),
                    "sync-full" => writing && s.Has("full"),
                    "sync-inc" => writing && strategy != "full" && s.Has(strategy),
                    "inspect-readonly" => partition,
                    "inspect-heal" or "heal-partition" => partition && writing && t.Has("repair") &&
                        target is BuiltInTarget or IRepairableSinkConnector,
                    "refresh-mv" => t.Has("refresh") && target is BuiltInTarget,
                    "wide-run" or "wide-deploy" or "wide-recreate" => t.Has("script") && target is BuiltInTarget,
                    _ => false
                };
                return new PlanAction(action, available, available ? null : "plugin_capability_unsupported");
            }).ToList();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return s_actions.Select(a => new PlanAction(a, false, ex.Message.Split(':')[0])).ToList();
        }
    }

    public static void Require(LetheWakeConfig config, TableSyncConfig table, IConnectorRegistry registry, string action)
    {
        var result = Actions(config, table, registry).FirstOrDefault(x => x.Action == action);
        if (result?.Allowed != true)
            throw new InvalidOperationException($"{result?.ReasonCode ?? "plugin_capability_unsupported"}: {action}");
    }

    public static void Validate(LetheWakeConfig config, TableSyncConfig table, IConnectorRegistry registry)
    {
        _ = TablePlan.Create(config, table);
        var src = registry.Resolve("source", SourceId(config, table));
        var dst = registry.Resolve("sink", TargetId(config, table));
        ValidateProviders(config, table, registry, src, dst);
        // A read-only deployment may legitimately offer only metadata, preview or reconciliation.
        // Every mutation is gated again at the actual execution entry.
        if (!src.Descriptor.Has("describe") && !src.Descriptor.Has("partition"))
            throw new InvalidOperationException("plugin_capability_unsupported: describe");
        if (config.Inspection.AutoHealOnMismatch && !string.IsNullOrWhiteSpace(table.PartitionColumn))
            Require(config, table, registry, "inspect-heal");
    }

    private static void ValidateProviders(LetheWakeConfig config, TableSyncConfig table, IConnectorRegistry registry,
        IProvider src, IProvider dst)
    {
        if (config.DocumentV2 is not null)
        {
            ValidateConnection(config.Connections[table.SourceName], src);
            ValidateConnection(config.Connections[table.TargetName!], dst);
        }
        var usesExternal = src is not BuiltInSource || dst is not BuiltInTarget ||
            table.Transforms.Any(x => !x.ProviderId.StartsWith("lethewake.", StringComparison.Ordinal));
        if (usesExternal && registry is ICatalogStatus { RestartRequired: true })
            throw new InvalidOperationException("plugin_restart_required");
        foreach (var spec in table.Transforms)
        {
            var t = registry.Resolve("transform", spec.ProviderId);
            if (spec.ProviderId.StartsWith("lethewake.", StringComparison.Ordinal))
            {
                if (spec.SemanticVersion != 1 || spec.OptionsVersion != 1)
                    throw new InvalidOperationException("plugin_contract_incompatible");
                // Static plan validation must not invoke plugin code or open a connection.
                foreach (var field in t.Descriptor.Fields)
                    if (field.Required && !spec.Options.TryGetProperty(field.Name, out _))
                        throw new InvalidOperationException("transform_option_required");
            }
            else PluginOptions.Validate(t.Descriptor, spec.Options, spec.SemanticVersion, spec.OptionsVersion);
            if (table.PurgeOracleMlogAfterSync && t.Descriptor.Has("filter"))
                throw new InvalidOperationException("mlog_filter_purge_unsupported");
        }
        if (dst is not BuiltInTarget && (table.DownstreamMaterializedViews.Count > 0 ||
            config.WideTables.Any(w => w.UpstreamTables.Contains(table.Name, StringComparer.OrdinalIgnoreCase))))
            throw new InvalidOperationException("plugin_downstream_unsupported");
        if (src is ISourceConnector && table.Initialization is not (InitializationMode.RequireFull or InitializationMode.FromNow))
            throw new InvalidOperationException("invalid_initial_position");
        if (table.StrategyId == "full" && table.Initialization != InitializationMode.RequireFull)
            throw new InvalidOperationException("invalid_initial_position");
        if (table.StrategyId is { } strategy && strategy != "full" && !src.Descriptor.Has(strategy))
            throw new InvalidOperationException("plugin_capability_unsupported: strategy");
    }

    private static void ValidateConnection(PluginConnection conn, IProvider provider)
    {
        if (provider is BuiltInTarget or BuiltInSource)
        {
            if (conn.SemanticVersion != 1 || conn.OptionsVersion != 1) throw new InvalidOperationException("plugin_contract_incompatible");
            return;
        }
        PluginOptions.Validate(provider.Descriptor, conn.Options, conn.SemanticVersion, conn.OptionsVersion);
    }

    public static async Task TestConnectionAsync(LetheWakeConfig config, string connectionName,
        IConnectorRegistry registry, CancellationToken ct)
    {
        var conn = config.Connections[connectionName];
        if (!conn.ProviderId.StartsWith("lethewake.", StringComparison.Ordinal) && registry is ICatalogStatus { RestartRequired: true })
            throw new InvalidOperationException("plugin_restart_required");
        var provider = registry.Resolve(conn.Role, conn.ProviderId);
        ValidateConnection(conn, provider);
        switch (provider)
        {
            case BuiltInSource source:
                await source.Adapter.TestConnectionAsync(config.Sources[connectionName], ct);
                break;
            case BuiltInTarget target:
                await target.Adapter.TestConnectionAsync(config.Doris, ct);
                break;
            case ISourceConnector source:
                await using (var session = source.Open(conn with { ReadDialect = SourceDialect.Instance }))
                    await session.TestConnectionAsync(ct);
                break;
            case ISinkConnector target:
                await using (var session = target.Open(conn)) await session.TestConnectionAsync(ct);
                break;
            default: throw new InvalidOperationException("plugin_capability_unsupported");
        }
    }

    public static string Ddl(LetheWakeConfig config, TableSyncConfig table, TableSchema schema, IConnectorRegistry registry)
    {
        Require(config, table, registry, "ddl");
        var source = registry.Resolve("source", SourceId(config, table));
        var target = registry.Resolve("sink", TargetId(config, table));
        using var chain = CompileChain(table, schema, registry, source, target);
        var output = chain?.OutputTable ?? table;
        var shape = chain?.OutputSchema ?? schema;
        return target switch
        {
            BuiltInTarget => DorisSqlWriter.WriteCreateTableDdl(config.Doris.Database, output, shape),
            ITargetSchema ddl => ddl.CreateTableDdl(table.TargetTable, shape, TargetKey.Resolve(output, shape)),
            _ => throw new InvalidOperationException("plugin_capability_unsupported: ddl")
        };
    }

    internal static TransformChain? CompileChain(TableSyncConfig table, TableSchema? schema, IConnectorRegistry registry,
        IProvider source, IProvider target)
    {
        if (table.Transforms.Count == 0) return null;
        if (schema is null) throw new InvalidOperationException("transform_schema_required");
        var projected = schema with { Columns = SchemaFingerprint.Project(schema, table),
            Fingerprint = SchemaFingerprint.ComputeProjection(schema, table) };
        return TransformChain.Compile(table, projected, registry, source.Descriptor.Has("appendOnly"), target.Descriptor.Has("delete"));
    }

    internal static string? Binding(LetheWakeConfig config, TableSyncConfig table, IConnectorRegistry registry,
        string? outputFingerprint)
    {
        if (table.Transforms.Count == 0 && SourceId(config, table) is BuiltInIds.MySql or BuiltInIds.Oracle
            && TargetId(config, table) == BuiltInIds.Doris) return null;
        string Key(string role, string id) => registry.Entries.Single(e =>
            e.Descriptor.Role == role && e.Descriptor.Id == id).Digest;
        return TablePlan.Hash(new
        {
            Protocol = 1, Output = outputFingerprint,
            Source = Key("source", SourceId(config, table)), Target = Key("sink", TargetId(config, table)),
            Transforms = table.Transforms.Select(t => Key("transform", t.ProviderId)),
            table.BatchRowCount, table.MaxBatchBytes, table.Parallelism, table.WriteParallelism
        });
    }
}
