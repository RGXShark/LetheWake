using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Plugins;

namespace LetheWake.Core.Diagnostics;

/// <summary>V2 keeps the original JSON as the editing surface. The executable model is a projection,
/// never a replacement for unknown properties owned by other plugins.</summary>
public static class ConfigDocument
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new JsonStringEnumConverter() }
    };

    public static LetheWakeConfig Parse(string json, string? configPath)
    {
        var node = JsonNode.Parse(json, new JsonNodeOptions { PropertyNameCaseInsensitive = true },
            new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, AllowDuplicateProperties = false })
            as JsonObject ?? throw new InvalidDataException("config_invalid");
        var version = node["FormatVersion"]?.GetValue<int>() ?? 1;
        if (version == 2)
        {
            PluginOptions.RequireReferences(node);
            return ConfigV2Reader.Read(node, configPath);
        }
        if (version != 1) throw new InvalidDataException("config_version_unsupported");
        if (node.ContainsKey("Pipelines") || node.ContainsKey("Connections")
            || node["Tables"] is JsonArray tables && tables.Any(t => t?["Transforms"] is not null ||
                t?["Target"] is not null || t?["ProviderId"] is not null)
            || node["Sources"] is JsonObject sources && sources.Any(s => s.Value?["ProviderId"] is not null))
            throw new InvalidDataException("config_version_required");
        return node.Deserialize<LetheWakeConfig>(Options) ?? throw new InvalidDataException("config_invalid");
    }

    public static string Serialize(LetheWakeConfig config) =>
        (config.DocumentV2 ?? JsonSerializer.SerializeToNode(config, Options)!).ToJsonString(new JsonSerializerOptions(Options) { WriteIndented = true });

    /// <summary>Resolve V1 paths in the caller's working directory before moving the file.</summary>
    public static JsonObject Migrate(LetheWakeConfig config)
    {
        if (config.DocumentV2 is not null) return config.DocumentV2.DeepClone().AsObject();
        if (config.Sources.Values.Any(s => !string.IsNullOrEmpty(s.ConnectionString))
            || !string.IsNullOrEmpty(config.Doris.Password) || !string.IsNullOrEmpty(config.Alerts.WebhookUrl)
            || !string.IsNullOrEmpty(config.Watchdog.DeadMansSwitchUrl))
            throw new InvalidOperationException("migration_env_required");
        var root = JsonSerializer.SerializeToNode(config, Options)!.AsObject();
        root["FormatVersion"] = 2;
        root["StateDbPath"] = Path.GetFullPath(config.StateDbPath);
        if (!string.IsNullOrWhiteSpace(config.Logging.LogDirectory))
            root["Logging"]!["LogDirectory"] = Path.GetFullPath(config.Logging.LogDirectory);
        root["Watchdog"]!["HeartbeatFilePath"] = HeartbeatFileStore.ResolveHeartbeatPath(config);
        root["Watchdog"]!["WatchdogStateFilePath"] = HeartbeatFileStore.ResolveWatchdogStatePath(config);
        var connections = new JsonObject(new JsonNodeOptions { PropertyNameCaseInsensitive = true });
        foreach (var (name, source) in config.Sources)
        {
            var settings = JsonSerializer.SerializeToNode(source, Options)!.AsObject();
            settings.Remove("Kind");
            settings.Remove("InstanceId");
            settings.Remove("ConnectionString");
            connections.Add(name, new JsonObject
            {
                ["Role"] = "source", ["ProviderId"] = BuiltInIds.ForSource(source.Kind),
                ["InstanceId"] = source.InstanceId, ["Options"] = settings
            });
        }
        var dest = "doris";
        while (connections.ContainsKey(dest)) dest += "_target";
        var targetOptions = root["Doris"]!.DeepClone().AsObject();
        targetOptions.Remove("Password");
        targetOptions.Remove("ClusterId");
        connections.Add(dest, new JsonObject
        {
            ["Role"] = "sink", ["ProviderId"] = BuiltInIds.Doris,
            ["InstanceId"] = config.Doris.ClusterId, ["Options"] = targetOptions
        });
        var pipelines = root["Tables"]!.DeepClone().AsArray();
        foreach (var item in pipelines)
        {
            var obj = item!.AsObject();
            obj["Source"] = obj["SourceName"]!.GetValue<string>();
            obj["Target"] = dest;
            obj["Strategy"] = obj["IncrementalStrategy"]!.GetValue<string>();
            obj.Remove("SourceName");
            obj.Remove("IncrementalStrategy");
            if (obj["InitialSequence"] is not null) obj["InitialSequence"] = obj["InitialSequence"]!.ToString();
            if (string.IsNullOrWhiteSpace(obj["PipelineId"]?.ToString())) obj["PipelineId"] = obj["Name"]!.ToString();
            obj["Transforms"] = new JsonArray();
        }
        foreach (var wt in root["WideTables"]!.AsArray()) wt!["Target"] = dest;
        root.Remove("Tables");
        root.Remove("Sources");
        root.Remove("Doris");
        root["Connections"] = connections;
        root["Pipelines"] = pipelines;
        return root;
    }
}

