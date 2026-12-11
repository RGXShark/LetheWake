using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// Automated architectural boundary gates inspired by Semevia Charter Rule 9.
/// Enforces module dependency isolation, target-based adapter gating, and single-SQL-emission-point invariants.
/// </summary>
public sealed partial class ArchitectureTests
{
    [Fact]
    public void ContractsProject_HasZeroProjectOrPackageReferences()
    {
        var repoRoot = FindRepoRoot();
        var csprojPath = Path.Combine(repoRoot, "src", "LetheWake.Contracts", "LetheWake.Contracts.csproj");
        var doc = XDocument.Load(csprojPath);

        Assert.Empty(doc.Descendants("ProjectReference"));
        Assert.Empty(doc.Descendants("PackageReference"));
    }

    [Fact]
    public void CoreProject_ReferencesOnlyContractsAndNoDatabaseDrivers()
    {
        var repoRoot = FindRepoRoot();
        var csprojPath = Path.Combine(repoRoot, "src", "LetheWake.Core", "LetheWake.Core.csproj");
        var doc = XDocument.Load(csprojPath);

        Assert.Empty(doc.Descendants("PackageReference"));
        var projectRefs = doc.Descendants("ProjectReference")
            .Select(e => e.Attribute("Include")?.Value ?? string.Empty)
            .ToList();

        Assert.Single(projectRefs);
        Assert.Contains("LetheWake.Contracts.csproj", projectRefs[0], StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("src/LetheWake.Host.Cli/LetheWake.Host.Cli.csproj")]
    [InlineData("src/LetheWake.Host.Web/LetheWake.Host.Web.csproj")]
    public void HostProjects_GateAdaptersByTargetCondition(string relativeCsproj)
    {
        var repoRoot = FindRepoRoot();
        var csprojPath = Path.Combine(repoRoot, relativeCsproj);
        var doc = XDocument.Load(csprojPath);

        var adapterRefs = doc.Descendants("ProjectReference")
            .Where(e => (e.Attribute("Include")?.Value ?? string.Empty).Contains("Adapters", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.NotEmpty(adapterRefs);
        foreach (var reference in adapterRefs)
        {
            var condition = reference.Attribute("Condition")?.Value;
            Assert.False(
                string.IsNullOrWhiteSpace(condition),
                $"Adapter ProjectReference '{reference.Attribute("Include")?.Value}' in '{relativeCsproj}' must carry a target Condition.");
        }
    }

    [Fact]
    public void WatchdogHost_IsCompletelyDecoupledFromAdaptersAndMainHosts()
    {
        var repoRoot = FindRepoRoot();
        var csprojPath = Path.Combine(repoRoot, "src", "LetheWake.Host.Watchdog", "LetheWake.Host.Watchdog.csproj");
        var doc = XDocument.Load(csprojPath);

        Assert.Empty(doc.Descendants("PackageReference"));
        var projectRefs = doc.Descendants("ProjectReference")
            .Select(e => e.Attribute("Include")?.Value ?? string.Empty)
            .ToList();

        Assert.Equal(2, projectRefs.Count);
        Assert.Contains(projectRefs, r => r.Contains("LetheWake.Contracts.csproj", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(projectRefs, r => r.Contains("LetheWake.Core.csproj", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(projectRefs, r => r.Contains("Adapters", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(projectRefs, r => r.Contains("Host.Cli", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(projectRefs, r => r.Contains("Host.Web", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SourceAndSinkAdapters_NeverEmitRawSqlOutsideTranslationWriters()
    {
        var repoRoot = FindRepoRoot();
        var adapterDirs = new[]
        {
            Path.Combine(repoRoot, "src", "Adapters", "LetheWake.Sources.Oracle"),
            Path.Combine(repoRoot, "src", "Adapters", "LetheWake.Sources.MySql"),
            Path.Combine(repoRoot, "src", "Adapters", "LetheWake.Sink.Doris"),
            Path.Combine(repoRoot, "src", "LetheWake.Host.Cli"),
            Path.Combine(repoRoot, "src", "LetheWake.Host.Web"),
            Path.Combine(repoRoot, "src", "LetheWake.Host.Watchdog")
        };

        var violations = new List<string>();
        foreach (var dir in adapterDirs)
        {
            Assert.True(Directory.Exists(dir), $"Expected adapter directory to exist: {dir}");
            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                    file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var text = File.ReadAllText(file);
                if (ForbiddenSqlPattern().IsMatch(text))
                {
                    violations.Add(Path.GetRelativePath(repoRoot, file));
                }
            }
        }

        Assert.Empty(violations);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LetheWake.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate LetheWake.slnx from test output directory.");
    }

    [GeneratedRegex(
        @"""[^""]*\b(ALTER\s+TABLE|DELETE\s+FROM|REFRESH\s+MATERIALIZED\s+VIEW|SHOW\s+PARTITIONS|CREATE\s+TABLE|SELECT\s+\{)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForbiddenSqlPattern();
}
