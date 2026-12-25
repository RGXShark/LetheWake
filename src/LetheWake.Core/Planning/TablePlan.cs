using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Plugins;
using LetheWake.Core.Translation;

namespace LetheWake.Core.Planning;

public sealed record TablePlan(PipelineIdentity Identity, string SourceKey)
{
    internal static string LayoutHashFor(TableSyncConfig input, TableSyncConfig output, bool reconcileExisting) =>
        TablePlan.Hash(new
        {
            Encoding = 1,
            input.BatchRowCount,
            input.MaxBatchBytes,
            input.Parallelism,
            input.WriteParallelism,
            Input = input.Columns,
            Output = output.Columns,
            ReconcileExisting = reconcileExisting
        });

    public string PipelineId => Identity.PipelineId;
    public string MappingHash => Identity.MappingHash;
    public string TargetKey => Identity.TargetKey;

    public static TablePlan Create(LetheWakeConfig config, TableSyncConfig table)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(config.ProjectName);
        ArgumentException.ThrowIfNullOrWhiteSpace(table.Name);
        var externalSource = config.Connections.TryGetValue(table.SourceName, out var input)
            && input.ProviderId is not (BuiltInIds.MySql or BuiltInIds.Oracle);
        var externalTarget = table.TargetName is not null && PlanCompiler.TargetId(config, table) != BuiltInIds.Doris;
        if (!config.Sources.TryGetValue(table.SourceName, out var source) && !externalSource)
        {
            throw new ArgumentException($"source_missing: {table.SourceName}");
        }

        NameGuard.ValidateIdentifier(table.SourceTable, "source table");
        NameGuard.ValidateIdentifier(table.TargetTable, "target table");
        if (!externalTarget) NameGuard.ValidateIdentifier(config.Doris.Database, "database");
        var limits = config.Limits;
        if (table.Parallelism < 1 || table.WriteParallelism < 1 || table.BatchRowCount < 1 ||
            table.MaxBatchBytes < 1 || table.LookbackSeconds < 0 || config.Inspection.ColdDaysPerRun < 1 ||
            limits.MaxConcurrentTables < 1 || limits.MaxReadersPerSource < 1 || limits.MaxWriters < 1 ||
            limits.BufferBudgetMiB is < 1 or > 1048576 || !Enum.IsDefined(table.Initialization) ||
            !Enum.IsDefined(table.IncrementalStrategy) || (!externalSource && !Enum.IsDefined(source!.Kind)))
        {
            throw new ArgumentException("invalid_pipeline_limits");
        }

        var mlog = table.IncrementalStrategy == IncrementalStrategy.OracleMlog;
        if (mlog && (externalSource || source!.Kind != SourceKind.Oracle || string.IsNullOrWhiteSpace(table.OracleMlogTable) ||
            table.MlogMaxBatchRows is <= 0 || (table.PurgeOracleMlogAfterSync && !table.DedicatedOracleMlog)))
        {
            throw new ArgumentException("invalid_mlog_configuration");
        }

        if ((table.Initialization == InitializationMode.FromTime && (mlog || table.InitialTime is null)) ||
            (table.Initialization == InitializationMode.FromSequence && (!mlog || table.InitialSequence is null or < 0)) ||
            (table.Initialization == InitializationMode.FromNow && mlog))
        {
            throw new ArgumentException("invalid_initial_position");
        }

