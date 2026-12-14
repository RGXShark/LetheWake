using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LetheWake.Contracts.Plugins.V1;

namespace LetheWake.Host.Web;

/// <summary>
/// Versioned documents retain unknown properties. The browser gets only the
/// intersection of declared fields and safe input types, never the raw options.
/// </summary>
internal static partial class PluginOptions
{
    public static string Key(this JsonObject obj, string name) =>
        obj.Select(kv => kv.Key).SingleOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name;

    public static JsonNode? At(this JsonObject obj, string name) => obj[obj.Key(name)];
    public static string Text(this JsonObject obj, string name) => obj.At(name)?.GetValue<string>() ?? "";
    public static void Set(this JsonObject obj, string name, JsonNode? value) => obj[obj.Key(name)] = value;

    private static bool Allowed(PluginField field) => field.Type == "env"
        ? field.Name.EndsWith("Env", StringComparison.OrdinalIgnoreCase)
        : field.Type is "string" or "path" or "directory" or "enum" or "int" or "bool" or "json"
            && !SensitiveName().IsMatch(field.Name);

    public static ProviderDescriptor? Available(IConnectorRegistry catalog, string role, JsonObject item)
    {
        var provider = item.Text("ProviderId");
        var descriptor = catalog.Entries.FirstOrDefault(e => e.Descriptor.Id == provider &&
            e.Descriptor.Role == role)?.Descriptor;
        if (descriptor is null || descriptor.Fields.Any(f => !Allowed(f))) return null;
        if ((item.At("OptionsVersion")?.GetValue<int>() ?? 1) != descriptor.OptionsVersion ||
            (item.At("SemanticVersion")?.GetValue<int>() ?? 1) != descriptor.SemanticVersion)
            return null;
        return descriptor;
    }

    public static object Resource(IConnectorRegistry catalog, string role, string name, JsonObject item)
    {
        var descriptor = Available(catalog, role, item);
        var options = new JsonObject();
        if (descriptor is not null && item.At("Options") is JsonObject raw)
        {
            foreach (var field in descriptor.Fields)
            {
                if (raw.At(field.Name) is JsonNode value && Valid(field, value))
                    options[field.Name] = value.DeepClone();
            }
        }

        return new
        {
            name, role, providerId = item.Text("ProviderId"), instanceId = item.Text("InstanceId"),
            optionsVersion = item.At("OptionsVersion")?.GetValue<int>() ?? descriptor?.OptionsVersion,
            readOnly = descriptor is null,
            reasonCode = descriptor is not null ? null :
                catalog.Entries.Any(e => e.Descriptor.Id == item.Text("ProviderId") && e.Descriptor.Role == role)
                    ? "plugin_options_unsupported" : "plugin_missing",
            options
        };
    }

    public static void Merge(IConnectorRegistry catalog, string role, JsonObject original, JsonObject changes)
    {
        if (original.Count > 0 && Available(catalog, role, original) is null)
            throw new InvalidOperationException("plugin_options_readonly");
        var id = changes.At("ProviderId") is null ? original.Text("ProviderId") : changes.Text("ProviderId");
        if (original.Count > 0 && original.Text("ProviderId") != id)
            throw new InvalidOperationException("plugin_provider_changed");
        if (original.Count == 0)
        {
            var declared = catalog.Resolve(role, id).Descriptor;
            original.Set("OptionsVersion", declared.OptionsVersion);
            original.Set("SemanticVersion", declared.SemanticVersion);
        }
        original.Set("ProviderId", id);
        var provider = Available(catalog, role, original) ?? throw new InvalidOperationException("plugin_missing");
        if (changes.At("OptionsVersion") is JsonNode version && version.GetValue<int>() != provider.OptionsVersion)
            throw new InvalidOperationException("plugin_options_unsupported");
        original.Set("OptionsVersion", provider.OptionsVersion);
        if (original.At("Options") is null) original.Set("Options", new JsonObject());
        var options = original.At("Options")!.AsObject();
        if (changes.At("Options") is JsonObject patch)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in patch)
            {
                var field = provider.Fields.SingleOrDefault(f => f.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
                if (!seen.Add(key) || field is null || !Allowed(field) || value is not null && !Valid(field, value))
                    throw new ArgumentException("plugin_option_invalid");
                if (value is null) options.Remove(options.Key(field.Name));
                else options.Set(field.Name, value.DeepClone());
            }
        }
        else if (changes.ContainsKey(changes.Key("Options"))) throw new ArgumentException("plugin_option_invalid");

        foreach (var field in provider.Fields.Where(f => f.Required))
        {
            if (field.DependsOn is not null && !string.Equals(options.At(field.DependsOn)?.ToString(),
                field.EqualsValue, StringComparison.OrdinalIgnoreCase)) continue;
            if (options.At(field.Name) is not JsonNode value || string.IsNullOrWhiteSpace(value.ToString()) || !Valid(field, value))
                throw new ArgumentException("plugin_option_required");
        }
    }

    private static bool Valid(PluginField field, JsonNode node)
    {
        if (field.Type == "json") return node is JsonObject map && map.All(kv =>
            !SensitiveName().IsMatch(kv.Key) && kv.Value?.GetValueKind() is JsonValueKind.String or
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null);
        if (node is not JsonValue scalar) return false;
        if (field.Type == "bool") return scalar.TryGetValue<bool>(out _);
        if (field.Type == "int") return scalar.TryGetValue<int>(out int number) &&
            !(number < field.Minimum || number > field.Maximum);
        if (!scalar.TryGetValue<string>(out string? text)) return false;
        if (field.Type == "env") return EnvironmentName().IsMatch(text);
        if (field.Type == "enum") return field.Choices?.Contains(text, StringComparer.Ordinal) == true;
        return !EmbeddedCredentials().IsMatch(text);
    }

    [GeneratedRegex(@"password|passwd|pwd|connectionstring|token|secret|credential|apikey|privatekey|webhookurl", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveName();

    [GeneratedRegex(@"^[_a-zA-Z][_a-zA-Z0-9]*$")]
    private static partial Regex EnvironmentName();

    [GeneratedRegex(@"(?:password|pwd|token|secret)\s*=|://[^/\s]+@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedCredentials();
}
