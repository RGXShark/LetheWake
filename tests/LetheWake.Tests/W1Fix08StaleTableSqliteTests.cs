using System.Globalization;
using System.Text;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// 08 independent cross-package counter-proof for W1-01 / P0-2: a same-name stale table passed
/// next to a changed config must be rejected with zero StreamLoad calls and zero pollution of
/// the durable SQLite state (all state tables; only the normal failed-run audit row may change).
/// A restart with an old open Dispatched batch must also block the new mapping.
/// </summary>
public sealed class W1Fix08StaleTableSqliteTests : IDisposable
{
    private const string Digest = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w1fix08-stale-");

    public void Dispose()
    {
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

    private string NewDb() => Path.Combine(_directory.FullName, Guid.NewGuid().ToString("N") + ".db");

    [Fact]
    public async Task W1Fix08_StaleTable_SameNameNewTarget_Rejected_ZeroPuts_AllDurableStateUnchanged()
    {
        var db = NewDb();
        try
        {
            var cfg = CreateConfig(db);
            var old = cfg.Tables.Single();
            var changed = old with { TargetTable = "w1fix08_new_destination" };
            var newCfg = cfg with { Tables = [changed] };
            var store = new SqliteStateStore(db);
            await store.InitializeAsync(default);
            var before = await DumpStateAsync(db);
            var historyBefore = await CountAsync(db, "sync_run_history");
            var sink = new FakeDorisSink();

            var report = await new SyncEngineService([new FakeSourceAdapter()], sink, store)
                .RunTableSyncAsync(newCfg, old, SyncMode.Full, default);

            var after = await DumpStateAsync(db);
            Assert.False(report.Succeeded);
            Assert.Contains("execution_binding_stale_table", report.ErrorMessage ?? string.Empty);
            Assert.Empty(sink.StreamLoads);
            Assert.Equal(before, after);

            // The only new row is the ordinary failed-run audit record; no state changed.
            Assert.Equal(historyBefore + 1, await CountAsync(db, "sync_run_history"));

            var newIdentity = ExecutionSnapshot.Create(newCfg).Bind(0).Identity;
            Assert.Null(await store.GetWatermarkAsync(cfg.ProjectName, old.Name, default));
            Assert.Null(await store.GetCheckpointAsync(newIdentity, default));
            Assert.Empty(await store.GetOpenBatchesAsync(newIdentity, default));
            Assert.Empty(await store.GetPendingAsync(newIdentity, default));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix08_RestartWithOldOpenWork_BlocksNewMapping_RetainsOldBatch()
    {
        var db = NewDb();
        try
        {
            var cfg = CreateConfig(db);
            var old = cfg.Tables.Single();
            var oldIdentity = ExecutionSnapshot.Create(cfg).Bind(0).Identity;
            var seed = new SqliteStateStore(db);
            await seed.InitializeAsync(default);
            await seed.RecordBatchAsync(oldIdentity,
                new TransferBatch("w1fix08_lw_open", "w1fix08-run", SyncMode.Full, "a", 1, Digest, 1, null, null,
                    BatchStage.Dispatched), default);

            // Simulate a process restart: release SQLite pooled handles and reopen the file.
            TestDatabase.Release(db);
            var store = new SqliteStateStore(db);
            var changed = old with { TargetTable = "w1fix08_other_table" };
            var newCfg = cfg with { Tables = [changed] };
            var sink = new FakeDorisSink();

            var report = await new SyncEngineService([new FakeSourceAdapter()], sink, store)
                .RunTableSyncAsync(newCfg, changed, SyncMode.Full, default);

            Assert.False(report.Succeeded);
            Assert.Empty(sink.StreamLoads);
            var open = await store.GetOpenBatchesAsync(oldIdentity, default);
            Assert.Single(open);
            Assert.Equal("w1fix08_lw_open", open[0].Label);
            Assert.Empty(await store.ListByPipelineAsync(oldIdentity.ProjectName, oldIdentity.PipelineId, default));
            var newIdentity = ExecutionSnapshot.Create(newCfg).Bind(0).Identity;
            Assert.Empty(await store.GetOpenBatchesAsync(newIdentity, default));
            Assert.Null(await store.GetCheckpointAsync(newIdentity, default));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    // All durable state tables except the ordinary failed-run audit row (sync_run_history).
    private static async Task<string> DumpStateAsync(string db)
    {
        var sb = new StringBuilder();
        using var connection = new SqliteConnection($"Data Source={db};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        var tables = new List<string>();
        using (var list = connection.CreateCommand())
        {
            list.CommandText =
                "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' " +
                "AND name NOT IN ('sync_run_history','run_extensions','wide_table_run_history','inspection_history') " +
                "ORDER BY name";
            using var reader = await list.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        foreach (var table in tables)
        {
            sb.Append("## ").Append(table).Append('\n');
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT * FROM \"" + table.Replace("\"", "\"\"") + "\"";
            using var reader = await cmd.ExecuteReaderAsync();
            var rows = new List<string>();
            while (await reader.ReadAsync())
            {
                var values = new string[reader.FieldCount];
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    values[i] = reader.IsDBNull(i)
                        ? "<null>"
                        : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? string.Empty;
                }

                rows.Add(string.Join("\u001f", values));
            }

            rows.Sort(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                sb.Append(row).Append('\n');
            }
        }

        return sb.ToString();
    }

    private static async Task<long> CountAsync(string db, string table)
    {
        using var connection = new SqliteConnection($"Data Source={db};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM \"" + table.Replace("\"", "\"\"") + "\"";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}