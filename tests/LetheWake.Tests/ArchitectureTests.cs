using System.Text.RegularExpressions;
using System.Xml.Linq;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Storage.Sqlite;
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
        AssertFrameworkOnly(doc);
        AssertRuntimeDependencies(typeof(IStateStore));
    }

    [Fact]
    public void CoreProject_ReferencesOnlyContractsAndNoDatabaseDrivers()
    {
        var repoRoot = FindRepoRoot();
        var csprojPath = Path.Combine(repoRoot, "src", "LetheWake.Core", "LetheWake.Core.csproj");
        var doc = XDocument.Load(csprojPath);

        AssertFrameworkOnly(doc);
        AssertRuntimeDependencies(typeof(SyncEngineService), "LetheWake.Contracts");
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

        AssertFrameworkOnly(doc);
        var adapterRefs = doc.Descendants("ProjectReference")
            .Where(e => Include(e).Contains("Adapters", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var features = new[]
        {
            ("Sources.Oracle", "OracleSource", "SOURCE_ORACLE", "OracleSourceAdapter", "oracle"),
            ("Sources.MySql", "MySqlSource", "SOURCE_MYSQL", "MySqlSourceAdapter", "mysql"),
            ("Sink.Doris", "DorisSink", "SINK_DORIS", "DorisStreamLoadSink", ""),
            ("Storage.Sqlite", "SqliteStorage", "STORAGE_SQLITE", "SqliteStateStore", "")
        };
        var main = File.ReadAllText(Path.Combine(Path.GetDirectoryName(csprojPath)!, "Program.cs"));
        Assert.Equal(features.Length, adapterRefs.Count);
        Assert.Equal("all", Assert.Single(doc.Descendants("LetheWakeTargets")).Value);
        Assert.Contains("LetheWakeTargets", Assert.Single(doc.Descendants("_NormalizedTargets")).Value);
        foreach (var (project, property, symbol, adapterType, target) in features)
        {
            var reference = Assert.Single(adapterRefs, e =>
                Include(e).EndsWith($"LetheWake.{project}.csproj", StringComparison.Ordinal));
            var switchName = $"Enable{property}";
            var expected = $"'$({switchName})'=='true'";
            Assert.Equal(expected, Condition(reference));
            var define = Assert.Single(doc.Descendants("DefineConstants"), e =>
                e.Value.Split(';', StringSplitOptions.TrimEntries).Contains($"LETHEWAKE_{symbol}"));
            Assert.Equal(expected, Condition(define.Parent!));
            if (target.Length > 0)
            {
                var selector = Assert.Single(doc.Descendants(switchName));
                Assert.Contains($"_NormalizedTargets.Contains(',{target},')", Condition(selector));
                Assert.Contains("$(_IsAllTargets)", Condition(selector));
            }

            // Compiling out the project and its #if block must leave no direct assembly dependency.
            var guarded = new Regex($@"(?ms)^\s*#if[ \t]+LETHEWAKE_{symbol}[ \t]*\r?\n.*?(?=^\s*#(?:else|elif|endif)\b)");
            var uses = guarded.Matches(main).Select(m => m.Value).ToList();
            Assert.Contains(uses, s => s.Contains($"new {adapterType}(", StringComparison.Ordinal));
            var unguarded = guarded.Replace(main, "");
            Assert.DoesNotContain($"new {adapterType}(", unguarded);
            Assert.DoesNotContain($"using LetheWake.{project};", unguarded);
        }
    }

    [Fact]
    public void WatchdogHost_IsCompletelyDecoupledFromAdaptersAndMainHosts()
    {
        var repoRoot = FindRepoRoot();
        var csprojPath = Path.Combine(repoRoot, "src", "LetheWake.Host.Watchdog", "LetheWake.Host.Watchdog.csproj");
        var doc = XDocument.Load(csprojPath);

        AssertFrameworkOnly(doc);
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
    public void PluginHostReferencesOnlyContractsAndIsExcludedFromMonitoring()
    {
        var root = Path.Combine(FindRepoRoot(), "src");
        var plugin = XDocument.Load(Path.Combine(root, "LetheWake.PluginHost", "LetheWake.PluginHost.csproj"));
        AssertFrameworkOnly(plugin);
        Assert.EndsWith("LetheWake.Contracts.csproj", Include(Assert.Single(plugin.Descendants("ProjectReference"))));
        AssertRuntimeDependencies(typeof(LetheWake.PluginHost.PluginCatalog), "LetheWake.Contracts");
        foreach (var name in new[] { "LetheWake.Host.Web", "LetheWake.Host.Cli" })
        {
            var host = XDocument.Load(Path.Combine(root, name, name + ".csproj"));
            Assert.Contains(host.Descendants("ProjectReference"), r => Include(r).EndsWith("LetheWake.PluginHost.csproj", StringComparison.Ordinal));
        }

        var monitor = File.ReadAllText(Path.Combine(root, "LetheWake.Host.Watchdog", "Program.cs"));
        Assert.DoesNotContain("PluginCatalog", monitor);
        Assert.DoesNotContain("ConnectorRegistry", monitor);
        Assert.DoesNotContain("HostConfiguration.ReadAsync", monitor);
        Assert.DoesNotContain("Deserialize<LetheWakeConfig>", monitor);
        Assert.DoesNotContain("DeserializeAsync<LetheWakeConfig>", monitor);
        Assert.Contains("ReadMonitorSettingsAsync", monitor);
    }

    [Fact]
    public void RecoveryUsesContractsAndCannotReachDatabaseImplementations()
    {
        var contracts = typeof(IStateStore).Assembly;
        Assert.Same(contracts, typeof(IRecoveryStore).Assembly);
        Assert.Same(contracts, typeof(RunCommit).Assembly);
        Assert.Same(contracts, typeof(TransferBatch).Assembly);
        Assert.True(typeof(IRecoveryStore).IsAssignableFrom(typeof(SqliteStateStore)));
        Assert.True(typeof(IStreamLoader).IsAssignableFrom(typeof(IDorisSink)));
        Assert.True(typeof(IPartitionManager).IsAssignableFrom(typeof(IDorisSink)));
        Assert.True(typeof(IWideTableManager).IsAssignableFrom(typeof(IDorisSink)));
        Assert.DoesNotContain(typeof(IWideTableManager).GetMethods(), method =>
            method.Name.Contains("Execute", StringComparison.Ordinal) &&
            method.GetParameters().Any(p => p.ParameterType == typeof(string)));
        var recovery = typeof(SyncEngineService).Assembly.GetTypes()
            .Where(t => t.Namespace == "LetheWake.Core.Recovery" && !t.IsNested)
            .SelectMany(t => t.GetConstructors())
            .SelectMany(c => c.GetParameters())
            .Select(p => p.ParameterType)
            .ToList();
        Assert.Contains(typeof(IRecoveryStore), recovery);
        Assert.Contains(typeof(IWideTableManager), recovery);
        Assert.DoesNotContain(typeof(IDorisSink), recovery);
        Assert.DoesNotContain(recovery, t => t.Namespace?.StartsWith("System.Data", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void AdapterProjects_NeverPullInOtherAdaptersOrHosts()
    {
        var root = Path.Combine(FindRepoRoot(), "src", "Adapters");
        var paths = Directory.GetFiles(root, "*.csproj", SearchOption.AllDirectories);
        Assert.NotEmpty(paths);
        foreach (var path in paths)
        {
            var project = XDocument.Load(path);
            foreach (var reference in project.Descendants("ProjectReference"))
            {
                var name = Path.GetFileName(Include(reference).Replace('\\', '/'));
                Assert.True(name is "LetheWake.Contracts.csproj" or "LetheWake.Core.csproj",
                    $"Unexpected project dependency {name} in {path}.");
            }

            if (!path.EndsWith("LetheWake.Sources.Oracle.csproj", StringComparison.OrdinalIgnoreCase))
            {
                Assert.DoesNotContain(project.Descendants("PackageReference"),
                    e => Include(e).StartsWith("Oracle.", StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    [Fact]
    public void AllProductionSql_IsEmittedOnlyInTranslationWriters()
    {
        var root = Path.Combine(FindRepoRoot(), "src");
        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Split('/').Any(segment => segment.Equals("obj", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("bin", StringComparison.OrdinalIgnoreCase)) ||
                relative.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) ||
                relative.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (relative.StartsWith("LetheWake.Core/Translation/", StringComparison.Ordinal)
                && relative.EndsWith("SqlWriter.cs", StringComparison.Ordinal))
            {
                continue;
            }

            var source = File.ReadAllText(file);
            foreach (var offset in FindSqlLiterals(source))
            {
                violations.Add($"{relative}:{source.AsSpan(0, offset).Count('\n') + 1}");
            }
        }

        Assert.Empty(violations);
    }

    [Theory]
    [InlineData("var probe = \"SELECT 1 FROM DUAL\";")]
    [InlineData("var probe = \"select 1\";")]
    [InlineData("var probe = \"SELECT CURRENT_TIMESTAMP\";")]
    [InlineData("var query = \"SELECT id, name FROM tasks\";")]
    [InlineData("var read = $\"SELECT {projection} FROM {table}\";")]
    [InlineData("var ddl = \"\"\"\nCREATE TABLE IF NOT EXISTS t (id INTEGER);\n\"\"\";")]
    [InlineData("cmd.CommandText = @\"DELETE FROM queue\";")]
    [InlineData("var sql = \"UPDATE sync_watermarks SET last_sequence = $seq\";")]
    [InlineData("var sql = \"INSERT OR REPLACE INTO checkpoints VALUES (@id)\";")]
    [InlineData("var sql = \"PRAGMA table_info(sync_watermarks)\";")]
    [InlineData("var sql = \"SHOW STREAM LOAD FROM db\";")]
    [InlineData("var sql = \"REFRESH MATERIALIZED VIEW db.mv AUTO\";")]
    public void SqlGate_RejectsQueriesProbesAndStateStatements(string source) =>
        Assert.Single(FindSqlLiterals(source));

    [Theory]
    [InlineData("// Probe \"SELECT 1\" is translated by the writer.")]
    [InlineData("/* \"CREATE TABLE x (id integer)\" */ Log(\"SQL statement failed\");")]
    [InlineData("throw new Exception($\"Query failed: {table.QuerySql}\");")]
    [InlineData("var sent = writer.WriteWideTableCommands(config.Database, wide);")]
    [InlineData("var label = \"Select an available source\";")]
    [InlineData("var label = \"Select a source from the list\";")]
    [InlineData("var label = \"Update time\";")]
    public void SqlGate_IgnoresCommentsMetadataAndMessages(string source) =>
        Assert.Empty(FindSqlLiterals(source));

    private static string Include(XElement element) => (string?)element.Attribute("Include") ?? "";

    private static string Condition(XElement element) =>
        string.Concat(((string?)element.Attribute("Condition") ?? "").Where(c => !char.IsWhiteSpace(c)));

    private static void AssertFrameworkOnly(XDocument project)
    {
        Assert.Empty(project.Descendants("PackageReference"));
        Assert.Empty(project.Descendants("Reference"));
    }

    private static void AssertRuntimeDependencies(Type type, params string[] allowedProjects)
    {
        var dependencies = type.Assembly.GetReferencedAssemblies().Select(a => a.Name!).Where(name =>
            !name.StartsWith("System.", StringComparison.Ordinal) && name != "System" && name != "netstandard");
        Assert.Equal(allowedProjects.Order(), dependencies.Order());
    }

    private static IEnumerable<int> FindSqlLiterals(string source)
    {
        foreach (Match token in SourceTokens().Matches(source))
        {
            var literal = token.Groups["literal"];
            if (literal.Success && ForbiddenSqlPattern().IsMatch(literal.Value))
            {
                yield return literal.Index;
            }
        }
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

    // Match comments and character literals first, then inspect only actual C# strings.
    // Delimiter back-references keep a multi-line raw string together as one token.
    [GeneratedRegex(""""
        //[^\r\n]* | /\*[\s\S]*?\*/ | '(?:\\.|[^'\\])'
        | \$*(?<delimiter>"{3,})(?<literal>[\s\S]*?)\k<delimiter>
        | (?:\$?@|@\$)"(?<literal>(?:""|[^"])*)"
        | \$?"(?<literal>(?:\\.|[^"\\])*)"
        """", RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex SourceTokens();

    [GeneratedRegex("""
        (?:\A|;)\s*(?:
            SELECT\s+(?:[\d*{:@$'(`\\\[]|[\w.]+\s*\(|CURRENT_(?:DATE|TIMESTAMP|TIME)\b|(?:DISTINCT\s+)?[\w.]+(?:\s*,|\s+(?:AS\s+\w+\s+)?FROM\b))
          | (?:ALTER|CREATE|DROP|TRUNCATE)\s+(?:(?:TEMP(?:ORARY)?|UNIQUE|MATERIALIZED)\s+)?(?:TABLE|INDEX|DATABASE|VIEW|TRIGGER)\b
          | (?:INSERT|REPLACE)\s+(?:OR\s+\w+\s+)?(?:INTO|OVERWRITE)\b
          | (?:DELETE\s+FROM|MERGE\s+INTO|UPDATE\s+\S+\s+SET|WITH\s+\S+\s+AS\s*\()
          | (?:PRAGMA\s+|REFRESH\s+MATERIALIZED\s+VIEW\b|SHOW\s+(?:TEMPORARY\s+)?(?:PARTITIONS|STREAM\s+LOAD|TABLES|DATABASES)\b)
        )
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForbiddenSqlPattern();
}
