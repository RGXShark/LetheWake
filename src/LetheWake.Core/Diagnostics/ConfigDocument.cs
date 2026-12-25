using System.Buffers;
using System.Text;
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
            return Bind(ConfigV2Reader.Read(node, configPath));
        }
        if (version != 1) throw new InvalidDataException("config_version_unsupported");
        if (node.ContainsKey("Pipelines") || node.ContainsKey("Connections")
            || node["Tables"] is JsonArray tables && tables.Any(t => t?["Transforms"] is not null ||
                t?["Target"] is not null || t?["ProviderId"] is not null)
            || node["Sources"] is JsonObject sources && sources.Any(s => s.Value?["ProviderId"] is not null))
            throw new InvalidDataException("config_version_required");
        return Bind(node.Deserialize<LetheWakeConfig>(Options) ?? throw new InvalidDataException("config_invalid"))
            with { DocumentV1 = node };
    }

    private static LetheWakeConfig Bind(LetheWakeConfig config)
    {
        foreach (var (name, src) in config.Sources.ToArray())
            if (Security.LocalCredentialStore.IsLocal(src.ConnectionStringEnv))
                config.Sources[name] = src with
                {
                    CredentialOwner = Security.LocalCredentialStore.Owner(config.ProjectName, "source", name)
                };
        if (!Security.LocalCredentialStore.IsLocal(config.Doris.PasswordEnv)) return config;
        var sink = config.Connections.Values.FirstOrDefault(c => c.ProviderId == BuiltInIds.Doris)?.Name ?? "Doris";
        return config with { Doris = config.Doris with
        {
            CredentialOwner = Security.LocalCredentialStore.Owner(config.ProjectName, "sink", sink)
        } };
    }

    public static string Serialize(LetheWakeConfig config) =>
        (config.DocumentV2 ?? config.DocumentV1 ?? Typed(config))
            .ToJsonString(new JsonSerializerOptions(Options) { WriteIndented = true });

    private static readonly string[] s_objectSections =
        ["Limits", "Inspection", "Alerts", "Logging", "Watchdog", "Doris"];

    private static JsonObject Typed(LetheWakeConfig config)
    {
        var root = JsonSerializer.SerializeToNode(config, Options)!.AsObject();
        if (At(root, "Doris") is JsonObject doris && At(doris, "CompressionMode") is null)
        {
            // CompressionMode is append-only: null is the historical explicit behaviour and
            // must not introduce a new JSON property when a model is serialized or migrated.
            // KnownKeys still uses the raw typed shape so an explicit "CompressionMode": null in
            // an existing V1 document remains a known property.
            RemoveAt(doris, "CompressionMode");
        }

        if (At(root, "Tables") is JsonArray tables)
        {
            foreach (var item in tables)
            {
                if (item is JsonObject table &&
                    (At(table, "MappingOverrides") is null or JsonArray { Count: 0 }))
                {
                    // MappingOverrides is append-only: an empty list is the historical behaviour and
                    // must not introduce a new JSON property when a typed model is serialized or
                    // migrated. KnownKeys still includes the raw typed property so an explicit value
                    // in an existing V1 document remains a known field.
                    RemoveAt(table, "MappingOverrides");
                }
            }
        }

        return root;
    }

    private static JsonObject NewObject() => new(new JsonNodeOptions { PropertyNameCaseInsensitive = true });

    private static string? FindKey(JsonObject obj, string name)
    {
        foreach (var pair in obj)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Key;
            }
        }

        return null;
    }

    private static JsonNode? At(JsonObject? obj, string name)
    {
        if (obj is null)
        {
            return null;
        }

        var key = FindKey(obj, name);
        return key is null ? null : obj[key];
    }

    private static void SetAt(JsonObject obj, string name, JsonNode? value)
    {
        var key = FindKey(obj, name);
        if (key is null)
        {
            obj[name] = value;
        }
        else
        {
            obj[key] = value;
        }
    }

    private static void RemoveAt(JsonObject obj, string name)
    {
        var key = FindKey(obj, name);
        if (key is not null)
        {
            obj.Remove(key);
        }
    }

    private static HashSet<string> KnownKeys<T>(T value) =>
        JsonSerializer.SerializeToNode(value, Options)!.AsObject()
            .Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static HashSet<string> RootKnownKeys()
    {
        var keys = KnownKeys(new LetheWakeConfig());
        keys.Add("FormatVersion");
        return keys;
    }

    private static HashSet<string> SectionKnownKeys(string section) => section switch
    {
        "Limits" => KnownKeys(new LetheWakeConfig().Limits),
        "Inspection" => KnownKeys(new LetheWakeConfig().Inspection),
        "Alerts" => KnownKeys(new LetheWakeConfig().Alerts),
        "Logging" => KnownKeys(new LetheWakeConfig().Logging),
        "Watchdog" => KnownKeys(new LetheWakeConfig().Watchdog),
        "Doris" => KnownKeys(new LetheWakeConfig().Doris),
        "Sources" => KnownKeys(new SourceConnectionConfig()),
        "Tables" => KnownKeys(new TableSyncConfig()),
        "WideTables" => KnownKeys(new WideTableConfig()),
        _ => []
    };

    private static List<(string Path, JsonNode? Value)> UnknownV1Entries(LetheWakeConfig config)
    {
        var result = new List<(string Path, JsonNode? Value)>();
        if (config.DocumentV1 is not JsonObject root)
        {
            return result;
        }

        var rootKnown = RootKnownKeys();
        foreach (var pair in root)
        {
            if (!rootKnown.Contains(pair.Key))
            {
                result.Add((pair.Key, pair.Value));
            }
        }

        foreach (var section in s_objectSections)
        {
            if (At(root, section) is not JsonObject obj)
            {
                continue;
            }

            var known = SectionKnownKeys(section);
            foreach (var pair in obj)
            {
                if (!known.Contains(pair.Key))
                {
                    result.Add((section + "." + pair.Key, pair.Value));
                }
            }
        }

        if (At(root, "Sources") is JsonObject sources)
        {
            var known = SectionKnownKeys("Sources");
            foreach (var (sourceName, sourceNode) in sources)
            {
                if (sourceNode is not JsonObject source)
                {
                    continue;
                }

                foreach (var pair in source)
                {
                    if (!known.Contains(pair.Key))
                    {
                        result.Add(("Sources." + sourceName + "." + pair.Key, pair.Value));
                    }
                }
            }
        }

        AddArrayUnknown(root, "Tables", result);
        AddArrayUnknown(root, "WideTables", result);
        return result;
    }

    private static void AddArrayUnknown(JsonObject root, string name, List<(string Path, JsonNode? Value)> result)
    {
        if (At(root, name) is not JsonArray array)
        {
            return;
        }

        var known = SectionKnownKeys(name);
        for (int i = 0; i < array.Count; i++)
        {
            if (array[i] is not JsonObject item)
            {
                continue;
            }

            foreach (var pair in item)
            {
                if (!known.Contains(pair.Key))
                {
                    result.Add(($"{name}[{i}].{pair.Key}", pair.Value));
                }
            }
        }
    }

    public static IReadOnlyList<string> FindUnknownV1Fields(LetheWakeConfig config)
    {
        if (config.DocumentV2 is not null || config.DocumentV1 is not JsonObject)
        {
            return [];
        }

        return UnknownV1Entries(config).Select(entry => entry.Path)
            .OrderBy(path => path, StringComparer.Ordinal).ToArray();
    }

    internal static string? CanonicalUnknownV1(LetheWakeConfig config)
    {
        if (config.DocumentV2 is not null || config.DocumentV1 is not JsonObject)
        {
            return null;
        }

        var entries = UnknownV1Entries(config);
        if (entries.Count == 0)
        {
            return null;
        }

        entries.Sort((left, right) => StringComparer.Ordinal.Compare(left.Path, right.Path));
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var (path, value) in entries)
            {
                writer.WriteStartArray();
                writer.WriteStringValue(path);
                WriteCanonical(writer, value);
                writer.WriteEndArray();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonObject obj:
                writer.WriteStartObject();
                foreach (var pair in obj.OrderBy(x => x.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(pair.Key);
                    WriteCanonical(writer, pair.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonArray array:
                writer.WriteStartArray();
                foreach (var item in array)
                {
                    WriteCanonical(writer, item);
                }

                writer.WriteEndArray();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }

    public static LetheWakeConfig MergeV1(LetheWakeConfig current, LetheWakeConfig updated,
        string? renamedTableFrom = null, string? renamedTableTo = null,
        string? renamedWideTableFrom = null, string? renamedWideTableTo = null)
    {
        if (current.DocumentV2 is not null || updated.DocumentV2 is not null)
        {
            return updated;
        }

        var raw = current.DocumentV1 is JsonObject existing
            ? existing.DeepClone().AsObject()
            : Typed(current).DeepClone().AsObject();
        var currentTyped = Typed(current);
        var updatedTyped = Typed(updated);

        foreach (var pair in updatedTyped)
        {
            if (IsSection(pair.Key))
            {
                continue;
            }

            var oldKey = FindKey(currentTyped, pair.Key);
            var oldValue = oldKey is null ? null : currentTyped[oldKey];
            if (oldKey is not null && JsonNode.DeepEquals(oldValue, pair.Value))
            {
                continue;
            }

            SetAt(raw, pair.Key, pair.Value?.DeepClone());
        }

        foreach (var section in s_objectSections)
        {
            var oldSection = At(currentTyped, section) as JsonObject;
            var newSection = At(updatedTyped, section) as JsonObject;
            if (JsonNode.DeepEquals(oldSection, newSection))
            {
                continue;
            }

            if (newSection is null)
            {
                RemoveAt(raw, section);
                continue;
            }

            if (At(raw, section) is not JsonObject rawSection)
            {
                rawSection = NewObject();
                SetAt(raw, section, rawSection);
            }

            MergeKnownChanged(rawSection, oldSection, newSection);
        }

        MergeSources(raw, currentTyped, updatedTyped);
        MergeArray(raw, "Tables", current.Tables.Select(t => t.Name).ToList(),
            updated.Tables.Select(t => t.Name).ToList(), currentTyped, updatedTyped,
            renamedTableFrom, renamedTableTo);
        MergeArray(raw, "WideTables", current.WideTables.Select(w => w.Name).ToList(),
            updated.WideTables.Select(w => w.Name).ToList(), currentTyped, updatedTyped,
            renamedWideTableFrom, renamedWideTableTo);
        return updated with { DocumentV1 = raw };
    }

    private static bool IsSection(string name) =>
        s_objectSections.Contains(name, StringComparer.OrdinalIgnoreCase) ||
        name.Equals("Sources", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Tables", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("WideTables", StringComparison.OrdinalIgnoreCase);

    private static void MergeKnownChanged(JsonObject raw, JsonObject? oldTyped, JsonObject? newTyped)
    {
        if (newTyped is null)
        {
            return;
        }

        foreach (var pair in newTyped)
        {
            var oldKey = oldTyped is null ? null : FindKey(oldTyped, pair.Key);
            var oldValue = oldKey is null ? null : oldTyped![oldKey];
            if (oldKey is not null && JsonNode.DeepEquals(oldValue, pair.Value))
            {
                continue;
            }

            SetAt(raw, pair.Key, pair.Value?.DeepClone());
        }

        if (oldTyped is null)
        {
            return;
        }

        foreach (var pair in oldTyped)
        {
            if (FindKey(newTyped, pair.Key) is null)
            {
                RemoveAt(raw, pair.Key);
            }
        }
    }

    private static void MergeSources(JsonObject raw, JsonObject currentTyped, JsonObject updatedTyped)
    {
        var oldSources = At(currentTyped, "Sources") as JsonObject;
        var newSources = At(updatedTyped, "Sources") as JsonObject;
        if (JsonNode.DeepEquals(oldSources, newSources))
        {
            return;
        }

        if (newSources is null)
        {
            RemoveAt(raw, "Sources");
            return;
        }

        if (At(raw, "Sources") is not JsonObject rawSources)
        {
            rawSources = NewObject();
            SetAt(raw, "Sources", rawSources);
        }

        foreach (var rawKey in rawSources.Select(pair => pair.Key).ToList())
        {
            if (FindKey(newSources, rawKey) is null)
            {
                rawSources.Remove(rawKey);
            }
        }

        foreach (var pair in newSources)
        {
            var rawKey = FindKey(rawSources, pair.Key) ?? pair.Key;
            var oldKey = oldSources is null ? null : FindKey(oldSources, pair.Key);
            var oldValue = oldKey is null ? null : oldSources![oldKey];
            if (oldKey is not null && JsonNode.DeepEquals(oldValue, pair.Value))
            {
                continue;
            }

            var existing = FindKey(rawSources, pair.Key);
            if (oldKey is not null && existing is not null && rawSources[existing] is JsonObject rawSource &&
                oldValue is JsonObject oldSource && pair.Value is JsonObject newSource)
            {
                MergeKnownChanged(rawSource, oldSource, newSource);
            }
            else
            {
                rawSources[rawKey] = pair.Value?.DeepClone();
            }
        }
    }

    private static void MergeArray(JsonObject raw, string property, List<string> oldNames, List<string> newNames,
        JsonObject currentTyped, JsonObject updatedTyped, string? renamedFrom, string? renamedTo)
    {
        var oldItems = At(currentTyped, property) as JsonArray;
        var newItems = At(updatedTyped, property) as JsonArray;
        if (JsonNode.DeepEquals(oldItems, newItems))
        {
            return;
        }

        if (newItems is null)
        {
            RemoveAt(raw, property);
            return;
        }

        var rawItems = At(raw, property) as JsonArray;
        var rawByOldIndex = MapRawItems(rawItems, oldItems, oldNames);
        var usedOld = new HashSet<int>();
        var result = new JsonArray();
        for (int j = 0; j < newNames.Count && j < newItems.Count; j++)
        {
            int match = -1;
            for (int i = 0; i < oldNames.Count; i++)
            {
                if (!usedOld.Contains(i) && oldNames[i].Equals(newNames[j], StringComparison.OrdinalIgnoreCase))
                {
                    match = i;
                    break;
                }
            }

            if (match < 0 && renamedFrom is not null && renamedTo is not null &&
                newNames[j].Equals(renamedTo, StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < oldNames.Count; i++)
                {
                    if (!usedOld.Contains(i) && oldNames[i].Equals(renamedFrom, StringComparison.OrdinalIgnoreCase))
                    {
                        match = i;
                        break;
                    }
                }
            }

            var newNode = newItems[j];
            if (match >= 0)
            {
                usedOld.Add(match);
                var oldNode = oldItems?[match];
                if (rawByOldIndex.TryGetValue(match, out var rawOriginal) &&
                    oldNode is JsonObject oldObj && newNode is JsonObject newObj)
                {
                    var rawItem = rawOriginal.DeepClone().AsObject();
                    MergeKnownChanged(rawItem, oldObj, newObj);
                    result.Add(rawItem);
                    continue;
                }
            }

            result.Add(newNode?.DeepClone());
        }

        SetAt(raw, property, result);
    }

    private static Dictionary<int, JsonObject> MapRawItems(JsonArray? rawItems, JsonArray? oldItems,
        List<string> oldNames)
    {
        var map = new Dictionary<int, JsonObject>();
        if (rawItems is null)
        {
            return map;
        }

        var used = new HashSet<int>();
        for (int i = 0; i < oldNames.Count; i++)
        {
            if (oldItems?[i] is JsonObject oldObj)
            {
                var oldName = oldObj["Name"]?.ToString() ?? oldNames[i];
                if (i < rawItems.Count && rawItems[i] is JsonObject positional &&
                    string.Equals(NameOfRaw(positional), oldName, StringComparison.OrdinalIgnoreCase) &&
                    used.Add(i))
                {
                    map[i] = positional;
                    continue;
                }

                for (int r = 0; r < rawItems.Count; r++)
                {
                    if (used.Contains(r) || rawItems[r] is not JsonObject candidate)
                    {
                        continue;
                    }

                    if (string.Equals(NameOfRaw(candidate), oldName, StringComparison.OrdinalIgnoreCase))
                    {
                        used.Add(r);
                        map[i] = candidate;
                        break;
                    }
                }
            }
            else if (i < rawItems.Count && rawItems[i] is JsonObject positional && used.Add(i))
            {
                map[i] = positional;
            }
        }

        return map;
    }

    private static string? NameOfRaw(JsonObject item)
    {
        var key = FindKey(item, "Name");
        return key is null ? null : item[key]?.ToString();
    }

    /// <summary>Resolve V1 paths in the caller's working directory before moving the file.</summary>
    public static JsonObject Migrate(LetheWakeConfig config)
    {
        if (config.DocumentV2 is not null) return config.DocumentV2.DeepClone().AsObject();
        if (config.Sources.Values.Any(s => !string.IsNullOrEmpty(s.ConnectionString))
            || !string.IsNullOrEmpty(config.Doris.Password) || !string.IsNullOrEmpty(config.Alerts.WebhookUrl)
            || !string.IsNullOrEmpty(config.Watchdog.DeadMansSwitchUrl))
            throw new InvalidOperationException("migration_env_required");
        var root = Typed(config);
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
            // V2 Pipelines[i].MappingOverrides is read by the same typed projection as V1 Tables[i].
            // A JSON null is normalized to the append-only empty default so hashing never sees a null list.
            if (table.MappingOverrides is null)
            {
                table = table with { MappingOverrides = [] };
            }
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
