using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Core;
using Microsoft.Data.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// W1 fix-02 / 08 independent acceptance support. Every helper here is owned by the 08 package:
/// it does not call the implementer probe/adjudicator helpers and it records only observable
/// engine effects (event order, writes, acknowledgements, refreshes, raw SQLite state).
/// </summary>
internal sealed class W1Fix02QEventLog
{
    private readonly ConcurrentQueue<string> _entries = new();

    public void Add(string entry) => _entries.Enqueue(entry);

    public string[] Snapshot() => _entries.ToArray();

    public int Count(string value) => Snapshot().Count(entry => string.Equals(entry, value, StringComparison.Ordinal));

    public int FirstIndex(string value)
    {
        var entries = Snapshot();
        for (var index = 0; index < entries.Length; index++)
        {
            if (string.Equals(entries[index], value, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    public int LastIndex(string value)
    {
        var entries = Snapshot();
        for (var index = entries.Length - 1; index >= 0; index--)
        {
            if (string.Equals(entries[index], value, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    public int CountPrefix(string prefix) =>
        Snapshot().Count(entry => entry.StartsWith(prefix, StringComparison.Ordinal));
}

internal sealed class W1Fix02QProgress(W1Fix02QEventLog log) : IProgressSink
{
    public void Report(string table, string stage, long rows) => log.Add("progress:" + stage);
}

/// <summary>
/// Recording capability-probe source. It inherits only the baseline synthetic row fixture
/// (<see cref="FakeSourceAdapter"/>) and adds the probe contract, an independent probe counter,
/// split/incremental read counters and optional incremental rows with explicit sequence numbers.
/// </summary>
internal sealed class W1Fix02QSource : FakeSourceAdapter, ISourceCapabilityProbe
{
    private readonly W1Fix02QEventLog _log;

    public W1Fix02QSource(W1Fix02QEventLog log)
    {
        _log = log;
    }

    public SourceCapabilityFacts Facts { get; set; } = SourceCapabilityFacts.Unknown;

    public int ProbeCount { get; private set; }

    public int FullSplitReads { get; private set; }

    public int IncrementalReads { get; private set; }

    public Func<int, Task>? OnProbe { get; init; }

    public long[]? IncrementalSequences { get; init; }

    public async Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        CancellationToken ct)
    {
        ProbeCount++;
        _log.Add("probe");
        if (OnProbe is not null)
        {
            await OnProbe(ProbeCount);
        }

        return Facts;
    }

    public override async IAsyncEnumerable<RowRecord> ReadSplitAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SplitSpec split,
        [EnumeratorCancellation] CancellationToken ct)
    {
        FullSplitReads++;
        _log.Add("read:" + split.SplitId);
        await foreach (var row in base.ReadSplitAsync(connection, table, split, ct).WithCancellation(ct))
        {
            yield return row;
        }
    }

    public override async IAsyncEnumerable<RowRecord> ReadIncrementalAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SyncWatermark? watermark,
        [EnumeratorCancellation] CancellationToken ct)
    {
        IncrementalReads++;
        _log.Add("incremental-read");
        if (IncrementalSequences is { Length: > 0 } sequences)
        {
            await Task.Yield();
            var at = new DateTimeOffset(2026, 12, 10, 12, 5, 0, TimeSpan.Zero);
            foreach (var sequence in sequences)
            {
                yield return new RowRecord([2L, 25m, at.Date, at.DateTime], RowOperation.Upsert, at, sequence);
            }

            yield break;
        }

        await foreach (var row in base.ReadIncrementalAsync(connection, table, watermark, ct).WithCancellation(ct))
        {
            yield return row;
        }
    }

    public override Task AcknowledgeWatermarkAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SyncWatermark watermark,
        CancellationToken ct)
    {
        _log.Add("ack");
        return base.AcknowledgeWatermarkAsync(connection, table, watermark, ct);
    }
}

/// <summary>
/// Recording sink. <see cref="OnPut"/> receives the 1-based sink-wide PUT ordinal and runs before
/// the base fake records the load, so a callback can flip the source facts during the first PUT.
/// </summary>
internal sealed class W1Fix02QSink : FakeDorisSink
{
    private readonly W1Fix02QEventLog _log;
    private int _putCalls;

    public W1Fix02QSink(W1Fix02QEventLog log)
    {
        _log = log;
    }

    public Action<int>? OnPut { get; init; }

    public List<TableSyncConfig> SeenTables { get; } = [];

    public override Task<StreamLoadResult> WriteStreamLoadAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        ReadOnlyMemory<byte> payload,
        string label,
        CompressionKind compression,
        string? temporaryPartitionName,
        CancellationToken ct)
    {
        var ordinal = Interlocked.Increment(ref _putCalls);
        lock (SeenTables)
        {
            SeenTables.Add(table);
        }

        _log.Add("put");
        OnPut?.Invoke(ordinal);
        return base.WriteStreamLoadAsync(sink, table, payload, label, compression, temporaryPartitionName, ct);
    }

    public override Task RefreshMaterializedViewsAsync(
        DorisSinkConfig sink,
        IReadOnlyList<string> materializedViews,
        CancellationToken ct)
    {
        _log.Add("refresh");
        return base.RefreshMaterializedViewsAsync(sink, materializedViews, ct);
    }

    public override Task ExecuteWideTableCommandAsync(
        DorisSinkConfig sink,
        WideTableConfig definition,
        CancellationToken ct)
    {
        _log.Add("script");
        return base.ExecuteWideTableCommandAsync(sink, definition, ct);
    }
}

/// <summary>08-owned synthetic capability facts (no reference to the implementer fact helpers).</summary>
internal static class W1Fix02QFacts
{
    private static readonly DateTimeOffset s_observedAt = new(2026, 12, 21, 2, 0, 0, TimeSpan.Zero);

    public static SourceCapabilityFacts KnownSafeStart(long safeStart = 9000, long maxObserved = 9010) => new()
    {
        TimeBoundary = new SourceTimeBoundaryFacts
        {
            DatabaseRole = SourceDatabaseRole.Primary,
            IsReadOnly = false,
            SafeVisibleCommitBoundaryUtc = s_observedAt.AddMinutes(5)
        },
        Mlog = new SourceMlogSequenceFacts
        {
            HasSequenceColumn = true,
            DedicatedMlog = true,
            SafeNonZeroStartSequence = safeStart,
            MaxObservedSequence = maxObserved,
            SourceLogCleanupAllowed = true
        },
        BlockerCode = null
    };

    public static SourceCapabilityFacts MissingSequence() => new()
    {
        TimeBoundary = new SourceTimeBoundaryFacts
        {
            DatabaseRole = SourceDatabaseRole.Primary,
            IsReadOnly = false,
            SafeVisibleCommitBoundaryUtc = s_observedAt.AddMinutes(5)
        },
        Mlog = new SourceMlogSequenceFacts
        {
            HasSequenceColumn = false,
            DedicatedMlog = true,
            MaxObservedSequence = 9010,
            BlockerCode = "mlog_sequence_column_missing"
        }
    };
}

internal static class W1Fix02QConfig
{
    public static LetheWakeConfig Mlog(string db, long? initialSequence = 9000)
    {
        var cfg = CreateConfig(db);
        var table = cfg.Tables.Single() with
        {
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_WORK_ORDER",
            DedicatedOracleMlog = true,
            InitialSequence = initialSequence
        };
        return cfg with { Tables = [table] };
    }
}

internal sealed class W1Fix02QDbSnapshot
{
    public required IReadOnlyDictionary<string, IReadOnlyList<string>> Tables { get; init; }
}

/// <summary>
/// Raw SQLite snapshot over every non-internal table. Each row is the invariant rendering of all
/// columns; rows are ordinal-sorted so only actual content/count changes can make two snapshots
/// differ. Used for the A-group "zero pollution" proof (the failed-run audit is the sole growth).
/// </summary>
internal static class W1Fix02QDb
{
    public static async Task<W1Fix02QDbSnapshot> SnapshotAsync(string database)
    {
        var tables = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        await using var connection = await OpenAsync(database);
        var names = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                names.Add(reader.GetString(0));
            }
        }

        foreach (var name in names)
        {
            var quoted = "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
            var rows = new List<string>();
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT * FROM " + quoted;
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var values = new string[reader.FieldCount];
                    for (var index = 0; index < reader.FieldCount; index++)
                    {
                        values[index] = await reader.IsDBNullAsync(index)
                            ? "<null>"
                            : Format(reader.GetValue(index));
                    }

                    rows.Add(string.Join('\u001f', values));
                }
            }

            rows.Sort(StringComparer.Ordinal);
            tables[name] = rows;
        }