internal static class ConfigV2Reader
{
    private static string Required(JsonObject item, string key) =>
        item[key]?.GetValue<string>() is { } value && !string.IsNullOrWhiteSpace(value)
            ? value : throw new InvalidDataException($"config_field_required: {key}");

    public static LetheWakeConfig Read(JsonObject root, string? file)
    {
        if (root.ContainsKey("Tables") || root.ContainsKey("Doris") || root.ContainsKey("Sources"))
            throw new InvalidDataException("config_version_conflict");
        var dir = string.IsNullOrWhiteSpace(file) ? null : Path.GetDirectoryName(Path.GetFullPath(file));
        string Absolute(string path) => Path.IsPathFullyQualified(path) ? Path.GetFullPath(path)
            : Path.GetFullPath(path, dir ?? throw new InvalidDataException("config_base_required"));
        string? Optional(string? path) => string.IsNullOrWhiteSpace(path) ? path : Absolute(path);

        var original = root.Deserialize<LetheWakeConfig>(ConfigDocument.Options) ?? throw new InvalidDataException("config_invalid");
        var result = original with
        {
            DocumentV2 = root,
            StateDbPath = Absolute(original.StateDbPath),
            Logging = original.Logging with { LogDirectory = Optional(original.Logging.LogDirectory) },
            Watchdog = original.Watchdog with
            {
                HeartbeatFilePath = Optional(original.Watchdog.HeartbeatFilePath),
                WatchdogStateFilePath = Optional(original.Watchdog.WatchdogStateFilePath)
            }
        };
        string? dorisName = null;
        foreach (var (name, entry) in root["Connections"]?.AsObject() ?? throw new InvalidDataException("connections_required"))
        {
            var obj = entry!.AsObject();
            var role = Required(obj, "Role").ToLowerInvariant();
            var id = Required(obj, "ProviderId");
            if (role is not ("source" or "sink") || string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException("connection_role_invalid");
            var instance = obj["InstanceId"]?.GetValue<string>()?.Trim();
            var options = obj["Options"]?.DeepClone().AsObject() ?? new JsonObject();
            if (obj.ContainsKey("Kind") || options.ContainsKey("Kind") ||
                options.Any(p => PluginOptions.IsSecret(p.Key)))
                throw new InvalidDataException("provider_options_invalid");
            foreach (var key in new[] { "Path", "Directory" })
            {
                if (options[key] is { } path) options[key] = Absolute(path.GetValue<string>());
            }
            var connection = new PluginConnection(name, role, id, instance ?? "",
                JsonSerializer.SerializeToElement(options), dir ?? "")
            {
                SemanticVersion = obj["SemanticVersion"]?.GetValue<int>() ?? 1,
                OptionsVersion = obj["OptionsVersion"]?.GetValue<int>() ?? 1
            };
            result.Connections.Add(name, connection);
            if (id == BuiltInIds.Doris && role == "sink")
            {
                if (dorisName is not null) throw new InvalidDataException("multiple_doris_targets");
                dorisName = name;
                var d = options.Deserialize<DorisSinkConfig>(ConfigDocument.Options)!;
                result = result with { Doris = d with { ClusterId = instance ?? d.ClusterId } };
            }
            else if (role == "source" && id is BuiltInIds.Oracle or BuiltInIds.MySql)
            {
                var source = options.Deserialize<SourceConnectionConfig>(ConfigDocument.Options)!;
                result.Sources.Add(name, source with
                {
                    Kind = id == BuiltInIds.Oracle ? SourceKind.Oracle : SourceKind.MySql,
                    InstanceId = instance ?? source.InstanceId
                });
            }
            else
            {
                if (id.StartsWith("lethewake.", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(instance))
                    throw new InvalidDataException("provider_instance_required");
                PluginOptions.CheckExternalOptions(connection.Options);
            }
        }

        foreach (var node in root["Pipelines"]?.AsArray() ?? throw new InvalidDataException("pipelines_required"))
        {
            var obj = node!.AsObject();
            var src = Required(obj, "Source");
            var target = Required(obj, "Target");
            if (obj.ContainsKey("SourceName") || obj.ContainsKey("IncrementalStrategy")
                || !result.Connections.TryGetValue(src, out var s) || s.Role != "source"
                || !result.Connections.TryGetValue(target, out var t) || t.Role != "sink")
                throw new InvalidDataException("pipeline_connection_invalid");
            var strategy = Required(obj, "Strategy");
            var builtin = result.Sources.ContainsKey(src);
            var time = strategy.Equals("UpdateTime", StringComparison.OrdinalIgnoreCase);
            var mlog = strategy.Equals("OracleMlog", StringComparison.OrdinalIgnoreCase);
            var full = strategy.Equals("full", StringComparison.OrdinalIgnoreCase);
            var custom = strategy.StartsWith("strategy.", StringComparison.Ordinal) &&
                strategy.Length is > 9 and <= 128 && strategy[9..].Split('.').All(part =>
                    part.Length != 0 && char.IsAsciiLetterLower(part[0]) &&
                    part.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'));
            if (!full && (builtin ? !time && !mlog : !custom && !strategy.Equals("orderedSequence", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("invalid_incremental_strategy");

            var chain = obj["Transforms"]?.AsArray().Select(x =>
            {
                var def = x!.AsObject();
                return new TransformSpec(Required(def, "ProviderId"),
                    JsonSerializer.SerializeToElement(def["Options"]?.AsObject() ?? new JsonObject()))
                {
                    SemanticVersion = def["SemanticVersion"]?.GetValue<int>() ?? 1,
                    OptionsVersion = def["OptionsVersion"]?.GetValue<int>() ?? 1
                };
            }).ToList() ?? [];
            var table = obj.Deserialize<TableSyncConfig>(ConfigDocument.Options)!;
            result.Tables.Add(table with
            {
                PipelineId = Required(obj, "PipelineId"), SourceName = src, TargetName = target,
                StrategyId = full ? "full" : custom ? strategy : !builtin ? "orderedSequence" : mlog ? "OracleMlog" : "UpdateTime",
                IncrementalStrategy = mlog ? IncrementalStrategy.OracleMlog : IncrementalStrategy.UpdateTime,
                Transforms = chain
            });
        }
        foreach (var node in root["WideTables"]?.AsArray() ?? new JsonArray())
        {
            if (dorisName is null || !Required(node!.AsObject(), "Target").Equals(dorisName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("wide_target_invalid");
        }
        return result;
    }
}
