using System.Security.Cryptography;
using System.Text.Json;
using LetheWake.Contracts.Plugins.V1;

namespace LetheWake.PluginHost;

/// <summary>
/// Immutable external provider catalog for a single host lifetime. Do not dispose it
/// before all sessions started from this snapshot have terminated.
/// </summary>
public sealed class PluginCatalog : IConnectorRegistry, ICatalogStatus
{
    private readonly string _enabledPath;
    private readonly string? _selection;

    public bool RestartRequired => _selection != Selection();

    private string? Selection()
    {
        try
        {
            if (!File.Exists(_enabledPath)) return null;
            var file = PluginPackage.Read<EnabledFile>(_enabledPath);
            return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                file.Packages.OrderBy(p => p.PackageId, StringComparer.Ordinal)
                    .ThenBy(p => p.PackageVersion, StringComparer.Ordinal).ThenBy(p => p.Sha256, StringComparer.Ordinal))));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or PackageException or ArgumentException or NullReferenceException)
        {
            return "unavailable";
        }
    }
    private sealed record Candidate(Manifest Manifest, string Directory, string Hash);
    private readonly List<(PackageLoadContext Context, IPluginFactory Factory)> _loaded = [];
    private readonly List<PluginEntry> _entries = [];
    private readonly List<PluginDiagnostic> _diagnostics = [];
    private bool _disposed;

    private PluginCatalog(string? directory)
    {
        Entries = _entries.AsReadOnly();
        Diagnostics = _diagnostics.AsReadOnly();
        var root = Path.GetFullPath(string.IsNullOrWhiteSpace(directory) ? "plugins" : directory, AppContext.BaseDirectory);
        var enabled = Path.Combine(root, "enabled.json");
        _enabledPath = enabled;
        _selection = Selection();
        if (File.Exists(enabled))
        {
            try
            {
                PluginPackage.RequirePlainPath(root);
                Discover(root, PluginPackage.Read<EnabledFile>(enabled).Packages);
            }
            catch (Exception error)
            {
                Diagnose("enabled.json", error);
            }
        }

        // Changes in the registration result, including previously missing packages,
        // invalidate catalog metadata even if enabled.json itself did not change.
        var signature = new
        {
            PluginPackage.ContractMajor,
            PluginPackage.ContractMinor,
            Selection = _selection,
            Providers = _entries.Select(e => new { e.PackageId, e.PackageVersion, e.Digest, e.Descriptor.Role, e.Descriptor.Id }),
            Errors = _diagnostics.OrderBy(d => d.PackageId, StringComparer.Ordinal).ThenBy(d => d.Code, StringComparer.Ordinal)
        };
        CatalogVersion = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(signature)));
    }

    public IReadOnlyList<PluginEntry> Entries { get; }
    public IReadOnlyList<PluginDiagnostic> Diagnostics { get; }
    public string CatalogVersion { get; }

    public static IConnectorRegistry Load(string? directory = null) => new PluginCatalog(directory);

    public static string Digest(string packageDirectory) => PluginPackage.Digest(packageDirectory);

    private void Discover(string root, LockEntry[] locks)
    {
        var candidates = new List<Candidate>();
        if (locks.Any(item => item is null)) throw new PackageException("plugin_manifest_invalid");
        foreach (var group in locks.GroupBy(item => item.PackageId, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            try
            {
                if (group.Count() != 1) throw new PackageException("plugin_id_conflict");
                var item = group.First();
                if (!PluginPackage.ValidId(item.PackageId) || !PluginPackage.ValidVersion(item.PackageVersion))
                    throw new PackageException("plugin_manifest_invalid");

                var package = Path.Combine(root, item.PackageId);
                var folder = Path.Combine(package, item.PackageVersion);
                PluginPackage.RequirePlainPath(package);
                PluginPackage.RequirePlainPath(folder);
                var hash = Digest(folder);
                if (!hash.Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new PackageException("plugin_digest_mismatch");
                var manifest = PluginPackage.Validate(folder);
                if (manifest.PackageId != item.PackageId || manifest.PackageVersion != item.PackageVersion)
                    throw new PackageException("plugin_manifest_mismatch");
                candidates.Add(new Candidate(manifest, folder, hash));
            }
            catch (Exception error)
            {
                Diagnose(PluginPackage.ValidId(group.Key) ? group.Key : "enabled.json", error);
            }
        }

        // Identify all contenders before invoking any entry code. Never choose the
        // first package just because it happened to come first in a deployment file.
        var conflicts = candidates.SelectMany(c => c.Manifest.Exports)
            .GroupBy(e => (e.Role, e.Id)).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        foreach (var package in candidates)
        {
            if (package.Manifest.Exports.Any(e => conflicts.Contains((e.Role, e.Id))))
            {
                _diagnostics.Add(new PluginDiagnostic(package.Manifest.PackageId, "plugin_id_conflict"));
                continue;
            }
            try
            {
                Activate(package);
            }
            catch (Exception error)
            {
                Diagnose(package.Manifest.PackageId, error);
            }
        }
    }

    private void Activate(Candidate candidate)
    {
        var item = candidate.Manifest;
        var context = new PackageLoadContext(candidate.Directory, item);
        IPluginFactory? factory = null;
        try
        {
            var entry = context.LoadEntry(Path.Combine(candidate.Directory, item.EntryAssembly));
            var type = entry.GetType(item.EntryType, throwOnError: true)!;
            if (type.Assembly != entry || type.IsAbstract || !type.IsPublic || !typeof(IPluginFactory).IsAssignableFrom(type))
                throw new PackageException("plugin_entry_invalid");
            factory = (IPluginFactory)Activator.CreateInstance(type)!;
            var implementations = factory.Providers.ToArray();
            if (implementations.Length != item.Exports.Length) throw new PackageException("plugin_manifest_mismatch");
            var exports = new List<PluginEntry>();
            foreach (var declared in item.Exports)
            {
                var provider = implementations.SingleOrDefault(p => p.Descriptor.Role == declared.Role && p.Descriptor.Id == declared.Id);
                if (provider is null || !Matches(declared, provider)) throw new PackageException("plugin_manifest_mismatch");
                exports.Add(new PluginEntry(provider, item.PackageId, item.PackageVersion, candidate.Hash));
            }
            _loaded.Add((context, factory));
            _entries.AddRange(exports);
        }
        catch
        {
            Release(context, factory);
            throw;
        }
    }

    private static bool Matches(Export export, IProvider provider)
    {
        var d = provider.Descriptor;
        if (d.SemanticVersion != export.SemanticVersion || d.OptionsVersion != export.OptionsVersion ||
            !d.Capabilities.Order(StringComparer.Ordinal).SequenceEqual(export.Capabilities.Order(StringComparer.Ordinal))) return false;
        if (d.Fields.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1) ||
            d.Fields.Any(f => string.IsNullOrWhiteSpace(f.Name) || string.IsNullOrWhiteSpace(f.LabelEn) ||
                string.IsNullOrWhiteSpace(f.LabelZh) || f.Type is not ("string" or "path" or "directory" or "int" or "bool" or "enum" or "env" or "json") ||
                f.Type == "env" && !f.Name.EndsWith("Env", StringComparison.OrdinalIgnoreCase) ||
                f.Minimum > f.Maximum || f.Type == "enum" && f.Choices is not { Count: > 0 }))
            return false;
        return export.Role switch
        {
            "source" => provider is ISourceConnector && (!d.Has("partition") || provider is IPartitionSourceConnector)
                && !(d.Has("appendOnly") && d.Has("delete")),
            "sink" => provider is ISinkConnector && (!d.Has("ddl") || provider is ITargetSchema)
                && (!d.Has("inspect") || provider is IInspectableSinkConnector)
                && (!d.Has("repair") || d.Has("inspect") && provider is IRepairableSinkConnector),
            "transform" => provider is ITransformConnector,
            _ => false
        };
    }

    private void Diagnose(string id, Exception error)
    {
        // Never expose plugin-provided exception text, user options or absolute paths.
        var origin = error.GetBaseException();
        var code = origin switch
        {
            PackageException problem => problem.Message,
            DirectoryNotFoundException or FileNotFoundException => "plugin_missing",
            JsonException => "plugin_manifest_invalid",
            FileLoadException or BadImageFormatException => "plugin_dependency_incompatible",
            _ => "plugin_load_failed"
        };
        _diagnostics.Add(new PluginDiagnostic(id, code));
    }

    private void Release(PackageLoadContext context, IPluginFactory? factory)
    {
        try
        {
            (factory as IDisposable)?.Dispose();
        }
        catch (Exception error)
        {
            Diagnose(context.Name!, error);
        }
        finally
        {
            context.Unload();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _entries.Clear();
        foreach (var (context, factory) in _loaded) Release(context, factory);
        _loaded.Clear();
    }
}
