using System.Runtime.CompilerServices;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Recovery;

namespace LetheWake.Tests;

/// <summary>
/// 06 / P0-4: reusable capability-probe source double for 05/08 engine-level MLOG boundary tests.
/// It is the ordinary <see cref="SyncEngineServiceTests.FakeSourceAdapter"/> (two full splits with
/// three/four rows, update-time incremental rows) and additionally implements
/// <see cref="ISourceCapabilityProbe"/>. Set <see cref="Facts"/> to the desired capability facts,
/// set <see cref="ProbeFailure"/> to throw from the probe, and read <see cref="ProbeCount"/> /
/// <see cref="FullSplitReads"/> / <see cref="IncrementalReads"/> to prove that a blocked boundary
/// was decided before any source read ("先检测后扫描").
/// </summary>
internal sealed class W1Fix06ProbeSource : SyncEngineServiceTests.FakeSourceAdapter, ISourceCapabilityProbe
{
    public SourceCapabilityFacts Facts { get; set; } = SourceCapabilityFacts.Unknown;
    public int ProbeCount { get; private set; }
    public int FullSplitReads { get; private set; }
    public int IncrementalReads { get; private set; }
    public Exception? ProbeFailure { get; set; }

    public Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        CancellationToken ct)
    {
        ProbeCount++;
        if (ProbeFailure is not null)
        {
            throw ProbeFailure;
        }

        return Task.FromResult(Facts);
    }

    public override async IAsyncEnumerable<RowRecord> ReadSplitAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SplitSpec split,
        [EnumeratorCancellation] CancellationToken ct)
    {
        FullSplitReads++;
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
        await foreach (var row in base.ReadIncrementalAsync(connection, table, watermark, ct).WithCancellation(ct))
        {
            yield return row;
        }
    }
}

/// <summary>
/// 06 / P0-4: synthetic capability facts and OracleMlog tables for the boundary adjudicator tests.
/// Every value is synthetic; nothing here contacts a source database.
/// </summary>
internal static class W1Fix06Facts
{
    public static readonly DateTimeOffset ObservedAt = new(2026, 12, 21, 2, 0, 0, TimeSpan.Zero);

    public static SourceCapabilityFacts KnownSafeStart(long safeStart = 9000, long maxObserved = 9010) => new()
    {
        TimeBoundary = new SourceTimeBoundaryFacts
        {
            DatabaseRole = SourceDatabaseRole.Primary,
            SafeVisibleCommitBoundaryUtc = ObservedAt.AddMinutes(5)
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
            SafeVisibleCommitBoundaryUtc = ObservedAt.AddMinutes(5)
        },
        Mlog = new SourceMlogSequenceFacts
        {
            HasSequenceColumn = false,
            DedicatedMlog = true,
            MaxObservedSequence = 9010,
            BlockerCode = "mlog_sequence_column_missing"
        }
    };

    public static SourceCapabilityFacts PermissionDenied()
    {
        var facts = KnownSafeStart();
        return facts with
        {
            TimeBoundary = facts.TimeBoundary with { PermissionDenied = true },
            BlockerCode = "permission_denied"
        };
    }

    public static SourceCapabilityFacts SharedMlog()
    {
        var facts = KnownSafeStart();
        return facts with
        {
            Mlog = facts.Mlog with
            {
                DedicatedMlog = false,
                SourceLogCleanupAllowed = false,
                BlockerCode = "mlog_shared_log"
            }
        };
    }

    public static SourceCapabilityFacts WithGaps(params SourceSequenceGap[] gaps)
    {
        var facts = KnownSafeStart();
        return facts with
        {
            Mlog = facts.Mlog with { UnclosedSequenceGaps = gaps, SourceLogCleanupAllowed = false }
        };
    }

    public static SourceCapabilityFacts EmptyLog() => new()
    {
        TimeBoundary = new SourceTimeBoundaryFacts
        {
            DatabaseRole = SourceDatabaseRole.Primary,
            SafeVisibleCommitBoundaryUtc = ObservedAt.AddMinutes(5)
        },
        Mlog = new SourceMlogSequenceFacts
        {
            HasSequenceColumn = true,
            DedicatedMlog = true,
            SafeNonZeroStartSequence = null,
            MaxObservedSequence = null,
            SourceLogCleanupAllowed = true
        }
    };

    public static SourceCapabilityFacts ReadOnlyStandby()
    {
        var facts = KnownSafeStart();
        return facts with
        {
            TimeBoundary = new SourceTimeBoundaryFacts
            {
                DatabaseRole = SourceDatabaseRole.PhysicalStandby,
                IsReadOnly = true,
                ReplicationLagSeconds = 300,
                VisibilityLagSeconds = 300,
                SafeVisibleCommitBoundaryUtc = ObservedAt.AddMinutes(5).AddSeconds(-300)
            },
            Mlog = facts.Mlog with
            {
                SourceLogCleanupAllowed = false,
                BlockerCode = "source_read_only"
            },
            BlockerCode = "source_read_only"
        };
    }

    /// <summary>OracleMlog table for boundary tests; <paramref name="initialSequence"/> null = uninitialised.</summary>
    public static TableSyncConfig MlogTable(long? initialSequence = null, bool dedicated = true) => new()
    {
        Name = "mes_work_order",
        SourceName = "mes_oracle",
        SourceSchema = "MES",
        SourceTable = "WORK_ORDER",
        TargetTable = "ods_mes_work_order",
        Columns = ["ORDER_ID", "QTY", "CREATE_TIME", "UPDATE_TIME"],
        PrimaryKeys = ["ORDER_ID"],
        UpdateTimeColumn = "UPDATE_TIME",
        IncrementalStrategy = IncrementalStrategy.OracleMlog,
        OracleMlogTable = "MLOG$_WORK_ORDER",
        DedicatedOracleMlog = dedicated,
        InitialSequence = initialSequence,
        Parallelism = 2,
        BatchRowCount = 2,
        DownstreamMaterializedViews = ["dws_mes_order_wide"]
    };

    public static SyncWatermark Checkpoint(long? sequence) =>
        new(null, sequence, ObservedAt.AddMinutes(-1));

    public static SyncWatermark Resume(long? sequence) =>
        new(null, sequence, ObservedAt.AddMinutes(-2));
}