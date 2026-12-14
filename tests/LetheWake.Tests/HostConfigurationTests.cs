using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;
using LetheWake.Host.Web;
using Xunit;

namespace LetheWake.Tests;

public sealed class HostConfigurationTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("lethewake-host-").FullName;
    private readonly CancellationToken _ct = CancellationToken.None;
    private string ConfigPath => Path.Combine(_directory, "config.json");

    private static TableSyncConfig Pipeline(string name) => new()
    {
        Name = name,
        SourceName = "source",
        SourceTable = "source_" + name,
        TargetTable = "target_" + name,
        PrimaryKeys = ["id"],
        UpdateTimeColumn = "updated"
    };

    private LetheWakeConfig Config() => new()
    {
        ProjectName = "demo",
        StateDbPath = Path.Combine(_directory, "state.db"),
        Sources = new() { ["source"] = new SourceConnectionConfig { Kind = SourceKind.MySql } },
        Doris = new DorisSinkConfig { Database = "demo" },
        Tables = [Pipeline("orders")],
        WideTables = [new WideTableConfig { Name = "joined", UpstreamTables = ["orders"], QuerySql = "test" }]
    };

    [Fact]
    public async Task DiskFailure_DoesNotPublishCandidateOrVersion()
    {
        var config = Config();
        Directory.CreateDirectory(ConfigPath);
        var store = new ConfigDocumentStore(config, ConfigPath);
        var previous = store.Snapshot;
        var failure = await Record.ExceptionAsync(() => store.UpsertTableAsync(Pipeline("lines"), null, _ct));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.Same(previous, store.Snapshot);
        Assert.Single(store.Current.Tables);
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task SimultaneousEditors_SerializeAndKeepDiskInSync()
    {
        var store = new ConfigDocumentStore(Config(), ConfigPath);
        var adds = Enumerable.Range(0, 12)
            .Select(i => store.UpsertTableAsync(Pipeline("line" + i), null, _ct));
        await Task.WhenAll(adds);

        var disk = await HostConfiguration.ReadAsync(ConfigPath, _ct);
        Assert.Equal(13, store.Current.Tables.Count);
        Assert.Equal(store.Snapshot.Version, disk.Version);
        Assert.Equal(store.Current.Tables.Select(t => t.Name), disk.Config.Tables.Select(t => t.Name));
        Assert.All(disk.Config.Tables.Skip(1), t => Assert.False(string.IsNullOrWhiteSpace(t.PipelineId)));
    }

    [Fact]
    public async Task CreateRejectsCollisionAndRenamePreservesPipelineIdentity()
    {
        var store = new ConfigDocumentStore(Config(), ConfigPath);
        await Assert.ThrowsAsync<ArgumentException>(() => store.UpsertTableAsync(Pipeline("ORDERS"), null, _ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.UpsertWideTableAsync(
            new WideTableConfig { Name = "JOINED", QuerySql = "replacement" }, null, _ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.UpsertTableAsync(Pipeline("lines"), "removed", _ct));
        Assert.False(File.Exists(ConfigPath));

        var saved = await store.UpsertTableAsync(Pipeline("orders") with { Name = "renamed" }, "orders", _ct);
        Assert.Equal("orders", saved.PipelineId);
        Assert.Equal("renamed", Assert.Single(Assert.Single(store.Current.WideTables).UpstreamTables));
        Assert.Equal("test", store.Current.WideTables[0].QuerySql);
        Assert.Equal(store.Snapshot.Version, (await HostConfiguration.ReadAsync(ConfigPath, _ct)).Version);
    }

    [Fact]
    public async Task StaleWriterDoesNotClobberOtherServiceChanges()
    {
        var initial = Config();
        await File.WriteAllTextAsync(ConfigPath, JsonSerializer.Serialize(initial));
        var first = new ConfigDocumentStore(initial, ConfigPath);
        var second = new ConfigDocumentStore(initial, ConfigPath);
        await first.UpsertTableAsync(Pipeline("lines"), null, _ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.DeleteTableAsync("orders", _ct));
        Assert.Same(initial, second.Current);
        Assert.Equal(first.Snapshot.Version, (await HostConfiguration.ReadAsync(ConfigPath, _ct)).Version);
    }

    [Fact]
    public async Task Reload_ActivatesValidatedSnapshotAndSurvivesErrorsAndRestartOnlyChanges()
    {
        var initial = Config();
        var logger = new RollingFileLogger(new LoggingConfig());
        var daemon = new DaemonConfiguration(new HostConfiguration(initial));
        var web = new ConfigDocumentStore(initial, ConfigPath);
        var progress = new DaemonProgress(daemon.Active);
        await web.UpsertTableAsync(Pipeline("new_table"), null, _ct);
        Assert.Single(daemon.Active.Config.Tables);
        await daemon.ReloadAsync(ConfigPath, logger, _ct);
        var valid = daemon.Active;
        Assert.Equal(web.Snapshot.Version, valid.Version);
        Assert.Equal(2, valid.Config.Tables.Count);

        await File.WriteAllTextAsync(ConfigPath, "{");
        await daemon.ReloadAsync(ConfigPath, logger, _ct);
        Assert.Same(valid, daemon.Active);
        Assert.Equal("configuration_rejected", daemon.ReloadError);

        await File.WriteAllTextAsync(ConfigPath, JsonSerializer.Serialize(initial with
        {
            Tables = [Pipeline("orders"), Pipeline("orders")]
        }));
        await daemon.ReloadAsync(ConfigPath, logger, _ct);
        Assert.Same(valid, daemon.Active);
        Assert.Equal("configuration_rejected", daemon.ReloadError);

        await File.WriteAllTextAsync(ConfigPath, JsonSerializer.Serialize(initial with
        {
            StateDbPath = Path.Combine(_directory, "new.db")
        }));
        await daemon.ReloadAsync(ConfigPath, logger, _ct);
        progress.UpdateConfiguration(daemon);
        var snapshot = progress.Snapshot();
        Assert.Same(valid, daemon.Active);
        Assert.True(snapshot.RestartRequired);
        Assert.Equal(valid.Version, snapshot.ConfigVersion);
        Assert.NotEqual(snapshot.ConfigVersion, snapshot.RequestedConfigVersion);
        Assert.Null(snapshot.ConfigReloadError);

        await File.WriteAllTextAsync(ConfigPath, JsonSerializer.Serialize(initial with { Tables = [] }));
        await daemon.ReloadAsync(ConfigPath, logger, _ct);
        Assert.False(daemon.RestartRequired);
        Assert.Empty(daemon.Active.Config.Tables);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
