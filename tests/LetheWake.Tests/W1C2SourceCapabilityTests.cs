using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Planning;
using LetheWake.Core.Recovery;
using LetheWake.Storage.Sqlite;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// E → C2: <see cref="SourceCapabilityFacts"/> / <see cref="ISourceCapabilityProbe"/> feed the C watermark
/// adjudicator. DG time boundary, lag, future values and ordered MLOG holes never pollute the watermark.
/// </summary>
public sealed class W1C2SourceCapabilityTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TimeBoundary_UnknownRoleMissingBoundaryPermissionOrFutureValue_Stalls()
    {
        var previous = Now.AddHours(-1);

        var unknownRole = SourceCapabilityWatermark.DecideTime(new SourceTimeBoundaryFacts(),
            previous, previous.AddMinutes(1), Now);
        Assert.Equal(SourceWatermarkAction.Stall, unknownRole.Action);
        Assert.Equal("source_role_unknown", unknownRole.ReasonCode);
        Assert.Equal(previous, unknownRole.NextWatermark);

        var missingBoundary = SourceCapabilityWatermark.DecideTime(new SourceTimeBoundaryFacts
        {
            DatabaseRole = SourceDatabaseRole.Primary,
            SafeVisibleCommitBoundaryUtc = null
        }, previous, previous.AddMinutes(1), Now);
        Assert.Equal("source_boundary_unavailable", missingBoundary.ReasonCode);

        var denied = SourceCapabilityWatermark.DecideTime(new SourceTimeBoundaryFacts
        {
            DatabaseRole = SourceDatabaseRole.Primary,
            SafeVisibleCommitBoundaryUtc = Now,
            PermissionDenied = true
        }, previous, previous.AddMinutes(1), Now);
        Assert.Equal("source_capability_permission_denied", denied.ReasonCode);

        var future = SourceCapabilityWatermark.DecideTime(new SourceTimeBoundaryFacts
        {
            DatabaseRole = SourceDatabaseRole.Primary,
            SafeVisibleCommitBoundaryUtc = Now,
            FutureTimestampObserved = true
        }, previous, previous.AddMinutes(1), Now);
        Assert.Equal("source_time_in_future", future.ReasonCode);

        var blocked = SourceCapabilityWatermark.DecideTime(new SourceTimeBoundaryFacts
        {
            DatabaseRole = SourceDatabaseRole.Primary,
            SafeVisibleCommitBoundaryUtc = Now,
            BlockerCode = "replication_lag_unverified"
        }, previous, previous.AddMinutes(1), Now);
        Assert.Equal("replication_lag_unverified", blocked.ReasonCode);
        Assert.Equal(RecoveryNextAction.Recheck, blocked.NextAction);
    }

    [Fact]
    public void TimeBoundary_UsesESourceWallClockBoundary_WithoutClientClockOrDoubleLagSubtraction()
    {
        // 06-E: SafeVisibleCommitBoundaryUtc is a SOURCE wall-clock instant (same domain as
        // SyncWatermark.LastUpdateTime) and has the measured apply lag already subtracted on the
        // source side. The consumer must neither subtract the lag again nor mix the client clock in.
        var boundary = Now.AddSeconds(-300);
        var facts = new SourceTimeBoundaryFacts
        {
            DatabaseRole = SourceDatabaseRole.PhysicalStandby,
            IsReadOnly = true,
            ReplicationLagSeconds = 300,
            VisibilityLagSeconds = 300,
            SafeVisibleCommitBoundaryUtc = boundary
        };

        var ahead = SourceCapabilityWatermark.DecideTime(facts, Now.AddHours(-1), Now.AddSeconds(-200), Now);
        Assert.Equal(SourceWatermarkAction.Stall, ahead.Action);
        Assert.Equal("source_time_ahead_of_boundary", ahead.ReasonCode);
        Assert.Equal(Now.AddHours(-1), ahead.NextWatermark);
        Assert.Equal(boundary, ahead.EffectiveBoundary); // not shrunk a second time

        var safe = SourceCapabilityWatermark.DecideTime(facts, Now.AddHours(-1), boundary.AddSeconds(-100), Now,
            lookbackSeconds: 120);
        Assert.Equal(SourceWatermarkAction.Advance, safe.Action);
        Assert.Equal(boundary.AddSeconds(-100), safe.NextWatermark);
        Assert.Equal(boundary.AddSeconds(-100 - 120), safe.NextReadSince);
        Assert.Equal(boundary, safe.EffectiveBoundary);

        // A client "now" far in the future cannot enlarge the source-wall-clock boundary.
        var futureClient = SourceCapabilityWatermark.DecideTime(facts, Now.AddHours(-1), boundary, Now.AddYears(10));
        Assert.Equal(SourceWatermarkAction.Advance, futureClient.Action);
        Assert.Equal(boundary, futureClient.EffectiveBoundary);

        var negativeLag = SourceCapabilityWatermark.DecideTime(
            facts with { ReplicationLagSeconds = -1, VisibilityLagSeconds = -1 },
            Now.AddHours(-1), boundary.AddSeconds(-1), Now);
        Assert.Equal("source_replication_lag_invalid", negativeLag.ReasonCode);
    }

    [Fact]
    public void Mlog_CleanupOnlyBlockers_DoNotBlockOrderedAdvance_ButCleanupStaysForbidden()
    {
        // 06-E's purge-safety verdict uses BlockerCode = source_read_only / source_not_primary on a
        // DG standby. That forbids the destructive source-log cleanup, NOT the ordered MLOG read.
        foreach (var blocker in new[] { "source_read_only", "source_not_primary" })
        {
            var facts = new SourceMlogSequenceFacts
            {
                HasSequenceColumn = true,
                DedicatedMlog = true,
                SafeNonZeroStartSequence = 5000,
                MaxObservedSequence = 5004,
                SourceLogCleanupAllowed = false,
                BlockerCode = blocker
            };

            var decision = SourceCapabilityWatermark.DecideMlog(facts, null, 5004, Now);
            Assert.Equal(SourceWatermarkAction.Advance, decision.Action);
            Assert.Equal(5004, decision.NextSequence);
            Assert.False(decision.MayPurgeSourceLog);
            Assert.True(decision.MayAcknowledgeSourceLog); // acknowledging an ordered advance is not cleanup permission
            var capability = new SourceCapabilityFacts
            {
                Mlog = facts,
                BlockerCode = blocker
            };
            Assert.False(SourceCapabilityWatermark.AllowsSourceLogCleanup(capability, null, decision));
        }

        // A blocker that means the ordered sequence is unusable still stalls.
        var unusable = SourceCapabilityWatermark.DecideMlog(new SourceMlogSequenceFacts
        {
            HasSequenceColumn = true,
            DedicatedMlog = true,
            SafeNonZeroStartSequence = 5000,
            MaxObservedSequence = 5004,
            BlockerCode = "mlog_sequence_disabled"
        }, null, 5004, Now);
        Assert.Equal(SourceWatermarkAction.Stall, unusable.Action);
        Assert.Equal("mlog_sequence_disabled", unusable.ReasonCode);
    }

    [Fact]
    public void Mlog_RequiresOrderedSequence_AndNeverSkipsPersistedGaps()
    {
        var missingSequence = SourceCapabilityWatermark.DecideMlog(new SourceMlogSequenceFacts
        {
            HasSequenceColumn = false,
            DedicatedMlog = true,
            SafeNonZeroStartSequence = 100
        }, null, 10, Now);
        Assert.Equal(SourceWatermarkAction.Stall, missingSequence.Action);
        Assert.Equal("mlog_sequence_column_missing", missingSequence.ReasonCode);
        Assert.False(missingSequence.MayAdvance);

        var shared = SourceCapabilityWatermark.DecideMlog(new SourceMlogSequenceFacts
        {
            HasSequenceColumn = true,
            DedicatedMlog = false,
            SafeNonZeroStartSequence = 100
        }, null, 10, Now);
        Assert.Equal("mlog_shared_log_forbidden", shared.ReasonCode);

        var withGap = SourceCapabilityWatermark.DecideMlog(new SourceMlogSequenceFacts
        {
            HasSequenceColumn = true,
            DedicatedMlog = true,
            SafeNonZeroStartSequence = 5000,
            MaxObservedSequence = 5010,
            UnclosedSequenceGaps = [new SourceSequenceGap(5007, 5009)]
        }, 5004, 5010, Now);
        Assert.Equal(SourceWatermarkAction.Stall, withGap.Action);
        Assert.Equal("mlog_sequence_gap_persistent", withGap.ReasonCode);
        Assert.True(withGap.ManualReviewRequired);
        Assert.Equal(5007, withGap.FirstHoleSequence);
        Assert.Null(withGap.NextSequence);
        Assert.False(withGap.MayAcknowledgeSourceLog);

        var contiguous = SourceCapabilityWatermark.DecideMlog(new SourceMlogSequenceFacts
        {
            HasSequenceColumn = true,
            DedicatedMlog = true,
            SafeNonZeroStartSequence = 5000,
            MaxObservedSequence = 5004
        }, null, 5004, Now);
        Assert.Equal(SourceWatermarkAction.Advance, contiguous.Action);
        Assert.Equal(5000, contiguous.BaseSequence);
        Assert.Equal(5004, contiguous.NextSequence);
    }

    [Fact]
    public void Mlog_InitialSequenceIsNeverAssumedToBeOne_AndMissingSequenceNeedsManualReview()
    {
        var noStart = SourceCapabilityWatermark.DecideMlog(new SourceMlogSequenceFacts
        {
            HasSequenceColumn = true,
            DedicatedMlog = true,
            SafeNonZeroStartSequence = null,
            MaxObservedSequence = 5004
        }, null, 5004, Now);
        Assert.Equal(SourceWatermarkAction.Stall, noStart.Action);
        Assert.Equal("mlog_initial_sequence_required", noStart.ReasonCode);
        Assert.True(noStart.ManualReviewRequired);

        // Already-applied sequence at a non-zero start must not regress.
        var same = SourceCapabilityWatermark.DecideMlog(new SourceMlogSequenceFacts
        {
            HasSequenceColumn = true,
            DedicatedMlog = true,
            SafeNonZeroStartSequence = 5000,
            MaxObservedSequence = 5000
        }, 5000, 5000, Now);
        Assert.Equal(SourceWatermarkAction.Hold, same.Action);
        Assert.False(same.MayAdvance);
    }

    [Fact]
    public async Task SourceLogCleanup_RequiresFactsAndAClearLedger_AndNeverAbsencePermission()
    {
        var facts = new SourceCapabilityFacts
        {
            Mlog = new SourceMlogSequenceFacts
            {
                HasSequenceColumn = true,
                DedicatedMlog = true,
                SafeNonZeroStartSequence = 5000,
                MaxObservedSequence = 5004,
                SourceLogCleanupAllowed = true
            }
        };
        var decision = SourceCapabilityWatermark.DecideMlog(facts.Mlog, null, 5004, Now);
        Assert.True(decision.MayPurgeSourceLog);

        var anchor = W1C2Fixtures.Anchor("lw_cleanup");
        var committer = new InMemoryBatchEvidenceCommitter();
        await W1C2Fixtures.CommitAppliedAsync(committer, anchor,
            W1C2Fixtures.Evidence(anchor, remote: "UNKNOWN"));
        var unresolved = await W1C2Fixtures.ReviewAsync(committer, [anchor]);

        Assert.True(SourceCapabilityWatermark.AllowsSourceLogCleanup(facts, null, decision));
        Assert.False(SourceCapabilityWatermark.AllowsSourceLogCleanup(facts, unresolved, decision));

        var forbidden = facts with
        {
            Mlog = facts.Mlog with { SourceLogCleanupAllowed = false }
        };
        Assert.False(SourceCapabilityWatermark.AllowsSourceLogCleanup(forbidden, null, decision));
        Assert.False(SourceCapabilityWatermark.AllowsSourceLogCleanup(SourceCapabilityFacts.Unknown, null, null));
        Assert.False(SourceCapabilityWatermark.AllowsSourceLogCleanup(facts with { BlockerCode = "source_lock_unknown" },
            null, decision));
    }

    [Fact]
    public async Task ProbingSource_StallPreventsWatermarkCommit_AndAllowedFactsLetItAdvance()
    {
        // Own directory: the SQLite lock directory is derived from the DB directory, so a bare temp
        // root would collide with other tests holding a target lock in a parallel test run.
        var directory = Directory.CreateTempSubdirectory("w1c2_cap_");
        var dbPath = Path.Combine(directory.FullName, "state.db");
        try
        {
            var config = SyncEngineServiceTests.CreateConfig(dbPath);
            var table = config.Tables[0] with
            {
                Initialization = InitializationMode.FromTime,
                InitialTime = DateTimeOffset.UnixEpoch
            };
            config = config with { Tables = [table] };

            // The fake incremental rows carry a 2026-12-10 12:05 watermark; set the DG boundary before it.
            var source = new ProbeSource
            {
                Facts = new SourceCapabilityFacts
                {
                    TimeBoundary = new SourceTimeBoundaryFacts
                    {
                        DatabaseRole = SourceDatabaseRole.PhysicalStandby,
                        IsReadOnly = true,
                        SafeVisibleCommitBoundaryUtc = new DateTimeOffset(2026, 12, 10, 11, 0, 0, TimeSpan.Zero)
                    }
                }
            };
            var sink = new SyncEngineServiceTests.FakeDorisSink();
            var store = new SqliteStateStore(dbPath);
            var engine = new SyncEngineService([source], sink, store);

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            Assert.False(report.Succeeded);
            Assert.Contains("source_time_ahead_of_boundary", report.ErrorMessage);
            var checkpoint = await store.GetCheckpointAsync(TablePlan.Create(config, table).Identity, default);
            Assert.NotNull(checkpoint);
            Assert.Equal(DateTimeOffset.UnixEpoch, checkpoint!.LastUpdateTime);
            Assert.Equal(0, source.AckCount);

            // With a safe boundary after the observed time the same run advances to the observed value.
            source.Facts = new SourceCapabilityFacts
            {
                TimeBoundary = new SourceTimeBoundaryFacts
                {
                    DatabaseRole = SourceDatabaseRole.PhysicalStandby,
                    IsReadOnly = true,
                    SafeVisibleCommitBoundaryUtc = DateTimeOffset.UtcNow.AddMinutes(5)
                }
            };
            var success = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);
            Assert.True(success.Succeeded, success.ErrorMessage);
            var advanced = await store.GetCheckpointAsync(TablePlan.Create(config, table).Identity, default);
            Assert.Equal(new DateTimeOffset(2026, 12, 10, 12, 5, 0, TimeSpan.Zero), advanced!.LastUpdateTime);
        }
        finally
        {
            TestDatabase.Release(dbPath);
            if (File.Exists(dbPath)) File.Delete(dbPath);
            if (Directory.Exists(directory.FullName)) directory.Delete(true);
        }
    }

    [Fact]
    public async Task Mysql_ConservativeUnknownProbeFacts_DoNotChangeTheLegacyTimeIncrement()
    {
        // 06-E: MySqlSourceAdapter's probe is a conservative Unknown
        // ("mysql_capability_facts_unavailable"). That absence is "not applicable", not "unsafe",
        // so the existing update-time + lookback increment path is unchanged (T25 MySQL regression).
        var directory = Directory.CreateTempSubdirectory("w1c2_mysql_");
        var dbPath = Path.Combine(directory.FullName, "state.db");
        try
        {
            var config = SyncEngineServiceTests.CreateConfig(dbPath);
            var table = config.Tables[0] with
            {
                Initialization = InitializationMode.FromTime,
                InitialTime = DateTimeOffset.UnixEpoch
            };
            config = config with { Tables = [table] };
            var source = new ProbeSource
            {
                Facts = SourceCapabilityFacts.Unknown with { BlockerCode = "mysql_capability_facts_unavailable" }
            };
            var sink = new SyncEngineServiceTests.FakeDorisSink();
            var store = new SqliteStateStore(dbPath);
            var engine = new SyncEngineService([source], sink, store);

            var report = await engine.RunTableSyncAsync(config, table, SyncMode.Incremental, default);

            Assert.True(report.Succeeded, report.ErrorMessage);
            var checkpoint = await store.GetCheckpointAsync(TablePlan.Create(config, table).Identity, default);
            Assert.NotNull(checkpoint);
            Assert.Equal(new DateTimeOffset(2026, 12, 10, 12, 5, 0, TimeSpan.Zero), checkpoint!.LastUpdateTime);
            Assert.Equal(1, source.AckCount);
        }
        finally
        {
            TestDatabase.Release(dbPath);
            if (File.Exists(dbPath)) File.Delete(dbPath);
            if (Directory.Exists(directory.FullName)) directory.Delete(true);
        }
    }

    [Fact]
    public void ExecutionBindingFactory_SameIdentityAsTablePlanCreate_AndDerivesTargetFromTheSameSnapshot()
    {
        var config = SyncEngineServiceTests.CreateConfig(Path.Combine(Path.GetTempPath(),
            $"w1c2_bind_{Guid.NewGuid():N}.db"));
        var table = config.Tables[0] with { BatchRowCount = 7 };

        var binding = ExecutionBindingFactory.Bind(config, table);
        var plan = TablePlan.Create(config, table);

        Assert.Equal(plan.Identity, binding.Identity);
        Assert.Equal(binding.Identity.MappingHash, binding.MappingHash);
        Assert.Equal(binding.Identity.TargetKey, binding.TargetKey);
        Assert.Equal(BatchEvidenceTarget.FromConfig(binding.Identity, config, table), binding.ExpectedTarget);
        Assert.Equal(binding.Stream("lw_label"), BatchEvidenceStream.For(binding.Identity, "lw_label"));
    }

    private sealed class ProbeSource : SyncEngineServiceTests.FakeSourceAdapter, ISourceCapabilityProbe
    {
        public SourceCapabilityFacts Facts { get; set; } = SourceCapabilityFacts.Unknown;

        public Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(SourceConnectionConfig connection,
            TableSyncConfig table, CancellationToken ct) => Task.FromResult(Facts);
    }
}