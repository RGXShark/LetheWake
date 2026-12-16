using System.Data.Common;
using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using LetheWake.Core.Security;
using Xunit;

namespace LetheWake.Tests;

[CollectionDefinition("Isolated credential home", DisableParallelization = true)]
public sealed class CredentialHomeCollection;

[Collection("Isolated credential home")]
public sealed class LocalCredentialTests : IDisposable
{
    private const string Home = "LETHEWAKE_CREDENTIAL_HOME";
    private readonly string? _before = Environment.GetEnvironmentVariable(Home);
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("lw-credentials-");

    public LocalCredentialTests() => Environment.SetEnvironmentVariable(Home, _temp.FullName);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Home, _before);
        _temp.Delete(true);
    }

    [Theory]
    [InlineData(SourceKind.Oracle)]
    [InlineData(SourceKind.MySql)]
    public async Task RotationPreservesPhysicalIdentityButMovingSourceDoesNot(SourceKind kind)
    {
        var cfg = SyncEngineServiceTests.CreateConfig(Path.Combine(_temp.FullName, "state.db"));
        var table = cfg.Tables.Single();
        var path = Path.Combine(_temp.FullName, "project.json");
        string Save(string host, string password)
        {
            var builder = new DbConnectionStringBuilder { ["Server"] = host, ["Database"] = "db",
                ["User Id"] = "reader", ["Password"] = password };
            var reference = LocalCredentialStore.Save(kind.ToString(), builder.ConnectionString);
            cfg.Sources[table.SourceName] = new SourceConnectionConfig { Kind = kind, ConnectionStringEnv = reference };
            File.WriteAllText(path, ConfigDocument.Serialize(cfg));
            return reference;
        }
        var first = Save("one.example.com", "test;one");
        var initial = await HostConfiguration.ReadAsync(path, default);
        var active = new DaemonConfiguration(initial);
        var expected = TablePlan.Create(initial.Config, table).Identity;
        var second = Save("one.example.com", "test;two");
        Assert.NotEqual(first, second);
        var logger = new RollingFileLogger(new LoggingConfig { LogDirectory = _temp.FullName }, "credential-test");
        await active.ReloadAsync(path, logger, default);
        Assert.Equal(second, active.Active.Config.Sources[table.SourceName].ConnectionStringEnv);
        Assert.Equal(expected, TablePlan.Create(active.Active.Config, table).Identity);
        Assert.Contains("test;two", CredentialResolver.ResolveConnectionString(active.Active.Config.Sources[table.SourceName]));
        Assert.Contains("test;one", CredentialResolver.ResolveConnectionString(initial.Config.Sources[table.SourceName]));
        Assert.DoesNotContain("test;", File.ReadAllText(path));
        foreach (var file in _temp.GetFiles("*.log"))
            Assert.DoesNotContain("test;", File.ReadAllText(file.FullName));
        Save("two.example.com", "test;two");
        Assert.NotEqual(expected.MappingHash, TablePlan.Create(cfg, table).MappingHash);
        Assert.Null(LocalCredentialStore.Read(second, "different-provider"));
    }

    [Fact]
    public void ProjectAndConnectionScopesCannotBeSwappedOrCollectedWhileActive()
    {
        var owner = LocalCredentialStore.Owner("p", "source", "orders");
        var file = Path.Combine(_temp.FullName, "user.key");
        File.WriteAllBytes(file, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var previous = Environment.GetEnvironmentVariable("LETHEWAKE_KEY_FILE");
        Environment.SetEnvironmentVariable("LETHEWAKE_KEY_FILE", file);
        try
        {
            var id = LocalCredentialStore.Save("MySql", "synthetic", owner);
            var purpose = LocalCredentialStore.Purpose(id, "MySql", owner);
            Assert.Equal("synthetic", LocalCredentialStore.Read(id, purpose));
            Assert.Null(LocalCredentialStore.Read(id, LocalCredentialStore.Purpose(id, "MySql",
                LocalCredentialStore.Owner("p", "source", "other"))));
            Assert.Null(LocalCredentialStore.Read(id, LocalCredentialStore.Purpose(id, "MySql",
                LocalCredentialStore.Owner("other", "source", "orders"))));
            LocalCredentialStore.Retire(id, owner);
            Assert.Equal(0, LocalCredentialStore.Collect([owner], []));
            var marker = Assert.Single(_temp.GetFiles("*.retired", SearchOption.AllDirectories));
            marker.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-31);
            Assert.Equal(0, LocalCredentialStore.Collect([owner], [id]));
            Assert.Equal(0, LocalCredentialStore.Collect(["other"], []));
            Assert.Equal(1, LocalCredentialStore.Collect([owner], []));
            Assert.Null(LocalCredentialStore.Read(id, purpose));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LETHEWAKE_KEY_FILE", previous);
        }
    }

    [Fact]
    public void DorisPasswordIsBoundToItsDestinationAndMissingRecordsFailClosed()
    {
        var d = new DorisSinkConfig { Database = "test_ods", QueryHost = "localhost", Username = "test_writer" };
        var id = LocalCredentialStore.Save(LocalCredentialStore.Scope(d), "sample_only");
        var local = d with { PasswordEnv = id, Password = "must-not-fall-back" };
        Assert.Equal("sample_only", CredentialResolver.ResolveDorisCredentials(local).Password);
        Assert.Throws<InvalidOperationException>(() => CredentialResolver.ResolveDorisCredentials(local with { Database = "other" }));
        Assert.Throws<InvalidOperationException>(() => CredentialResolver.ResolveDorisCredentials(local with { FeHttpEndpoints = "http://other:8030" }));
        LocalCredentialStore.Discard(id);
        Assert.Throws<InvalidOperationException>(() => CredentialResolver.ResolveDorisCredentials(local));
    }
}
