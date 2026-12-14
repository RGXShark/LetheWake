using System.Text.Json;
using LetheWake.PluginHost;

namespace LetheWake.Sdk;

/// <summary>Checks package metadata without loading the entry assembly or probing a database.</summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            if (args is ["validate", var directory])
            {
                Console.WriteLine(JsonSerializer.Serialize(Inspect(directory), PluginPackage.Json));
                return 0;
            }
            if (args is ["lock", var root, .. var versions] && versions.Length > 0)
            {
                var entries = new List<LockEntry>();
                var names = new HashSet<string>(StringComparer.Ordinal);
                var providers = new HashSet<(string, string)>();
                PluginPackage.RequirePlainPath(root);
                foreach (var pair in versions)
                {
                    var parts = pair.Split('/');
                    if (parts.Length != 2 || !PluginPackage.ValidId(parts[0]) || !PluginPackage.ValidVersion(parts[1]))
                        throw new PackageException("plugin_manifest_invalid");
                    if (!names.Add(parts[0])) throw new PackageException("plugin_id_conflict");
                    var idFolder = Path.Combine(root, parts[0]);
                    PluginPackage.RequirePlainPath(idFolder);
                    var path = Path.Combine(idFolder, parts[1]);
                    PluginPackage.RequirePlainPath(path);
                    var manifest = PluginPackage.Validate(path, checkRuntime: false);
                    if (manifest.PackageId != parts[0] || manifest.PackageVersion != parts[1])
                        throw new PackageException("plugin_manifest_mismatch");
                    if (manifest.Exports.Any(export => !providers.Add((export.Role, export.Id))))
                        throw new PackageException("plugin_id_conflict");
                    entries.Add(new LockEntry(parts[0], parts[1], PluginPackage.Digest(path)));
                }

                var output = Path.Combine(root, "enabled.json");
                var staging = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    var enabled = new EnabledFile(entries.OrderBy(e => e.PackageId, StringComparer.Ordinal).ToArray());
                    File.WriteAllBytes(staging, JsonSerializer.SerializeToUtf8Bytes(enabled, PluginPackage.Json));
                    File.Move(staging, output, overwrite: true);
                }
                finally
                {
                    File.Delete(staging);
                }
                Console.WriteLine(output);
                return 0;
            }
            Console.Error.WriteLine("validate <directory> | lock <plugin-root> <packageId/version> [...]");
            return 2;
        }
        catch (Exception error) when (error is PackageException or JsonException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(error is PackageException ? error.Message : "plugin_package_unreadable");
            return 1;
        }
    }

    private static LockEntry Inspect(string directory)
    {
        var manifest = PluginPackage.Validate(directory, checkRuntime: false);
        return new LockEntry(manifest.PackageId, manifest.PackageVersion, PluginPackage.Digest(directory));
    }
}