        var cluster = string.IsNullOrWhiteSpace(config.Doris.ClusterId)
            ? $"{config.Doris.QueryHost.Trim().ToLowerInvariant()}:{config.Doris.QueryPort}"
            : config.Doris.ClusterId.Trim();
        var target = Hash(new { cluster, db = config.Doris.Database.ToUpperInvariant(), table = table.TargetTable.ToUpperInvariant() });
        if (externalTarget)
        {
            var destination = config.Connections[table.TargetName!];
            // A separate connector may address the very same database as an official adapter.
            // Reuse the official physical key when an explicit database namespace is supplied.
            var database = destination.Options.EnumerateObject()
                .FirstOrDefault(p => p.Name.Equals("Database", StringComparison.OrdinalIgnoreCase)).Value;
            target = database.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(database.GetString())
                ? Hash(new { cluster = destination.InstanceId, db = database.GetString()!.ToUpperInvariant(), table = table.TargetTable.ToUpperInvariant() })
                : Hash(new { cluster = destination.InstanceId, table = table.TargetTable.ToUpperInvariant() });
        }
        var (instance, owner) = externalSource ? (input!.InstanceId, null) : SourceIdentity(source!, table.SourceName);
        var sourceKey = externalSource ? Hash(new { instance }) : Hash(new { source!.Kind, instance });
        // Keep the original object shape (and therefore every golden hash) for an empty override list.
        // Only the non-empty branch adds the canonical override projection to the hash input.
        var canonicalOverrides = CanonicalMappingOverrides(table.MappingOverrides);
        var mapping = canonicalOverrides is null
            ? Hash(new
            {
                sourceKey, Owner = string.IsNullOrWhiteSpace(table.SourceSchema) ? owner : table.SourceSchema,
                table.SourceTable, target, config.Doris.Database, table.TargetTable,
                Endpoints = string.IsNullOrWhiteSpace(config.Doris.ClusterId)
                    ? new[] { config.Doris.FeHttpEndpoints, config.Doris.DirectToBe ? config.Doris.BeHttpEndpoints : null }
                    : null,
                table.PrimaryKeys, table.PartitionColumn, table.Columns, table.IncrementalStrategy, table.UpdateTimeColumn,
                Log = mlog ? table.OracleMlogTable : null
            })
            : Hash(new
            {
                sourceKey, Owner = string.IsNullOrWhiteSpace(table.SourceSchema) ? owner : table.SourceSchema,
                table.SourceTable, target, config.Doris.Database, table.TargetTable,
                Endpoints = string.IsNullOrWhiteSpace(config.Doris.ClusterId)
                    ? new[] { config.Doris.FeHttpEndpoints, config.Doris.DirectToBe ? config.Doris.BeHttpEndpoints : null }
                    : null,
                table.PrimaryKeys, table.PartitionColumn, table.Columns, table.IncrementalStrategy, table.UpdateTimeColumn,
                Log = mlog ? table.OracleMlogTable : null,
                MappingOverrides = canonicalOverrides
            });
        // Preserve the original hash for a V1 pipeline and its equivalent V2 projection.
        if (externalSource || externalTarget || table.Transforms.Count != 0 || table.StrategyId == "full")
        {
            var dest = externalTarget ? config.Connections[table.TargetName!] : null;
            mapping = canonicalOverrides is null
                ? Hash(new
                {
                    Format = 2, sourceKey, Owner = string.IsNullOrWhiteSpace(table.SourceSchema) ? owner : table.SourceSchema,
                    table.SourceTable, target, table.TargetTable, table.PrimaryKeys, table.PartitionColumn, table.Columns,
                    Strategy = table.StrategyId ?? table.IncrementalStrategy.ToString(), table.UpdateTimeColumn,
                    Log = mlog ? table.OracleMlogTable : null,
                    Source = externalSource ? ProviderIdentity(input!) : (object)BuiltInIds.ForSource(source!.Kind),
                    Target = externalTarget ? ProviderIdentity(dest!) : new { config.Doris.Database, Endpoints =
                        string.IsNullOrWhiteSpace(config.Doris.ClusterId) ?
                            new[] { config.Doris.FeHttpEndpoints, config.Doris.DirectToBe ? config.Doris.BeHttpEndpoints : null } : null },
                    Transforms = table.Transforms.Select(t => new { t.ProviderId, t.SemanticVersion, Options = Canonical(t.Options) })
                })
                : Hash(new
                {
                    Format = 2, sourceKey, Owner = string.IsNullOrWhiteSpace(table.SourceSchema) ? owner : table.SourceSchema,
                    table.SourceTable, target, table.TargetTable, table.PrimaryKeys, table.PartitionColumn, table.Columns,
                    Strategy = table.StrategyId ?? table.IncrementalStrategy.ToString(), table.UpdateTimeColumn,
                    Log = mlog ? table.OracleMlogTable : null,
                    Source = externalSource ? ProviderIdentity(input!) : (object)BuiltInIds.ForSource(source!.Kind),
                    Target = externalTarget ? ProviderIdentity(dest!) : new { config.Doris.Database, Endpoints =
                        string.IsNullOrWhiteSpace(config.Doris.ClusterId) ?
                            new[] { config.Doris.FeHttpEndpoints, config.Doris.DirectToBe ? config.Doris.BeHttpEndpoints : null } : null },
                    Transforms = table.Transforms.Select(t => new { t.ProviderId, t.SemanticVersion, Options = Canonical(t.Options) }),
                    MappingOverrides = canonicalOverrides
                });
        }
        var id = string.IsNullOrWhiteSpace(table.PipelineId) ? table.Name : table.PipelineId.Trim();
        return new TablePlan(new PipelineIdentity(config.ProjectName, id, mapping, target, table.Name), sourceKey);
    }

    private static object ProviderIdentity(PluginConnection connection) => new
    {
        connection.ProviderId, connection.InstanceId, connection.SemanticVersion, Options = Canonical(connection.Options, true)
    };

    private sealed record CanonicalMappingOverride(string SourceColumn, string? TargetType, int? Precision, int? Scale,
        bool Confirmed);

    private static CanonicalMappingOverride[]? CanonicalMappingOverrides(IReadOnlyList<MappingOverride> overrides) =>
        overrides.Count == 0
            ? null
            : overrides
                .OrderBy(o => o.SourceColumn, StringComparer.Ordinal)
                .ThenBy(o => o.TargetType, StringComparer.Ordinal)
                .ThenBy(o => o.Precision)
                .ThenBy(o => o.Scale)
                .ThenBy(o => o.Confirmed)
                .Select(o => new CanonicalMappingOverride(o.SourceColumn, o.TargetType, o.Precision, o.Scale,
                    o.Confirmed))
                .ToArray();

    private static object? Canonical(JsonElement node, bool connection = false) => node.ValueKind switch
    {
        JsonValueKind.Object => node.EnumerateObject()
            .Where(p => !connection || !PluginOptions.IsCredentialReference(p.Name))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(p => p.Name, p => Canonical(p.Value, connection), StringComparer.Ordinal),
        JsonValueKind.Array => node.EnumerateArray().Select(n => Canonical(n, connection)).ToArray(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => node
    };

    internal static string Hash<T>(T value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static (string Instance, string? Owner) SourceIdentity(SourceConnectionConfig source, string alias)
    {
        var raw = string.IsNullOrWhiteSpace(source.ConnectionStringEnv)
            ? source.ConnectionString : Security.LocalCredentialStore.Read(source.ConnectionStringEnv, Security.LocalCredentialStore.SourceScope(source));
        if (string.IsNullOrWhiteSpace(raw)) return (source.InstanceId ?? source.ConnectionStringEnv ?? alias, null);

        // Never put credentials or the complete connection string into a checkpoint or log.
        var builder = new DbConnectionStringBuilder { ConnectionString = raw };
        string? Get(params string[] names)
        {
            foreach (var name in names)
            {
                if (builder.TryGetValue(name, out var value)) return value.ToString()?.Trim();
            }
            return null;
        }

        var host = Get("Data Source", "DataSource", "Server", "Host", "Address", "Network Address");
        var database = Get("Database", "Initial Catalog");
        var owner = source.Kind == SourceKind.Oracle ? Get("User Id", "UserID", "Uid") : database;
        var instance = string.IsNullOrWhiteSpace(source.InstanceId)
            ? Hash(new { host, port = Get("Port"), alias = host is null ? alias : null })
            : source.InstanceId.Trim();
        return (instance, owner);
    }
}
