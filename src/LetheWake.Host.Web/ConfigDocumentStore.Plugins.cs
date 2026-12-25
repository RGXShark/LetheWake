using System.Globalization;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Plugins;

namespace LetheWake.Host.Web;

public sealed partial class ConfigDocumentStore
{
    internal static IReadOnlyList<string> PipelineFields => s_pipelineFields;
    private static readonly string[] s_pipelineFields =
    [
        "Name", "PipelineId", "Source", "SourceSchema", "SourceTable", "Target", "TargetTable", "Strategy",
        "PrimaryKeys", "Columns", "ExpectedSchemaFingerprint", "PartitionColumn", "UpdateTimeColumn",
        "OracleMlogTable", "DedicatedOracleMlog", "PurgeOracleMlogAfterSync", "MlogMaxBatchRows", "LookbackSeconds",
        "Initialization", "InitialTime", "InitialSequence", "ChecksumNumericColumn", "ChecksumColumns",
        "Parallelism", "WriteParallelism", "BatchRowCount", "MaxBatchBytes", "DownstreamMaterializedViews", "Transforms"
    ];
    private static readonly string[] s_wideFields =
    [
        "Name", "Target", "Kind", "Description", "UpstreamTables", "PartitionColumn", "DistributedByColumn",
        "GracePeriodSeconds", "QuerySql"
    ];

    internal Task<string> EditV2Async(string resource, string? key, JsonObject? changes,
        string version, IConnectorRegistry registry, CancellationToken ct) =>
        WriteAsync(current =>
        {
            var (next, id) = PrepareV2(current, resource, key, changes, registry);
            return (next, id);
        }, ct, version);

    internal (LetheWakeConfig Config, string Key) PrepareV2(LetheWakeConfig current, string resource,
        string? key, JsonObject? changes, IConnectorRegistry registry)
    {
        var document = current.DocumentV2?.DeepClone().AsObject() ?? throw new InvalidOperationException("config_v2_required");
        if (resource is not ("connections" or "pipelines" or "wide-tables"))
            throw new ArgumentException("config_resource_invalid");

        var id = resource == "connections" ? EditConnection(document, key, changes, registry)
            : EditDefinition(document, resource == "pipelines", key, changes, registry);
        var next = ConfigDocument.Parse(document.ToJsonString(), _configFilePath);
        new HostConfiguration(next).Validate();
        foreach (var table in next.Tables)
        {
            if (resource == "connections" && (table.SourceName.Equals(id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(table.TargetName, id, StringComparison.OrdinalIgnoreCase))
                || resource == "pipelines" && table.PipelineId == id)
            {
                ValidateTable(table);
                PlanCompiler.Validate(next, table, registry);
            }
        }
        if (resource == "wide-tables" && changes is not null)
        {
            var wide = next.WideTables.Single(w => w.Name == id);
            ValidateWideTable(wide);
            registry.Resolve("sink", BuiltInIds.Doris);
            foreach (var name in wide.UpstreamTables)
            {
                var table = next.Tables.SingleOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (table is null || PlanCompiler.TargetId(next, table) != BuiltInIds.Doris)
                    throw new ArgumentException("wide_target_invalid");
                PlanCompiler.Require(next, table, registry, "wide-deploy");
            }
        }
        return (next, id);
    }

    private static string EditConnection(JsonObject document, string? key, JsonObject? changes, IConnectorRegistry registry)
    {
        if (document.At("Connections") is null) document.Set("Connections", new JsonObject());
        var all = document.At("Connections")!.AsObject();
        var name = key ?? changes?.Text("Name");
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("connection_name_required");
        var old = all.At(name)?.AsObject();
        if (key is not null && old is null) throw new KeyNotFoundException();
        if (key is null && old is not null) throw new InvalidOperationException("connection_duplicate");
        if (old is not null && PluginOptions.Available(registry, old.Text("Role").ToLowerInvariant(), old) is null)
            throw new InvalidOperationException("plugin_options_readonly");
        if (changes is null)
        {
            all.Remove(all.Key(name));
            return name;
        }

        CheckKeys(changes, ["Name", "Role", "ProviderId", "InstanceId", "Options", "OptionsVersion"]);
        var role = (changes.At("Role") is null ? old?.Text("Role") : changes.Text("Role"))?.ToLowerInvariant();
        if (role is not ("source" or "sink") || old is not null && !role.Equals(old.Text("Role"), StringComparison.OrdinalIgnoreCase) ||
            changes.At("Name") is not null && changes.Text("Name") != name) throw new ArgumentException("connection_identity_invalid");
        var item = old ?? new JsonObject();
        // CompressionMode is an append-only option of the built-in Doris target. Older plugin
        // descriptors do not declare it, so carry it outside their strict Options whitelist while
        // still validating the value and keeping every existing unknown V2 option intact.
        JsonObject effective = changes;
        JsonNode? compressionMode = null;
        bool replaceCompressionMode = false;
        if (role == "sink" &&
            (old?.Text("ProviderId") ?? changes.Text("ProviderId")) == BuiltInIds.Doris &&
            changes.At("Options") is JsonObject options &&
            options.Any(kv => kv.Key.Equals("CompressionMode", StringComparison.OrdinalIgnoreCase)))
        {
            effective = changes.DeepClone().AsObject()!;
            var clonedOptions = effective.At("Options")!.AsObject();
            var modeKey = clonedOptions.Key("CompressionMode");
            compressionMode = clonedOptions[modeKey]?.DeepClone();
            if (compressionMode is not null &&
                (compressionMode is not JsonValue value || !value.TryGetValue<string>(out var text) ||
                 text is not ("Auto" or "Explicit")))
                throw new ArgumentException("plugin_option_invalid");
            clonedOptions.Remove(modeKey);
            replaceCompressionMode = true;
        }
        PluginOptions.Merge(registry, role, item, effective);
        if (replaceCompressionMode)
        {
            var targetOptions = item.At("Options")!.AsObject();
            var modeKey = targetOptions.Key("CompressionMode");
            if (compressionMode is null) targetOptions.Remove(modeKey);
            else targetOptions[modeKey] = compressionMode;
        }
        else if (old is null && role == "sink" && item.Text("ProviderId") == BuiltInIds.Doris &&
                 item.At("Options") is JsonObject createdOptions)
        {
            // Any genuine creation path (manager add, guided setup or copy/new) defaults to
            // Auto even when the legacy connection API did not send a mode field.
            createdOptions["CompressionMode"] = "Auto";
        }
        item.Set("Role", role);
        if (changes.At("InstanceId") is not null) item.Set("InstanceId", changes.Text("InstanceId"));
        if (string.IsNullOrWhiteSpace(item.Text("InstanceId")) && !item.Text("ProviderId").StartsWith("lethewake.", StringComparison.Ordinal))
            throw new ArgumentException("connection_identity_invalid");
        if (old is null) all[name] = item;
        return name;
    }

    private static string EditDefinition(JsonObject document, bool pipeline, string? key,
        JsonObject? changes, IConnectorRegistry registry)
    {
        string property = pipeline ? "Pipelines" : "WideTables";
        if (document.At(property) is null) document.Set(property, new JsonArray());
        var list = document.At(property)!.AsArray();
        var old = key is null ? null : list.OfType<JsonObject>().SingleOrDefault(node =>
            node.Text(pipeline ? "PipelineId" : "Name").Equals(key, StringComparison.OrdinalIgnoreCase));
        if (key is not null && old is null) throw new KeyNotFoundException();
        if (pipeline && old is not null && !Editable(document, old, registry))
            throw new InvalidOperationException("plugin_options_readonly");
        if (changes is null)
        {
            if (pipeline && document.At("WideTables") is JsonArray views &&
                views.OfType<JsonObject>().Any(w => w.At("UpstreamTables")?.AsArray()
                    .Any(x => old!.Text("Name").Equals(x?.ToString(), StringComparison.OrdinalIgnoreCase)) == true))
                throw new InvalidOperationException("pipeline_referenced");
            list.Remove(old);
            return key!;
        }

        var allowed = pipeline ? s_pipelineFields : s_wideFields;
        CheckKeys(changes, allowed);
        var item = old ?? new JsonObject();
        var previous = item.Text("Name");
        foreach (string name in allowed)
        {
            if (!changes.ContainsKey(changes.Key(name))) continue;
            var value = changes.At(name);
            if (name == "PipelineId" && old is not null && old.Text(name) != changes.Text(name))
                throw new InvalidOperationException("pipeline_identity_changed");
            if (name == "Transforms")
            {
                item.Set(name, MergeTransforms(item.At(name)?.AsArray(), value?.AsArray() ?? [], registry));
            }
            else if (name == "InitialSequence" && value is not null)
            {
                if (!long.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long seq))
                    throw new ArgumentException("invalid_initial_position");
                item.Set(name, seq.ToString(CultureInfo.InvariantCulture));
            }
            else item.Set(name, value?.DeepClone());
        }
        if (pipeline && old is null && string.IsNullOrWhiteSpace(item.Text("PipelineId")))
            item.Set("PipelineId", Guid.NewGuid().ToString("N"));
        if (old is null) list.Add(item);
        string newName = item.Text("Name");
        if (pipeline && old is not null && previous != newName && document.At("WideTables") is JsonArray wide)
        {
            foreach (var view in wide.OfType<JsonObject>())
            {
                if (view.At("UpstreamTables") is not JsonArray upstream) continue;
                for (int i = 0; i < upstream.Count; ++i)
                    if (previous.Equals(upstream[i]?.ToString(), StringComparison.OrdinalIgnoreCase)) upstream[i] = newName;
            }
        }
        return pipeline ? item.Text("PipelineId") : newName;
    }

