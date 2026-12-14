using System.Reflection;
using System.Runtime.Loader;
using LetheWake.Contracts.Plugins.V1;

namespace LetheWake.PluginHost;

/// <summary>Only the host's contract identity and runtime framework are shared between packages.</summary>
internal sealed class PackageLoadContext : AssemblyLoadContext
{
    private static readonly Assembly s_contracts = typeof(IPluginFactory).Assembly;
    private readonly string _directory;
    private readonly AssemblyDependencyResolver _resolver;

    public PackageLoadContext(string directory, Manifest manifest)
        : base($"{manifest.PackageId}/{manifest.PackageVersion}", isCollectible: true)
    {
        _directory = Path.GetFullPath(directory);
        _resolver = new AssemblyDependencyResolver(Path.Combine(_directory, manifest.EntryAssembly));
    }

    private string RequirePackageFile(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            throw new PackageException("plugin_dependency_missing");

        var relative = Path.GetRelativePath(_directory, path);
        if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar).Contains(".."))
            throw new PackageException("plugin_invalid_path");

        PluginPackage.RequirePlainPath(path);
        return path;
    }

    private Assembly ReadAssembly(string path)
    {
        // Do not hold a native file handle on managed plugins until collection.
        using var file = File.OpenRead(RequirePackageFile(path));
        return LoadFromStream(file);
    }

    public Assembly LoadEntry(string file)
    {
        var entry = ReadAssembly(file);
        var seen = new HashSet<Assembly>();
        var pending = new Queue<Assembly>();
        pending.Enqueue(entry);
        while (pending.TryDequeue(out var assembly))
        {
            if (!seen.Add(assembly)) continue;
            foreach (var name in assembly.GetReferencedAssemblies())
            {
                var dependency = LoadFromAssemblyName(name);
                if (GetLoadContext(dependency) == this) pending.Enqueue(dependency);
            }
        }
        return entry;
    }

    protected override Assembly Load(AssemblyName name)
    {
        var contract = s_contracts.GetName();
        if (string.Equals(name.Name, contract.Name, StringComparison.OrdinalIgnoreCase))
        {
            if (name.Version?.Major != contract.Version?.Major || name.Version?.Minor > contract.Version?.Minor ||
                !(name.GetPublicKeyToken() ?? []).SequenceEqual(contract.GetPublicKeyToken() ?? []))
            {
                throw new PackageException("plugin_contract_incompatible");
            }
            return s_contracts;
        }
        if (name.Name is "LetheWake.Core" or "LetheWake.PluginHost" or "LetheWake.Sdk.Testing" ||
            name.Name?.StartsWith("LetheWake.Host.", StringComparison.OrdinalIgnoreCase) == true)
            throw new PackageException("plugin_dependency_forbidden");

        // A private dependency must resolve within this package, even when another plugin
        // or the application has already loaded an assembly with the same simple name.
        var path = _resolver.ResolveAssemblyToPath(name);
        if (path is not null)
        {
            var actual = AssemblyName.GetAssemblyName(RequirePackageFile(path));
            if (name.Version != actual.Version || !AssemblyName.ReferenceMatchesDefinition(name, actual) ||
                !(name.GetPublicKeyToken() ?? []).SequenceEqual(actual.GetPublicKeyToken() ?? []))
                throw new PackageException("plugin_dependency_incompatible");
            return ReadAssembly(path);
        }

        // Signed BCL references may bind to the framework bundled with a single-file host.
        var runtimeName = name.Name is "System" or "netstandard" or "mscorlib" or "Microsoft.CSharp"
            or "Microsoft.VisualBasic" or "Microsoft.VisualBasic.Core" or "WindowsBase" ||
            name.Name?.StartsWith("System.", StringComparison.Ordinal) == true ||
            name.Name?.StartsWith("Microsoft.Win32.", StringComparison.Ordinal) == true;
        if (runtimeName && Convert.ToHexStringLower(name.GetPublicKeyToken() ?? []) is
            "b03f5f7f11d50a3a" or "7cec85d7bea7798e" or "cc7b13ffcd2ddd51" or "b77a5c561934e089")
            return Default.LoadFromAssemblyName(name);

        throw new PackageException("plugin_dependency_missing");
    }

    protected override nint LoadUnmanagedDll(string unmanagedDllName) =>
        LoadUnmanagedDllFromPath(RequirePackageFile(_resolver.ResolveUnmanagedDllToPath(unmanagedDllName)));
}
