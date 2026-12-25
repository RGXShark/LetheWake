using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Core.Translation;
using LetheWake.Sources.Oracle;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// W1 fix-03 / 08 independent blind acceptance support. All values come from the 08-private
/// frozen design in evidence/08/blind-inputs.private.md. This file deliberately does NOT call any
/// implementer-authored test helper; only the prior 08 event/sink/snapshot helpers and the real
/// production SyncEngineService / OracleSourceCapabilityProbe / SqliteStateStore are used.
/// </summary>
internal sealed record W1Fix03QStream(
    string Key,
    string DirPrefix,
    string ProjectName,
    string SourceName,
    string SourceSchema,
    string SourceTable,
    string TableName,
    string TargetTable,
    string MlogTable,
    string DorisDatabase,
    string MvName,
    long Anchor);

internal static class W1Fix03QStreams
{
    public const string Alpha = "alpha";
    public const string Beta = "beta";
    public const string Gamma = "gamma";

    public static W1Fix03QStream Get(string key) => key switch
    {
        Alpha => new W1Fix03QStream(Alpha, "lw-w1f03-08-alpha-", "w1fix03-private-08-alpha", "oracle_private_alpha",
            "APP08_ALPHA", "PRIVATE_SHIP_08", "private_ship_08", "ods_private_08_ship", "MLOG$_PRIVATE_SHIP_08",
            "dws_private_08_alpha", "dws_private_08_ship_wide", 7421L),
        Beta => new W1Fix03QStream(Beta, "lw-w1f03-08-beta-", "w1fix03-private-08-beta", "oracle_private_beta",
            "APP08_BETA", "TRANSFER_LEDGER_08", "private_ledger_08", "ods_private_08_ledger", "MLOG$_PRIVATE_LEDGER_08",
            "dws_private_08_beta", "dws_private_08_ledger_wide", 17309L),
        Gamma => new W1Fix03QStream(Gamma, "lw-w1f03-08-gamma-", "w1fix03-private-08-gamma", "oracle_private_gamma",
            "APP08_GAMMA", "AUDIT_TRAIL_PRIVATE_08", "private_audit_trail_08", "ods_private_08_audit_trail", "MLOG$_PRIVATE_AUDIT_08",
            "dws_private_08_gamma", "dws_private_08_audit_wide", 50867L),
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, "unknown W1Fix03Q private stream")
    };
}

internal sealed record W1Fix03QObservation(
    long? MinSequence,
    long? MaxSequence,
    long? RowCount,
    bool WithSequenceColumn = true,
    int? BoundsError = null,
    string? BoundsErrorMessage = null)
{
    public static W1Fix03QObservation Range(long minimum, long maximum) =>
        new(minimum, maximum, checked(maximum - minimum + 1));

    public static W1Fix03QObservation Empty => new(null, null, 0);

    public static W1Fix03QObservation Unavailable(int error, string message) =>
        new(null, null, null, true, error, message);

    public W1Fix03QObservation WithBoundsError(int error, string message) =>
        this with { BoundsError = error, BoundsErrorMessage = message };

    public W1Fix03QObservation WithoutSequenceColumn() =>
        this with { WithSequenceColumn = false };
}

/// <summary>Private synthetic Oracle capability query (fresh instance per observation).</summary>
internal sealed class W1Fix03QOracleQuery : IOracleCapabilityQuery
{
    private static readonly string[] s_sourceColumns =
        ["UNIT_RRN", "SNAPTIME$$", "DMLTYPE$$", "OLD_NEW$$", "CHANGE_VECTOR$$", "XID$$"];

    private static readonly string[] s_mlogColumnsWithoutSequence =
        ["UNIT_RRN", "SNAPTIME$$", "DMLTYPE$$", "OLD_NEW$$", "CHANGE_VECTOR$$", "XID$$"];

    private static readonly string[] s_mlogColumnsWithSequence =
        ["UNIT_RRN", "SNAPTIME$$", "DMLTYPE$$", "OLD_NEW$$", "CHANGE_VECTOR$$", "XID$$", "SEQUENCE$$"];

