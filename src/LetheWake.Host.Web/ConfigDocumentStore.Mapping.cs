using System.Text.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;

namespace LetheWake.Host.Web;

/// <summary>
/// W3-05 mapping persistence. The complete desired per-column override list is written through the
/// same guarded, serialized, atomic configuration path as every other editor (daemon/web busy guard,
/// config-disk version check, target locks, unfinished-work guard and atomic temp-file move).
/// V1 documents are merged into their original raw JSON so unknown fields survive; V2 documents are
/// cloned field-for-field and only Pipeline.MappingOverrides is replaced/removed.
/// </summary>
public sealed partial class ConfigDocumentStore
{
    internal sealed record MappingSaveOutcome(string ConfigVersion, string TableName, IReadOnlyList<MappingOverride> Overrides);

    private static readonly JsonSerializerOptions s_mappingNodeOptions = new();

    /// <summary>
    /// Persists the complete desired <c>MappingOverrides</c> list for one table and returns the exact
    /// content-addressed version of the written configuration. Callers must have validated the
    /// overrides through the numeric resolver and DDL type validator before calling this method.
    /// </summary>
    internal async Task<MappingSaveOutcome> SaveMappingAsync(string tableName, string expectedVersion,
        IReadOnlyList<MappingOverride> overrides, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedVersion);
        ArgumentNullException.ThrowIfNull(overrides);
        var desired = overrides.ToArray();
        return await WriteAsync(current =>
        {
            var table = current.Tables.FirstOrDefault(t => t.Name.Equals(tableName, StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException("table_not_found");
            var next = ApplyMappingOverrides(current, table, desired);
            var version = new HostConfiguration(next).Version;
            return (next, new MappingSaveOutcome(version, table.Name, desired));
        }, ct, expectedVersion);
    }

    internal Task<bool> SaveVerificationAsync(string name, string expectedVersion, VerificationPolicy policy,
        CancellationToken ct) => WriteAsync(current =>
    {
        var table = current.Tables.Single(t => t.Name == name);
        if (current.DocumentV2 is JsonObject document)
        {
            var clone = document.DeepClone().AsObject();
            var pipeline = FindV2Pipeline(clone, table.PipelineId) ?? throw new KeyNotFoundException("table_not_found");
            var key = FindJsonKey(pipeline, "Verification") ?? "Verification";
            var node = pipeline[key] as JsonObject ?? new JsonObject();
            var options = new JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
            foreach (var pair in JsonSerializer.SerializeToNode(policy, options)!.AsObject())
                node[FindJsonKey(node, pair.Key) ?? pair.Key] = pair.Value?.DeepClone();
            if (node.Parent == null) pipeline[key] = node;
            return (ConfigDocument.Parse(clone.ToJsonString(), _configFilePath) with { DocumentV2 = clone }, true);
        }
        return (current with { Tables = current.Tables.Select(t => t.Name == name ? t with { Verification = policy } : t).ToList() }, true);
    }, ct, expectedVersion);

    private LetheWakeConfig ApplyMappingOverrides(LetheWakeConfig current, TableSyncConfig table,
        IReadOnlyList<MappingOverride> overrides)
    {
        if (current.DocumentV2 is JsonObject document)
        {
            var clone = document.DeepClone().AsObject();
            var pipeline = FindV2Pipeline(clone, table.PipelineId)
                ?? throw new KeyNotFoundException("table_not_found");
            var existingKey = FindJsonKey(pipeline, "MappingOverrides");
            if (overrides.Count == 0)
            {
                if (existingKey is not null)
                {
                    pipeline.Remove(existingKey);
                }
            }
            else
            {
                var array = JsonSerializer.SerializeToNode(overrides, s_mappingNodeOptions)!.AsArray();
                if (existingKey is not null)
                {
                    pipeline[existingKey] = array;
                }
                else
                {
                    pipeline["MappingOverrides"] = array;
                }
            }

            // Parse validates the complete raw document and keeps every unknown field/node intact.
            var parsed = ConfigDocument.Parse(clone.ToJsonString(), _configFilePath);
            return parsed with { DocumentV2 = clone };
        }

        // V1: WriteAsync merges this typed change into the original raw document via MergeV1.
        // An empty list removes the MappingOverrides property; unknown fields and env references stay.
        var tables = new List<TableSyncConfig>(current.Tables.Count);
        foreach (var item in current.Tables)
        {
            tables.Add(item.Name.Equals(table.Name, StringComparison.OrdinalIgnoreCase)
                ? item with { MappingOverrides = overrides.ToList() }
                : item);
        }

        return current with { Tables = tables };
    }

    private static JsonObject? FindV2Pipeline(JsonObject document, string? pipelineId)
    {
        if (string.IsNullOrWhiteSpace(pipelineId) || FindJsonProperty(document, "Pipelines") is not JsonArray pipelines)
        {
            return null;
        }

        foreach (var node in pipelines)
        {
            if (node is not JsonObject item)
            {
                continue;
            }

            var id = FindJsonProperty(item, "PipelineId");
            if (id is null)
            {
                continue;
            }

            if (string.Equals(id.ToString(), pipelineId, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
        }

        return null;
    }

    private static JsonNode? FindJsonProperty(JsonObject obj, string name)
    {
        foreach (var pair in obj)
        {
            if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private static string? FindJsonKey(JsonObject obj, string name)
    {
        foreach (var pair in obj)
        {
            if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Key;
            }
        }

        return null;
    }
}
