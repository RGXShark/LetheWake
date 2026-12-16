using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Planning;
using LetheWake.Core.Transforms;

namespace LetheWake.Core.Plugins;

public static class BuiltInIds
{
    public const string Oracle = "lethewake.oracle";
    public const string MySql = "lethewake.mysql";
    public const string Doris = "lethewake.doris";

    public static string ForSource(SourceKind kind) => kind switch
    {
        SourceKind.Oracle => Oracle,
        SourceKind.MySql => MySql,
        _ => throw new InvalidOperationException("source_kind_invalid")
    };
}

internal sealed class BuiltInSource(ISourceAdapter adapter) : IProvider
{
    public ISourceAdapter Adapter => adapter;
    public ProviderDescriptor Descriptor { get; } = new(BuiltInIds.ForSource(adapter.Kind), "source", 1, 1,
        adapter.Kind == SourceKind.Oracle
            ? ["describe", "preview", "full", "UpdateTime", "OracleMlog", "partition", "delete"]
            : ["describe", "preview", "full", "UpdateTime", "partition"],
        [new("ConnectionStringEnv", "env", "连接串环境变量", "Connection environment variable", true),
         new("FetchSizeBytes", "int", "读取缓存", "Fetch size", Minimum: 1, AffectsMapping: false),
         new("CommandTimeoutSeconds", "int", "查询超时", "Query timeout", Minimum: 1, AffectsMapping: false)],
        adapter.Kind.ToString(), adapter.Kind.ToString());
}

internal sealed class BuiltInTarget(IDorisSink adapter) : IProvider
{
    public IDorisSink Adapter => adapter;
    public ProviderDescriptor Descriptor { get; } = new(BuiltInIds.Doris, "sink", 1, 1,
        ["write", "verify", "delete", "upsert", "ddl", "inspect", "repair", "refresh", "script"],
        [new("QueryHost", "string", "查询主机", "Query host", true),
         new("QueryPort", "int", "查询端口", "Query port", Minimum: 1, Maximum: 65535),
         new("Database", "string", "目标库", "Database", true),
         new("FeHttpEndpoints", "string", "FE 地址", "FE addresses", true),
         new("BeHttpEndpoints", "string", "BE 地址", "BE addresses"),
         new("DirectToBe", "bool", "直连 BE", "Direct to BE"),
         new("Username", "string", "用户名", "User"),
         new("PasswordEnv", "env", "密码环境变量", "Password environment variable"),
         new("HttpTimeoutSeconds", "int", "HTTP 超时", "HTTP timeout", Minimum: 1, AffectsMapping: false),
         new("Compression", "enum", "压缩", "Compression", Choices: ["None", "Gzip", "Zstd"], AffectsMapping: false),
         new("ReadStreamLoadHistory", "bool", "查询写入历史", "Check load history")], "Apache Doris", "Apache Doris");
}

/// <summary>An immutable view of installed factories. The composition root owns adapters and plugin contexts.</summary>
public sealed class ConnectorRegistry : IConnectorRegistry, ICatalogStatus
{
    private readonly ICatalogStatus? _status;
    public bool RestartRequired => _status?.RestartRequired ?? false;
    private readonly Dictionary<(string, string), PluginEntry> _index = new();
    public IReadOnlyList<PluginEntry> Entries { get; }
    public IReadOnlyList<PluginDiagnostic> Diagnostics { get; }
    public string CatalogVersion { get; }

    private ConnectorRegistry(IEnumerable<IProvider> builtins, IConnectorRegistry? external)
    {
        _status = external as ICatalogStatus;
        var issues = new List<PluginDiagnostic>(external?.Diagnostics ?? []);
        foreach (var provider in builtins)
        {
            var d = provider.Descriptor;
            if (!_index.TryAdd((d.Role, d.Id), new PluginEntry(provider, "lethewake", "1.0.0", "builtin-v1")))
                throw new ArgumentException($"plugin_id_conflict: {d.Role}/{d.Id}");
        }

        foreach (var group in (external?.Entries ?? []).GroupBy(e => (e.Descriptor.Role, e.Descriptor.Id)))
        {
            if (group.Key.Id.StartsWith("lethewake.", StringComparison.OrdinalIgnoreCase) || group.Count() != 1)
            {
                issues.AddRange(group.Select(x => new PluginDiagnostic(x.PackageId, "plugin_id_conflict", group.Key.Id)));
                continue;
            }
            _index.Add(group.Key, group.Single());
        }

        Entries = Array.AsReadOnly(_index.Values.OrderBy(e => e.Descriptor.Role, StringComparer.Ordinal)
            .ThenBy(e => e.Descriptor.Id, StringComparer.Ordinal).ToArray());
        Diagnostics = issues.AsReadOnly();
        CatalogVersion = TablePlan.Hash(new { External = external?.CatalogVersion,
            Install = Entries.Select(e => new { e.Descriptor.Id, e.Descriptor.Role, e.Digest, e.Descriptor.SemanticVersion }) });
    }