    private readonly W1Fix03QStream _stream;
    private readonly W1Fix03QObservation _observation;

    public W1Fix03QOracleQuery(W1Fix03QStream stream, W1Fix03QObservation observation)
    {
        _stream = stream;
        _observation = observation;
    }

    public List<SqlStatement> Statements { get; } = [];

    public Task<OracleCapabilityQueryResult> QueryAsync(SqlStatement statement, CancellationToken ct)
    {
        Statements.Add(statement);
        return Task.FromResult(Handle(statement));
    }

    private OracleCapabilityQueryResult Handle(SqlStatement statement)
    {
        if (Contains(statement, "_tab_columns"))
        {
            var table = Parameter(statement, "table_name");
            if (string.Equals(table, _stream.MlogTable, StringComparison.OrdinalIgnoreCase))
            {
                return OracleCapabilityQueryResult.FromRows(Rows(_observation.WithSequenceColumn
                    ? s_mlogColumnsWithSequence
                    : s_mlogColumnsWithoutSequence));
            }

            return OracleCapabilityQueryResult.FromRows(Rows(s_sourceColumns));
        }

        if (Contains(statement, "constraints"))
        {
            return OracleCapabilityQueryResult.FromRows(Rows(["UNIT_RRN"]));
        }

        if (Contains(statement, "mview_logs"))
        {
            return OracleCapabilityQueryResult.FromRows(new object?[][]
            {
                new object?[] { "YES", "YES", "NO" }
            });
        }

        if (Contains(statement, "MIN(SEQUENCE$$)"))
        {
            if (_observation.BoundsError is { } error)
            {
                return OracleCapabilityQueryResult.Error(error,
                    _observation.BoundsErrorMessage ?? DefaultErrorMessage(error));
            }

            if (!_observation.WithSequenceColumn)
            {
                return OracleCapabilityQueryResult.Error(904, "ORA-00904: \"SEQUENCE$$\": invalid identifier");
            }

            return OracleCapabilityQueryResult.FromRows(new object?[][]
            {
                new object?[] { _observation.MinSequence, _observation.MaxSequence, _observation.RowCount }
            });
        }

        if (Contains(statement, "v$database"))
        {
            return OracleCapabilityQueryResult.FromRows(new object?[][]
            {
                new object?[] { "PRIMARY", "READ WRITE" }
            });
        }

        if (Contains(statement, "v$dataguard_stats"))
        {
            return OracleCapabilityQueryResult.FromRows(new object?[][]
            {
                new object?[] { "apply lag", "+00 00:05:00" }
            });
        }

        if (Contains(statement, "SYSDATE"))
        {
            return OracleCapabilityQueryResult.FromRows(new object?[][]
            {
                new object?[] { new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Unspecified) }
            });
        }

        return OracleCapabilityQueryResult.FromRows();
    }

    private static object?[][] Rows(IEnumerable<string> names) =>
        names.Select(name => new object?[] { name }).ToArray();

    private static bool Contains(SqlStatement statement, string fragment) =>
        statement.Sql.Contains(fragment, StringComparison.OrdinalIgnoreCase);

    private static string? Parameter(SqlStatement statement, string name) =>
        statement.Parameters.FirstOrDefault(parameter =>
            string.Equals(parameter.Name.TrimStart(':', '@'), name, StringComparison.OrdinalIgnoreCase))?.Value?.ToString();

    private static string DefaultErrorMessage(int number) => number switch
    {
        904 => "ORA-00904: \"SEQUENCE$$\": invalid identifier",
        1031 => "ORA-01031: insufficient privileges",
        _ => "ORA-" + number.ToString("D5", CultureInfo.InvariantCulture)
    };
}

