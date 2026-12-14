using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LetheWake.PluginHost;

internal sealed record LockEntry(string PackageId, string PackageVersion, string Sha256);
internal sealed record EnabledFile(LockEntry[] Packages);
internal sealed record Export(string Id, string Role, int SemanticVersion, int OptionsVersion, string[] Capabilities);
internal sealed record Manifest(int ManifestVersion, string PackageId, string PackageVersion, int ContractMajor,
    int MinContractMinor, string EntryAssembly, string EntryType, Export[] Exports, string[]? RuntimeIdentifiers = null);

internal sealed class PackageException(string code) : Exception(code);

/// <summary>
/// Shared with the SDK's offline pack tool. These checks never instantiate or execute plugin code.
/// The lock lives outside the immutable version directory, so it cannot hash itself.
/// </summary>
internal static partial class PluginPackage
{
    public const int ContractMajor = 1;
    public const int ContractMinor = 0;
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        WriteIndented = true
    };

    [GeneratedRegex(@"\A[a-z][a-z0-9]*(?:[.-][a-z0-9]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_.-]*\.dll\z", RegexOptions.CultureInvariant)]
    private static partial Regex EntryPattern();

    public static bool ValidId(string? value) => value is { Length: <= 128 } && IdPattern().IsMatch(value);

    public static bool ValidVersion(string? value) => value is { Length: <= 80 } && VersionPattern().IsMatch(value);

    public static void RequirePlainPath(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new PackageException("plugin_invalid_path");
        }
    }

    public static T Read<T>(string path) where T : class
    {
        RequirePlainPath(path);
        using var stream = File.OpenRead(path);
        if (stream.Length > 1024 * 1024) throw new PackageException("plugin_manifest_invalid");
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowDuplicateProperties = false });
        return document.Deserialize<T>(Json) ?? throw new PackageException("plugin_manifest_invalid");
    }

    private static IEnumerable<string> Files(string path)
    {
        RequirePlainPath(path);
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            RequirePlainPath(entry);
            if (Directory.Exists(entry))
            {
                foreach (var file in Files(entry)) yield return file;
            }
            else
            {
                yield return entry;
            }
        }
    }

    public static string Digest(string directory)
    {
        var root = Path.GetFullPath(directory);
        var files = Files(root)
            .Select(file => Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in files)
        {
            // Each entry is UTF-8 relative name, zero terminator, then exactly 32 digest bytes.
            hash.AppendData(Encoding.UTF8.GetBytes(file));
            hash.AppendData([0]);
            using var input = File.OpenRead(Path.Combine(root, file));
            hash.AppendData(SHA256.HashData(input));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public static Manifest Validate(string directory, bool checkRuntime = true)
    {
        var item = Read<Manifest>(Path.Combine(directory, "plugin.json"));
        if (item.ManifestVersion != 1 || !ValidId(item.PackageId) || !ValidVersion(item.PackageVersion)
            || !EntryPattern().IsMatch(item.EntryAssembly) || string.IsNullOrWhiteSpace(item.EntryType)
            || item.Exports.Length == 0)
        {
            throw new PackageException("plugin_manifest_invalid");
        }
        if (item.ContractMajor != ContractMajor || item.MinContractMinor is < 0 or > ContractMinor)
        {
            throw new PackageException("plugin_contract_incompatible");
        }
        if (checkRuntime && item.RuntimeIdentifiers is { Length: > 0 } platforms &&
            !platforms.Contains(RuntimeInformation.RuntimeIdentifier, StringComparer.OrdinalIgnoreCase))
        {
            throw new PackageException("plugin_platform_incompatible");
        }

        var entry = Path.Combine(directory, item.EntryAssembly);
        if (!File.Exists(entry) || !File.Exists(Path.ChangeExtension(entry, ".deps.json")))
        {
            throw new PackageException("plugin_dependency_missing");
        }
        if (Files(directory).Any(file => Path.GetFileName(file).Equals("LetheWake.Contracts.dll", StringComparison.OrdinalIgnoreCase)))
        {
            throw new PackageException("plugin_contract_duplicate");
        }

        var ids = new HashSet<(string, string)>();
        foreach (var export in item.Exports)
        {
            if (export is null || !ValidId(export.Id) || export.SemanticVersion < 1 || export.OptionsVersion < 1)
            {
                throw new PackageException("plugin_manifest_invalid");
            }
            if (export.Id.StartsWith("lethewake.", StringComparison.Ordinal) || !ids.Add((export.Role, export.Id)))
            {
                throw new PackageException("plugin_id_conflict");
            }

            string[] allowed = export.Role switch
            {
                "source" => ["describe", "preview", "full", "orderedSequence", "appendOnly", "delete", "acknowledge", "partition", "splits"],
                "sink" => ["write", "verify", "delete", "upsert", "ddl", "appendOnly", "inspect", "repair"],
                "transform" => ["transform", "filter"],
                _ => throw new PackageException("plugin_role_invalid")
            };
            if (export.Capabilities.Length != export.Capabilities.Distinct(StringComparer.Ordinal).Count() ||
                export.Capabilities.Any(capability => !allowed.Contains(capability, StringComparer.Ordinal) &&
                    !(export.Role == "source" && ValidId(capability) &&
                        capability.StartsWith("strategy.", StringComparison.Ordinal))))
            {
                throw new PackageException("plugin_capability_unsupported");
            }
        }
        return item;
    }
}
