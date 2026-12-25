using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// W1-FIX-01 / P0-2: an old <see cref="TableSyncConfig"/> object must never overwrite the table that
/// the frozen current configuration selects for the same logical name. The negative case mirrors
/// IndependentW1.RejectStaleTable(true): the config table's target is changed to new_destination
/// while the caller still passes the old table object.
/// </summary>
public sealed class W1Fix01StaleTableReproTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w1fix01-p02-");
    private string Db => Path.Combine(_directory.FullName, "state.db");

    public void Dispose()
    {
        TestDatabase.Release(Db);
        try
        {
            _directory.Delete(true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleTable_DoesNotOverwriteChangedConfigTable(bool changed)
    {
        var config = CreateConfig(Db);
        var old = config.Tables.Single();
        if (changed)
        {
            config.Tables[0] = old with { TargetTable = "new_destination" };
        }

        var store = new SqliteStateStore(Db);
        var sink = new FakeDorisSink();
        SyncRunReport? report = null;
        InvalidOperationException? rejected = null;
        try
        {
            report = await new SyncEngineService([new FakeSourceAdapter()], sink, store)
                .RunTableSyncAsync(config, old, SyncMode.Full, default);
        }
        catch (InvalidOperationException ex)
        {
            rejected = ex;
        }

        if (!changed)
        {
            Assert.Null(rejected);
            Assert.NotNull(report);
            Assert.True(report.Succeeded, report.ErrorMessage);
            return;
        }

        // Either the binding exception surfaces directly (preferred engine wiring) or the engine
        // converts it to a failed report. In both cases: zero writes and a machine-readable reason.
        Assert.True(rejected is not null || report is { Succeeded: false },
            $"stale table accepted: PUT={sink.StreamLoads.Count} success={report?.Succeeded} error={report?.ErrorMessage}");
        Assert.Empty(sink.StreamLoads);
        if (rejected is not null)
        {
            Assert.StartsWith("execution_binding_stale_table", rejected.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("execution_binding_stale_table", report!.ErrorMessage, StringComparison.Ordinal);
        }
    }
}