internal static class W1Fix03QOracleProbe
{
    public static Task<SourceCapabilityFacts> ObserveAsync(
        W1Fix03QStream stream,
        W1Fix03QObservation observation,
        CancellationToken ct = default)
    {
        var probeTable = W1EFixtures.OracleMlogTable() with
        {
            Name = stream.TableName,
            SourceSchema = stream.SourceSchema,
            SourceTable = stream.SourceTable,
            TargetTable = stream.TargetTable,
            OracleMlogTable = stream.MlogTable,
            DownstreamMaterializedViews = [stream.MvName]
        };
        return OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
            new W1Fix03QOracleQuery(stream, observation), probeTable, ct);
    }
}

/// <summary>08-owned recording capability source; each probe calls the real Oracle probe and mapping.</summary>
internal sealed class W1Fix03QProbeSource : FakeSourceAdapter, ISourceCapabilityProbe
{
    private readonly W1Fix03QStream _stream;

    private readonly W1Fix02QEventLog _log;
    private W1Fix03QObservation _observation;

    public W1Fix03QProbeSource(W1Fix03QStream stream, W1Fix02QEventLog log, W1Fix03QObservation observation)
    {
        _stream = stream;
        _log = log;
        _observation = observation;
    }

    public W1Fix03QObservation Observation
    {
        get => _observation;
        set => _observation = value;
    }

    public Func<int, Task>? OnProbe { get; set; }

    private int _probeCount;
    private int _fullSplitReads;
    private int _incrementalReads;

    public int ProbeCount => Volatile.Read(ref _probeCount);

    public int FullSplitReads => Volatile.Read(ref _fullSplitReads);

    public int IncrementalReads => Volatile.Read(ref _incrementalReads);