    internal static bool Editable(JsonObject doc, JsonObject pipeline, IConnectorRegistry registry)
    {
        var connections = doc.At("Connections")?.AsObject();
        foreach (string key in new[] { "Source", "Target" })
        {
            if (connections?.At(pipeline.Text(key)) is not JsonObject item ||
                PluginOptions.Available(registry, key == "Source" ? "source" : "sink", item) is null) return false;
        }

        return pipeline.At("Transforms") is not JsonArray transforms ||
            transforms.OfType<JsonObject>().All(t => PluginOptions.Available(registry, "transform", t) is not null);
    }

    private static JsonArray MergeTransforms(JsonArray? old, JsonArray changes, IConnectorRegistry registry)
    {
        var used = new HashSet<int>();
        var result = new JsonArray();
        foreach (var node in changes)
        {
            var change = node?.AsObject() ?? throw new ArgumentException("transform_invalid");
            CheckKeys(change, ["ProviderId", "Options", "OptionsVersion", "OriginalIndex"]);
            var item = new JsonObject();
            if (change.At("OriginalIndex") is JsonNode index)
            {
                int ordinal = index.GetValue<int>();
                if (old is null || ordinal < 0 || ordinal >= old.Count || !used.Add(ordinal))
                    throw new ArgumentException("transform_invalid");
                item = old[ordinal]!.DeepClone().AsObject();
            }

            PluginOptions.Merge(registry, "transform", item, change);
            result.Add(item);
        }

        return result;
    }

    private static void CheckKeys(JsonObject obj, string[] allowed)
    {
        if (obj.Any(kv => !allowed.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)) ||
            obj.Select(kv => kv.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != obj.Count)
            throw new ArgumentException("config_field_unsupported");
    }
}
