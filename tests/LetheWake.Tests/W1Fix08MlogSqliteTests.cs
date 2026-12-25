using System.Runtime.CompilerServices;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// 08 independent cross-package counter-proof for P0-4 (06 + 05 wiring): a full Oracle MLOG run
/// is adjudicated before the first source read. Missing proof must block before any PUT and must
/// not persist a guessed zero; a proven non-zero start (12345, not the 9000 of the review probe)
/// must be written to the real SQLite watermark. The values below are read back with raw SQLite.
/// </summary>
public sealed class W1Fix08MlogSqliteTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w1fix08-mlog-");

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
    public async Task W1Fix08_MlogFull_MissingSequence_BlockedBeforeFirstRead_NoPut_NoZeroWatermark()
    {
        var db = NewDb();
        try
        {
            var cfg = MlogConfig(db);
            var table = cfg.Tables.Single();
            var source = new ProbeSource
            {
                Facts = new SourceCapabilityFacts
                {
                    Mlog = new SourceMlogSequenceFacts
                    {
                        HasSequenceColumn = false,
                        DedicatedMlog = true,
                        BlockerCode = "mlog_sequence_column_missing"
                    }
                }
            };
            var sink = new FakeDorisSink();
            var store = new SqliteStateStore(db);

            var report = await new SyncEngineService([source], sink, store)
                .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

            Assert.False(report.Succeeded);
            Assert.Contains("mlog_sequence_column_missing", report.ErrorMessage ?? string.Empty);
            Assert.Equal(1, source.Probes);
            Assert.Equal(0, source.FullReads);
            Assert.Empty(sink.StreamLoads);
            Assert.Null(await store.GetWatermarkAsync(cfg.ProjectName, table.Name, default));
            Assert.Null(await ReadLastSequenceAsync(db, cfg.ProjectName, table.Name));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix08_MlogFull_ProbeSafeStart12345_IsPersistedToSqlite_NotZeroOrMax()
    {
        var db = NewDb();
        try
        {
            var cfg = MlogConfig(db);
            var table = cfg.Tables.Single();
            var source = new ProbeSource
            {
                Facts = new SourceCapabilityFacts
                {
                    Mlog = new SourceMlogSequenceFacts
                    {
                        HasSequenceColumn = true,
                        DedicatedMlog = true,
                        SafeNonZeroStartSequence = 12345,
                        MaxObservedSequence = 12400,
                        SourceLogCleanupAllowed = true
                    }
                }
            };
            var sink = new FakeDorisSink();
            var store = new SqliteStateStore(db);

            var report = await new SyncEngineService([source], sink, store)
                .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            Assert.Equal(2, source.Probes);
            Assert.True(source.FullReads > 0);
            Assert.NotEmpty(sink.StreamLoads);
            var saved = await store.GetWatermarkAsync(cfg.ProjectName, table.Name, default);
            Assert.NotNull(saved);
            Assert.Equal(12345L, saved!.LastSequence);
            Assert.NotEqual(0L, saved.LastSequence);
            Assert.NotEqual(12400L, saved.LastSequence);
            Assert.Equal(12345L, await ReadLastSequenceAsync(db, cfg.ProjectName, table.Name));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix08_MlogFull_UnclosedGap_BlockedBeforeRead_NoPut_NoWatermark()
    {
        var db = NewDb();
        try
        {
            var cfg = MlogConfig(db);
            var table = cfg.Tables.Single();
            var source = new ProbeSource
            {
                Facts = new SourceCapabilityFacts
                {
                    Mlog = new SourceMlogSequenceFacts
                    {
                        HasSequenceColumn = true,
                        DedicatedMlog = true,
                        SafeNonZeroStartSequence = 12345,
                        MaxObservedSequence = 12500,
                        UnclosedSequenceGaps = [new SourceSequenceGap(12346, 12360)],
                        SourceLogCleanupAllowed = false
                    }
                }
            };
            var sink = new FakeDorisSink();

            var report = await new SyncEngineService([source], sink, new SqliteStateStore(db))
                .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

            Assert.False(report.Succeeded);
            Assert.Contains("mlog_unclosed_sequence_gaps", report.ErrorMessage ?? string.Empty);
            Assert.Equal(1, source.Probes);
            Assert.Equal(0, source.FullReads);
            Assert.Empty(sink.StreamLoads);
            Assert.Null(await new SqliteStateStore(db).GetWatermarkAsync(cfg.ProjectName, table.Name, default));
            Assert.Null(await ReadLastSequenceAsync(db, cfg.ProjectName, table.Name));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    [Fact]
    public async Task W1Fix08_MlogFull_PermissionDenied_BlockedBeforeRead_NoPut_NoWatermark()
    {
        var db = NewDb();
        try
        {
            var cfg = MlogConfig(db);
            var table = cfg.Tables.Single();
            var source = new ProbeSource
            {
                Facts = new SourceCapabilityFacts
                {
                    TimeBoundary = new SourceTimeBoundaryFacts
                    {
                        PermissionDenied = true,
                        BlockerCode = "permission_denied"
                    },
                    Mlog = new SourceMlogSequenceFacts
                    {
                        HasSequenceColumn = true,
                        DedicatedMlog = true,
                        SafeNonZeroStartSequence = 12345,
                        MaxObservedSequence = 12400
                    }
                }
            };
            var sink = new FakeDorisSink();

            var report = await new SyncEngineService([source], sink, new SqliteStateStore(db))
                .RunTableSyncAsync(cfg, table, SyncMode.Full, default);

            Assert.False(report.Succeeded);
            Assert.Contains("mlog_permission_denied", report.ErrorMessage ?? string.Empty);
            Assert.Equal(1, source.Probes);
            Assert.Equal(0, source.FullReads);
            Assert.Empty(sink.StreamLoads);
            Assert.Null(await ReadLastSequenceAsync(db, cfg.ProjectName, table.Name));
        }
        finally
        {
            TestDatabase.Release(db);
        }
    }

    private static LetheWakeConfig MlogConfig(string db)
    {
        var cfg = CreateConfig(db);
        var table = cfg.Tables.Single() with
        {
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_WORK_ORDER",
            DedicatedOracleMlog = true,
            InitialSequence = null
        };
        return cfg with { Tables = [table] };
    }

    private sealed class ProbeSource : FakeSourceAdapter, ISourceCapabilityProbe
    {
        public SourceCapabilityFacts Facts { get; set; } = SourceCapabilityFacts.Unknown;
        public int Probes;
        public int FullReads;

        public Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(SourceConnectionConfig connection,
            TableSyncConfig table, CancellationToken ct)
        {
            Probes++;
            return Task.FromResult(Facts);
        }

        public override async IAsyncEnumerable<RowRecord> ReadSplitAsync(SourceConnectionConfig connection,
            TableSyncConfig table, SplitSpec split, [EnumeratorCancellation] CancellationToken ct)
        {
            FullReads++;
            await foreach (var row in base.ReadSplitAsync(connection, table, split, ct).WithCancellation(ct))
            {
                yield return row;
            }
        }
    }

    private static async Task<long?> ReadLastSequenceAsync(string db, string project, string table)
    {
        // SqliteStateStore.GetWatermarkAsync reads the active versioned checkpoint JSON from
        // pipeline_versions (not the legacy sync_watermarks table) by default.
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = db,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };
        using var connection = new SqliteConnection(builder.ToString());
        await connection.OpenAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT checkpoint FROM pipeline_versions WHERE project = $p AND name = $n AND active = 1 AND checkpoint IS NOT NULL";
        cmd.Parameters.AddWithValue("$p", project);
        cmd.Parameters.AddWithValue("$n", table);
        var value = await cmd.ExecuteScalarAsync();
        if (value is not string json)
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Name.Equals("LastSequence", StringComparison.OrdinalIgnoreCase))
            {
                return property.Value.ValueKind == JsonValueKind.Null ? null : property.Value.GetInt64();
            }
        }

        return null;
    }
}