    public async Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        CancellationToken ct)
    {
        var probe = Interlocked.Increment(ref _probeCount);
        _log.Add("probe");
        if (OnProbe is not null)
        {
            await OnProbe(probe);
        }

        return await W1Fix03QOracleProbe.ObserveAsync(_stream, _observation, ct);
    }

    public override async IAsyncEnumerable<RowRecord> ReadSplitAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SplitSpec split,
        [EnumeratorCancellation] CancellationToken ct)
    {
        Interlocked.Increment(ref _fullSplitReads);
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
        Interlocked.Increment(ref _incrementalReads);
        _log.Add("incremental-read");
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
/// 08-owned recording Doris sink for the private streams. Extends only the baseline fake sink and
/// reports the private MV name as an existing healthy materialized view (so success paths are not
/// polluted by a fake-sink catalog that only knows the public MV name).
/// </summary>
internal sealed class W1Fix03QSink : FakeDorisSink
{
    private readonly W1Fix02QEventLog _log;
    private readonly string _mvName;
    private int _putCalls;

    public W1Fix03QSink(W1Fix02QEventLog log, string mvName)
    {
        _log = log;
        _mvName = mvName;
    }

    public Action<int>? OnPut { get; init; }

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

    public override Task<IReadOnlyList<DorisMaterializedViewStatus>> ListMaterializedViewsAsync(
        DorisSinkConfig sink,
        CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DorisMaterializedViewStatus>>(
        [
            new(_mvName, sink.Database, "NORMAL", true, "AUTO", "SUCCESS", DateTimeOffset.UtcNow.ToString("O"), null, null)
        ]);
}

internal static class W1Fix03QConfig
{
    public static LetheWakeConfig Create(W1Fix03QStream stream, string db, long? initialSequence)
    {
        var baseConfig = CreateConfig(db);
        var oldTable = baseConfig.Tables.Single();
        var table = oldTable with
        {
            Name = stream.TableName,
            SourceName = stream.SourceName,
            SourceSchema = stream.SourceSchema,
            SourceTable = stream.SourceTable,
            TargetTable = stream.TargetTable,
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = stream.MlogTable,
            DedicatedOracleMlog = true,
            PurgeOracleMlogAfterSync = true,
            InitialSequence = initialSequence,
            DownstreamMaterializedViews = [stream.MvName]
        };
        return baseConfig with
        {
            ProjectName = stream.ProjectName,
            Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
            {
                [stream.SourceName] = new SourceConnectionConfig { Kind = SourceKind.Oracle }
            },
            Doris = baseConfig.Doris with { Database = stream.DorisDatabase },
            Tables = [table]
        };
    }
}

internal sealed record W1Fix03QScenarioSpec(
    string Id,
    string StreamKey,
    bool Prior,
    W1Fix03QObservation Before,
    W1Fix03QObservation After,
    bool ExpectSuccess,
    string? ExpectedBlocker,
    bool ThrowOnSecondProbe = false);

internal sealed class W1Fix03QRunResult
{
    public W1Fix03QScenarioSpec Spec { get; init; } = null!;
    public W1Fix03QStream Stream { get; init; } = null!;
    public LetheWakeConfig Config { get; init; } = null!;
    public TableSyncConfig Table { get; init; } = null!;
    public PipelineIdentity Identity { get; init; } = null!;
    public W1Fix02QEventLog Log { get; init; } = null!;
    public W1Fix03QProbeSource Source { get; init; } = null!;
    public W1Fix03QSink Sink { get; init; } = null!;
    public SqliteStateStore Store { get; init; } = null!;
    public SyncRunReport Report { get; init; } = null!;
    public SyncWatermark? Watermark { get; init; }
    public IReadOnlyList<TransferBatch> OpenBatches { get; init; } = [];
    public IReadOnlyList<PendingOperation> Pending { get; init; } = [];
    public W1Fix02QDbSnapshot Snapshot { get; init; } = null!;
    public string DbPath { get; init; } = string.Empty;
    public string? RawCheckpointJson { get; init; }

    public string ScenarioId => Spec.Id;
}

internal static class W1Fix03QRaw
{
    public static async Task<string?> CheckpointJsonAsync(string database)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 60
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT checkpoint FROM pipeline_versions WHERE active = 1 AND checkpoint IS NOT NULL LIMIT 1";
        return await command.ExecuteScalarAsync() as string;
    }
}

internal static class W1Fix03QRunner
{
    public static SyncWatermark Checkpoint(long anchor) =>
        new(null, anchor, new DateTimeOffset(2026, 12, 20, 11, 0, 0, TimeSpan.Zero));

    public static Task<W1Fix03QRunResult> RunAsync(W1Fix03QScenarioSpec spec, string db)
    {
        var stream = W1Fix03QStreams.Get(spec.StreamKey);
        var config = W1Fix03QConfig.Create(stream, db, spec.Prior ? null : stream.Anchor);
        return RunWithConfigAsync(spec, config, db, seedCheckpoint: spec.Prior);
    }

    public static async Task<W1Fix03QRunResult> RunWithConfigAsync(
        W1Fix03QScenarioSpec spec,
        LetheWakeConfig config,
        string db,
        bool seedCheckpoint)
    {
        var stream = W1Fix03QStreams.Get(spec.StreamKey);
        var table = config.Tables.Single();
        var identity = TablePlan.Create(config, table).Identity;
        var log = new W1Fix02QEventLog();
        var source = new W1Fix03QProbeSource(stream, log, spec.Before);
        if (spec.ThrowOnSecondProbe)
        {
            source.OnProbe = count => count == 2
                ? Task.FromException(new InvalidOperationException("w1f03-q-probe-failure"))
                : Task.CompletedTask;
        }
        var sink = new W1Fix03QSink(log, stream.MvName) { OnPut = _ => source.Observation = spec.After };
        var store = new SqliteStateStore(db);
        if (seedCheckpoint)
        {
            await store.InitializeAsync(default);
            await store.InitializeCheckpointAsync(identity, Checkpoint(stream.Anchor), false, default);
        }

        var report = await new SyncEngineService([source], sink, store, progress: new W1Fix02QProgress(log))
            .RunTableSyncAsync(config, table, SyncMode.Full, default);
        var watermark = await store.GetWatermarkAsync(config.ProjectName, table.Name, default);
        var open = await store.GetOpenBatchesAsync(identity, default);
        var pending = await store.GetPendingAsync(identity, default);
        var snapshot = await W1Fix02QDb.SnapshotAsync(db);
        var rawCheckpoint = await W1Fix03QRaw.CheckpointJsonAsync(db);

        return new W1Fix03QRunResult
        {
            Spec = spec,
            Stream = stream,
            Config = config,
            Table = table,
            Identity = identity,
            Log = log,
            Source = source,
            Sink = sink,
            Store = store,
            Report = report,
            Watermark = watermark,
            OpenBatches = open,
            Pending = pending,
            Snapshot = snapshot,
            DbPath = db,
            RawCheckpointJson = rawCheckpoint
        };
    }
}

internal sealed class W1Fix03QWorkspace : IDisposable
{
    private readonly DirectoryInfo _root;

    public W1Fix03QWorkspace(string prefix = "lw-w1f03q-workspace-")
    {
        _root = System.IO.Directory.CreateTempSubdirectory(prefix);
    }

    public DirectoryInfo Root => _root;

    public string NewDb(string label = "state") =>
        Path.Combine(_root.FullName, label + "-" + Guid.NewGuid().ToString("N") + ".db");

    public void Dispose()
    {
        try
        {
            foreach (var file in _root.GetFiles("*.db"))
            {
                try
                {
                    TestDatabase.Release(file.FullName);
                }
                catch (SqliteException)
                {
                }
            }

            _root.Delete(true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal static class W1Fix03QEvidence
{
    public const string DirectoryVariable = "LW_W1F03_08_E2E_DIR";

    public static string? TargetDirectory => Environment.GetEnvironmentVariable(DirectoryVariable);

    public static void Emit(string scenarioId, object payload)
    {
        var dir = TargetDirectory;
        if (string.IsNullOrWhiteSpace(dir))
        {
            return;
        }

        System.IO.Directory.CreateDirectory(dir);
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var path = Path.Combine(dir, scenarioId + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(payload, options), new System.Text.UTF8Encoding(false));
    }

    public static object Observation(W1Fix03QObservation observation) => new
    {
        minSequence = observation.MinSequence,
        maxSequence = observation.MaxSequence,
        rowCount = observation.RowCount,
        withSequenceColumn = observation.WithSequenceColumn,
        boundsError = observation.BoundsError,
        boundsErrorMessage = observation.BoundsErrorMessage
    };

    public static object Batch(TransferBatch batch) => new
    {
        label = batch.Label,
        stage = batch.Stage.ToString(),
        hasReceipt = batch.Receipt is not null,
        receiptLabel = batch.Receipt?.Label,
        receiptStatus = batch.Receipt?.Status,
        boundaryLastSequence = batch.Boundary?.LastSequence,
        boundaryMin = batch.Boundary?.ObservedMinSequence,
        boundaryMax = batch.Boundary?.ObservedMaxSequence,
        boundaryRows = batch.Boundary?.ObservedRowCount
    };

    public static object RowCounts(W1Fix02QDbSnapshot snapshot) => snapshot.Tables
        .OrderBy(pair => pair.Key, StringComparer.Ordinal)
        .ToDictionary(pair => pair.Key, pair => pair.Value.Count, StringComparer.Ordinal);

    public static object Watermark(SyncWatermark? watermark)
    {
        if (watermark is null)
        {
            return new { present = false };
        }

        return new
        {
            present = true,
            lastSequence = watermark.LastSequence,
            lastUpdateTime = watermark.LastUpdateTime,
            updatedAtUtc = watermark.UpdatedAtUtc,
            schemaFingerprint = watermark.SchemaFingerprint,
            initialFloor = watermark.InitialFloor,
            observedMinSequence = watermark.ObservedMinSequence,
            observedMaxSequence = watermark.ObservedMaxSequence,
            observedRowCount = watermark.ObservedRowCount,
            position = watermark.Position,
            previousPosition = watermark.PreviousPosition
        };
    }

    public static object Describe(W1Fix03QRunResult run) => new
    {
        schema = "lethewake.w1-fix03.08.blind-scenario.v1",
        generatedAtUtc = DateTime.UtcNow.ToString("o"),
        scenarioId = run.ScenarioId,
        group = run.Spec.ExpectSuccess ? "positive-control" : "blocked-required",
        stream = run.Stream.Key,
        streamConfig = new
        {
            dirPrefix = run.Stream.DirPrefix,
            projectName = run.Stream.ProjectName,
            sourceName = run.Stream.SourceName,
            sourceSchema = run.Stream.SourceSchema,
            sourceTable = run.Stream.SourceTable,
            tableName = run.Stream.TableName,
            targetTable = run.Stream.TargetTable,
            mlogTable = run.Stream.MlogTable,
            dorisDatabase = run.Stream.DorisDatabase,
            mvName = run.Stream.MvName,
            anchor = run.Stream.Anchor
        },
        origin = run.Spec.Prior ? "existing-checkpoint" : "explicit-InitialSequence",
        before = Observation(run.Spec.Before),
        after = Observation(run.Spec.After),
        expected = new { succeeded = run.Spec.ExpectSuccess, blocker = run.Spec.ExpectedBlocker },
        observed = new
        {
            report = new
            {
                succeeded = run.Report.Succeeded,
                errorMessage = run.Report.ErrorMessage,
                rowsRead = run.Report.RowsRead,
                rowsLoaded = run.Report.RowsLoaded,
                batchesSent = run.Report.BatchesSent,
                bytesSent = run.Report.BytesSent
            },
            probeCount = run.Source.ProbeCount,
            fullSplitReads = run.Source.FullSplitReads,
            incrementalReads = run.Source.IncrementalReads,
            ackCount = run.Source.AckCount,
            putCount = run.Sink.StreamLoads.Count,
            putLabels = run.Sink.StreamLoads.Select(load => load.Label).ToArray(),
            refreshCount = run.Sink.RefreshedMvs.Count,
            refreshedMvs = run.Sink.RefreshedMvs.ToArray(),
            replaceCount = run.Sink.ReplacedPartitions.Count,
            replacedPartitions = run.Sink.ReplacedPartitions
                .Select(item => new { day = item.Day.ToString("yyyy-MM-dd"), tempPartition = item.TempPartition })
                .ToArray(),
            watermark = Watermark(run.Watermark),
            openCount = run.OpenBatches.Count,
            openBatches = run.OpenBatches.Select(batch => Batch(batch)).ToArray(),
            pendingCount = run.Pending.Count,
            pending = run.Pending.Select(operation => new
            {
                kind = operation.Kind.ToString(),
                name = operation.Name,
                state = operation.State.ToString(),
                needsRefresh = operation.NeedsRefresh
            }).ToArray(),
            eventCounts = new
            {
                probe = run.Log.Count("probe"),
                put = run.Log.Count("put"),
                refresh = run.Log.Count("refresh"),
                ack = run.Log.Count("ack"),
                committed = run.Log.Count("progress:committed")
            },
            events = run.Log.Snapshot(),
            rawCheckpointJson = run.RawCheckpointJson,
            sqliteTableRowCounts = RowCounts(run.Snapshot)
        }
    };

    public static string Note(W1Fix03QRunResult run)
    {
        var open = run.OpenBatches;
        return $"id={run.ScenarioId}; stream={run.Stream.Key}; anchor={run.Stream.Anchor}; prior={run.Spec.Prior}; " +
               $"before={run.Spec.Before.MinSequence}..{run.Spec.Before.MaxSequence}/{run.Spec.Before.RowCount}; " +
               $"after={run.Spec.After.MinSequence}..{run.Spec.After.MaxSequence}/{run.Spec.After.RowCount}; " +
               $"probes={run.Source.ProbeCount}; puts={run.Sink.StreamLoads.Count}; success={run.Report.Succeeded}; " +
               $"saved={run.Watermark?.LastSequence}; open={open.Count}; refresh={run.Sink.RefreshedMvs.Count}; " +
               $"ack={run.Source.AckCount}; pending={run.Pending.Count}; err={run.Report.ErrorMessage}";
    }
}