        return new W1Fix02QDbSnapshot { Tables = tables };
    }

    public static async Task<long> CountAsync(string database, string table)
    {
        await using var connection = await OpenAsync(database);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM \"" + table.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        var value = await command.ExecuteScalarAsync();
        return Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Only sync_run_history and its run_extensions row may grow (exactly one failed audit row).
    /// Every other table, including every watermark/evidence/idempotency/pending table, must be
    /// byte-for-byte in the same row state as before the rejected call.
    /// </summary>
    public static void AssertUnchangedExceptFailureAudit(
        W1Fix02QDbSnapshot before,
        W1Fix02QDbSnapshot after,
        int expectedFailures)
    {
        var beforeNames = before.Tables.Keys.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var afterNames = after.Tables.Keys.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        Assert.Equal(beforeNames, afterNames);
        foreach (var name in beforeNames)
        {
            var previous = before.Tables[name];
            var current = after.Tables[name];
            if (name is "sync_run_history" or "run_extensions")
            {
                Assert.Equal(previous.Count + expectedFailures, current.Count);
                continue;
            }

            Assert.True(
                previous.SequenceEqual(current, StringComparer.Ordinal),
                $"table {name} changed: before=[{string.Join(" | ", previous)}] after=[{string.Join(" | ", current)}]");
        }
    }

    public static void AssertNoStatePollution(W1Fix02QDbSnapshot snapshot)
    {
        // These are the watermarks, pipeline versions (active checkpoint), open batches/evidence,
        // idempotency keys, pending operations and verified repairs. None may appear for a call
        // rejected by the frozen-table boundary before any source read.
        foreach (var table in new[]
                 {
                     "sync_watermarks", "pipeline_versions", "transfer_batches", "pending_operations",
                     "batch_evidence", "batch_evidence_streams", "batch_evidence_idempotency",
                     "verified_repairs", "recovery_scan_state"
                 })
        {
            if (snapshot.Tables.TryGetValue(table, out var rows))
            {
                Assert.True(rows.Count == 0, $"{table} must stay empty after a rejected caller table (actual rows={rows.Count})");
            }
        }
    }

    private static async Task<SqliteConnection> OpenAsync(string database)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 60
        }.ToString());
        await connection.OpenAsync();
        return connection;
    }

    private static string Format(object value) => value switch
    {
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty,
        _ => value.ToString() ?? string.Empty
    };
}