    public static ConnectorRegistry Create(IEnumerable<ISourceAdapter> sources, IDorisSink? target,
        IConnectorRegistry? external = null)
    {
        var providers = sources.Select(s => (IProvider)new BuiltInSource(s)).ToList();
        if (target is not null) providers.Add(new BuiltInTarget(target));
        providers.AddRange(TransformChain.BuiltIns);
        return new ConnectorRegistry(providers, external);
    }

    public IProvider Resolve(string role, string id) => _index.TryGetValue((role, id), out var entry)
        ? entry.Provider : throw new InvalidOperationException($"plugin_missing: {role}/{id}");

    public void Dispose() { }
}

internal static class PluginOptions
{
    // Resource selectors must be explicit values, so a file, owner or schema cannot change
    // behind a constant environment variable reference and silently inherit a checkpoint.
    internal static bool IsCredentialReference(string name) =>
        name.Equals("PasswordEnv", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("TokenEnv", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("ApiKeyEnv", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("SecretEnv", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("CredentialEnv", StringComparison.OrdinalIgnoreCase);

    internal static void CheckExternalOptions(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in item.EnumerateArray()) CheckExternalOptions(v);
        }
        if (item.ValueKind != JsonValueKind.Object) return;
        foreach (var p in item.EnumerateObject())
        {
            if (p.Name.EndsWith("Env", StringComparison.OrdinalIgnoreCase) && !IsCredentialReference(p.Name))
                throw new InvalidDataException("plugin_resource_env_unsupported");
            CheckExternalOptions(p.Value);
        }
    }

    public static void RequireReferences(System.Text.Json.Nodes.JsonNode? node)
    {
        if (node is System.Text.Json.Nodes.JsonObject obj)
        {
            foreach (var (key, value) in obj)
            {
                if (IsSecret(key) && value is not null && value.ToString().Length > 0)
                    throw new InvalidDataException("migration_env_required");
                RequireReferences(value);
            }
        }
        else if (node is System.Text.Json.Nodes.JsonArray array)
        {
            foreach (var item in array) RequireReferences(item);
        }
    }

    public static bool IsSecret(string name) => !name.EndsWith("Env", StringComparison.OrdinalIgnoreCase) &&
        (name.Contains("password", StringComparison.OrdinalIgnoreCase) || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || name.Equals("WebhookUrl", StringComparison.OrdinalIgnoreCase) || name.Equals("DeadMansSwitchUrl", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ConnectionString", StringComparison.OrdinalIgnoreCase) || name.Equals("Token", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ApiKey", StringComparison.OrdinalIgnoreCase) || name.Equals("Pwd", StringComparison.OrdinalIgnoreCase));

    public static void Validate(ProviderDescriptor d, JsonElement options, int semantic, int format)
    {
        CheckExternalOptions(options);
        if (d.SemanticVersion != semantic || d.OptionsVersion != format)
            throw new InvalidOperationException($"plugin_contract_incompatible: {d.Id}");
        if (options.ValueKind != JsonValueKind.Object) throw new ArgumentException("provider_options_invalid");
        foreach (var p in options.EnumerateObject())
        {
            if (IsSecret(p.Name)) throw new ArgumentException("migration_env_required");
        }
        foreach (var field in d.Fields)
        {
            if (field.DependsOn is not null && (!options.TryGetProperty(field.DependsOn, out var dep)
                || dep.ToString() != field.EqualsValue)) continue;
            if (!options.TryGetProperty(field.Name, out var v) || v.ValueKind == JsonValueKind.Null)
            {
                if (!field.Required) continue;
                throw new ArgumentException($"plugin_field_required: {field.Name}");
            }

            var valid = field.Type switch
            {
                "bool" => v.ValueKind is JsonValueKind.False or JsonValueKind.True,
                "int" => v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && !(n < field.Minimum || n > field.Maximum),
                "json" => true,
                "env" => v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s &&
                    s.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'),
                _ => v.ValueKind == JsonValueKind.String && (!field.Required || !string.IsNullOrWhiteSpace(v.GetString()))
                    && (field.Choices is null || field.Choices.Contains(v.GetString()!))
            };
            if (!valid) throw new ArgumentException($"plugin_field_invalid: {field.Name}");
        }
    }
}
