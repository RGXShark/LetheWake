using System.Text.Json;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.PluginHost;
using Xunit;

namespace LetheWake.Tests;

public sealed class PluginPackageTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("lw-package-");
    private string Enabled => Path.Combine(_root.FullName, "enabled.json");

    private object Candidate(string package, string id = "fixture.orders", string role = "source",
        int major = 1, int minor = 0, string entry = "Fixture.dll", string? runtime = null,
        bool duplicateContracts = false, bool missingDependencyFile = false)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root.FullName, package, "1.0.0")).FullName;
        // Deliberately invalid binaries: all these failures must precede loading the entry.
        File.WriteAllText(Path.Combine(dir, "Fixture.dll"), "not an assembly");
        if (!missingDependencyFile) File.WriteAllText(Path.Combine(dir, "Fixture.deps.json"), "{}");
        if (duplicateContracts) File.WriteAllText(Path.Combine(dir, "LetheWake.Contracts.dll"), "wrong contract");
        File.WriteAllText(Path.Combine(dir, "plugin.json"), JsonSerializer.Serialize(new
        {
            manifestVersion = 1, packageId = package, packageVersion = "1.0.0", contractMajor = major, minContractMinor = minor,
            entryAssembly = entry, entryType = "Fixture.Factory", runtimeIdentifiers = runtime is null ? Array.Empty<string>() : [runtime],
            exports = new[] { new { id, role, semanticVersion = 1, optionsVersion = 1, capabilities = new[] { "full" } } }
        }));
        return new { packageId = package, packageVersion = "1.0.0", sha256 = PluginCatalog.Digest(dir) };
    }

    private void Enable(params object[] packages) =>
        File.WriteAllText(Enabled, JsonSerializer.Serialize(new { packages }));

    [Fact]
    public void UnlistedManifestsNeverExecuteAndNoDirectoryIsNeeded()
    {
        using var empty = PluginCatalog.Load(Path.Combine(_root.FullName, "absent"));
        _ = Candidate("unlisted");
        using var unlisted = PluginCatalog.Load(_root.FullName);
        Assert.Empty(unlisted.Entries);
        Assert.Empty(unlisted.Diagnostics);
        Assert.Equal(empty.CatalogVersion, unlisted.CatalogVersion);
    }

    [Fact]
    public void StaticValidationRejectsUnsupportedOrUntrustedPackagesWithoutLoadingAnyOfThem()
    {
        var changed = Candidate("tampered");
        File.WriteAllText(Path.Combine(_root.FullName, "tampered", "1.0.0", "other.dat"), "modified");
        Enable(changed, Candidate("reserved", "lethewake.oracle"), Candidate("major", major: 2),
            Candidate("minor", minor: 1), Candidate("entry", entry: "../other.dll"), Candidate("platform", runtime: "unsupported-platform"),
            Candidate("contracts", duplicateContracts: true), Candidate("missingdeps", missingDependencyFile: true),
            Candidate("role", role: "custom"), new { packageId = "missing", packageVersion = "1.0.0", sha256 = "" });
        using var registry = PluginCatalog.Load(_root.FullName);
        var errors = registry.Diagnostics.ToDictionary(x => x.PackageId, x => x.Code);
        Assert.Empty(registry.Entries);
        Assert.Equal("plugin_digest_mismatch", errors["tampered"]);
        Assert.Equal("plugin_id_conflict", errors["reserved"]);
        Assert.Equal("plugin_contract_incompatible", errors["major"]);
        Assert.Equal("plugin_contract_incompatible", errors["minor"]);
        Assert.Equal("plugin_manifest_invalid", errors["entry"]);
        Assert.Equal("plugin_platform_incompatible", errors["platform"]);
        Assert.Equal("plugin_contract_duplicate", errors["contracts"]);
        Assert.Equal("plugin_dependency_missing", errors["missingdeps"]);
        Assert.Equal("plugin_role_invalid", errors["role"]);
        Assert.Equal("plugin_missing", errors["missing"]);
    }

    [Fact]
    public void DuplicateProviderRejectsBothEntrantsInEitherOrder()
    {
        var a = Candidate("first");
        var b = Candidate("second");
        Enable(a, b);
        using var left = PluginCatalog.Load(_root.FullName);
        Enable(b, a);
        using var right = PluginCatalog.Load(_root.FullName);
        Assert.Equal(2, left.Diagnostics.Count);
        Assert.All(left.Diagnostics, error => Assert.Equal("plugin_id_conflict", error.Code));
        Assert.Equal(left.CatalogVersion, right.CatalogVersion);
        Assert.Empty(right.Entries);
        Enable(a, a);
        using var duplicate = PluginCatalog.Load(_root.FullName);
        Assert.Equal("plugin_id_conflict", Assert.Single(duplicate.Diagnostics).Code);
    }

    [Fact]
    public void ReorderedLocksKeepTheSameGenerationButDisabledPackagesRequireRestart()
    {
        var a = Candidate("first");
        var b = Candidate("second");
        Enable(a, b);
        using var initial = PluginCatalog.Load(_root.FullName);
        var active = Assert.IsAssignableFrom<ICatalogStatus>(initial);
        Assert.False(active.RestartRequired);
        Enable(b, a);
        Assert.False(active.RestartRequired);
        Enable();
        Assert.True(active.RestartRequired);
        using var replacement = PluginCatalog.Load(_root.FullName);
        Assert.NotEqual(initial.CatalogVersion, replacement.CatalogVersion);
        Assert.Empty(replacement.Diagnostics);
        Assert.Equal(2, initial.Diagnostics.Count);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"packages":[],"packages":[]}""")]
    [InlineData("""{"packages":[null]}""")]
    [InlineData("""{"packages":[{"packageId":"../escape","packageVersion":"1.0.0","sha256":"bogus"}]}""")]
    public void MalformedLockDoesNotResolveOrExposeUntrustedText(string json)
    {
        File.WriteAllText(Enabled, json);
        using var registry = PluginCatalog.Load(_root.FullName);
        Assert.Empty(registry.Entries);
        var issue = Assert.Single(registry.Diagnostics);
        Assert.Equal("enabled.json", issue.PackageId);
        Assert.Equal("plugin_manifest_invalid", issue.Code);
        Assert.Null(issue.Detail);
    }

    [Fact]
    public void WholeDirectoryDigestIsOrderIndependentAndCoversRelativeNames()
    {
        var a = _root.CreateSubdirectory("a");
        var b = _root.CreateSubdirectory("b");
        File.WriteAllText(Path.Combine(a.FullName, "x"), "X");
        File.WriteAllText(Path.Combine(a.FullName, "y"), "Y");
        File.WriteAllText(Path.Combine(b.FullName, "y"), "Y");
        File.WriteAllText(Path.Combine(b.FullName, "x"), "X");
        Assert.Equal(PluginCatalog.Digest(a.FullName), PluginCatalog.Digest(b.FullName));
        File.Move(Path.Combine(b.FullName, "y"), Path.Combine(b.FullName, "z"));
        Assert.NotEqual(PluginCatalog.Digest(a.FullName), PluginCatalog.Digest(b.FullName));
    }

    public void Dispose() => _root.Delete(true);
}
