using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Recovery;
using LetheWake.Core.Translation;
using LetheWake.Sources.Oracle;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W1 fix03 / 06: Oracle MLOG coverage observation and adjudication.
/// A visible MIN/MAX/COUNT range is retained as an observation only (never as a safe start and
/// never as the commit watermark). The adjudicator distinguishes a stable range, a normal append
/// and cleanup of history strictly before the anchor from a disappeared required prefix, a range
/// that became empty, an empty-log jump, an unobservable range and a late low sequence. A resumed
/// boundary may carry the earlier persisted observation; an old-format boundary without one is
/// never re-baselined to a shortened range. All values are synthetic and offline.
/// </summary>
public sealed class W1Fix03A06CoverageTests
{
    private const long Anchor = 4000;
    private static readonly DateTimeOffset AdmittedAt = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset FreshAt = AdmittedAt.AddSeconds(30);

    private static SourceCapabilityFacts Observed(
        long? min,
        long? max,
        long? count,
        long? safeStart = null,
        bool rangeUnavailable = false,
        SourceDatabaseRole role = SourceDatabaseRole.Primary) => new()
    {
        TimeBoundary = new SourceTimeBoundaryFacts
        {
            DatabaseRole = role,
            SafeVisibleCommitBoundaryUtc = AdmittedAt.AddMinutes(5)
        },
        Mlog = new SourceMlogSequenceFacts
        {
            HasSequenceColumn = true,
            DedicatedMlog = true,
            SafeNonZeroStartSequence = safeStart,
            MinObservedSequence = min,
            MaxObservedSequence = max,
            ObservedRowCount = count,
            ObservedRangeUnavailable = rangeUnavailable,
            SourceLogCleanupAllowed = true
        }
    };

    private static MlogBoundaryRequest Request(
        SourceCapabilityFacts facts,
        long? initialSequence = Anchor,
        SyncWatermark? current = null,
        SyncWatermark? resume = null,
        bool allowFullOnly = false,
        int generation = 1,
        DateTimeOffset? capturedAt = null) => new()
    {
        Table = W1Fix06Facts.MlogTable(initialSequence),
        CurrentCheckpoint = current,
        ResumeBoundary = resume,
        Facts = facts,
        HasCapabilityProbe = true,
        AllowFullOnlyIncrementalUnready = allowFullOnly,
        CapturedAtUtc = capturedAt ?? AdmittedAt,
        ProbeGeneration = generation
    };

    private static MlogBoundaryRequest Fresh(MlogBoundaryRequest request, SourceCapabilityFacts facts) =>
        request with
        {
            Facts = facts,
            CapturedAtUtc = FreshAt,
            ProbeGeneration = request.ProbeGeneration + 1
        };

    private static SyncWatermark Checkpoint(long sequence) =>
        new(null, sequence, AdmittedAt.AddMinutes(-1));

    private static SyncWatermark Resume(long? sequence, long? min = null, long? max = null, long? count = null) =>
        new(null, sequence, AdmittedAt.AddMinutes(-2))
        {
            ObservedMinSequence = min,
            ObservedMaxSequence = max,
            ObservedRowCount = count
        };

    private static void AssertBlocked(MlogBoundaryDecision decision, string code)
    {
        Assert.Equal(MlogBoundaryVerdict.Blocked, decision.Verdict);
        Assert.True(decision.IsBlocked);
        Assert.Equal(code, decision.BlockerCode);
        Assert.Null(decision.StartSequence);
        Assert.Null(decision.WatermarkSequence);
        Assert.False(decision.MayReadFull);
        Assert.False(decision.IncrementalReady);
    }

    private static OracleSourceCapability RawCapability(
        long? minimum,
        long? maximum,
        long? rows,
        bool permissionDenied = false) => new()
    {
        Schema = "MES",
        Table = W1EFixtures.TableName,
        Columns = ["UNIT_RRN", "SEQUENCE$$", "DMLTYPE$$"],
        PrimaryKeyColumns = ["UNIT_RRN"],
        Mlog = new OracleMlogFacts
        {
            TableName = W1EFixtures.MlogTableName,
            MetadataFound = true,
            SequenceEnabled = true,
            PrimaryKeyEnabled = true,
            Columns = ["UNIT_RRN", "SEQUENCE$$", "DMLTYPE$$"],
            MinimumSequence = minimum,
            MaximumSequence = maximum,
            RowCount = rows
        },
        Role = new SourceRoleFacts
        {
            Role = SourceDatabaseRole.Primary,
            OpenMode = SourceOpenMode.ReadWrite
        },
        Unknowns = [],
        PermissionDenied = permissionDenied
    };

    private sealed class BoundsQuery(Func<OracleCapabilityQueryResult> bounds, IOracleCapabilityQuery inner)
        : IOracleCapabilityQuery
    {
        public Task<OracleCapabilityQueryResult> QueryAsync(SqlStatement statement, CancellationToken ct) =>
            statement.Sql.Contains("MIN(SEQUENCE$$)", StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(bounds())
                : inner.QueryAsync(statement, ct);
    }

    // ---------------------------------------------------------------------------------------------
    // A. Observation retention: the real probe -> mapping path keeps MIN/COUNT and unavailability.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Probe_RealMapping_RetainsObservedRange_AsObservationOnly()
    {
        var query = W1EFixtures.UnitOracleQuery(
            minimumSequence: 4001, maximumSequence: 5010, rowCount: 1010);
        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            query, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);
        Assert.Equal(4001, capability.Mlog.MinimumSequence);
        Assert.Equal(5010, capability.Mlog.MaximumSequence);
        Assert.Equal(1010, capability.Mlog.RowCount);
        Assert.Contains(SourceCapabilityMapping.VisibleRangeLowerPrefixUnproven, capability.Unknowns);

        var facts = await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
            query, W1EFixtures.OracleMlogTable(), CancellationToken.None);

        Assert.True(facts.Mlog.HasSequenceColumn);
        Assert.True(facts.Mlog.DedicatedMlog);
        Assert.Null(facts.Mlog.SafeNonZeroStartSequence);
        Assert.Equal(4001, facts.Mlog.MinObservedSequence);
        Assert.Equal(5010, facts.Mlog.MaxObservedSequence);
        Assert.Equal(1010, facts.Mlog.ObservedRowCount);
        Assert.False(facts.Mlog.ObservedRangeUnavailable);
        Assert.Empty(facts.Mlog.UnclosedSequenceGaps);
        Assert.True(facts.Mlog.SourceLogCleanupAllowed);
        Assert.Null(facts.Mlog.BlockerCode);
        Assert.Null(facts.BlockerCode);
        Assert.Equal(1, facts.Mlog.FormatVersion);

        // The retained minimum is an observation only: it is never a proven start.
        var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(facts));
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, decision.Verdict);
        Assert.Equal(Anchor, decision.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.ExplicitInitialSequence, decision.Source);
        Assert.Equal(4001, decision.AdmittedObservedMinSequence);
        Assert.Equal(5010, decision.AdmittedObservedMaxSequence);
        Assert.Equal(1010, decision.AdmittedObservedRowCount);
    }

    [Fact]
    public async Task Probe_EmptyLog_MapsObservableEmptyState_NotUnavailable()
    {
        var query = new BoundsQuery(
            () => OracleCapabilityQueryResult.FromRows(new object?[][] { new object?[] { null, null, 0L } }),
            W1EFixtures.UnitOracleQuery());

        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            query, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);
        Assert.Contains("mlog_sequence_range_empty", capability.Unknowns);

        var facts = await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
            query, W1EFixtures.OracleMlogTable(), CancellationToken.None);

        Assert.Null(facts.Mlog.SafeNonZeroStartSequence);
        Assert.Null(facts.Mlog.MinObservedSequence);
        Assert.Null(facts.Mlog.MaxObservedSequence);
        Assert.Equal(0L, facts.Mlog.ObservedRowCount);
        Assert.False(facts.Mlog.ObservedRangeUnavailable);
        Assert.Null(facts.Mlog.BlockerCode);

        var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(facts));
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, decision.Verdict);
        Assert.Equal(Anchor, decision.StartSequence);
        Assert.Equal(0L, decision.AdmittedObservedRowCount);
        Assert.Null(decision.AdmittedObservedMinSequence);
    }

    [Fact]
    public async Task Probe_BoundsQueryFailure_MapsRangeUnavailable_AndBlocksCoverageNotStart()
    {
        // ORA-03113 is not a permission/visibility error (942/1031/1039), so PermissionDenied
        // stays false and the mapping must report the range as unobservable on its own.
        var query = new BoundsQuery(
            () => OracleCapabilityQueryResult.Error(3113, "ORA-03113: end-of-file on communication channel"),
            W1EFixtures.UnitOracleQuery());

        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            query, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);
        Assert.False(capability.PermissionDenied);

        var facts = await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
            query, W1EFixtures.OracleMlogTable(), CancellationToken.None);

        Assert.Null(facts.Mlog.SafeNonZeroStartSequence);
        Assert.Null(facts.Mlog.MinObservedSequence);
        Assert.Null(facts.Mlog.MaxObservedSequence);
        Assert.Null(facts.Mlog.ObservedRowCount);
        Assert.True(facts.Mlog.ObservedRangeUnavailable);
        Assert.False(facts.TimeBoundary.PermissionDenied);
        Assert.Null(facts.Mlog.BlockerCode);

        // With an explicit anchor and no independent safe start the unavailable observation blocks.
        var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(facts));
        AssertBlocked(decision, MlogBoundaryAdjudicator.CoverageUnobservable);
    }

    [Fact]
    public async Task Probe_BoundsPermissionDenied_MapsUnavailable_ButCapabilityBlockWins()
    {
        var query = new BoundsQuery(
            () => OracleCapabilityQueryResult.Error(942, "ORA-00942: table or view does not exist"),
            W1EFixtures.UnitOracleQuery());

        var facts = await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
            query, W1EFixtures.OracleMlogTable(), CancellationToken.None);

        Assert.True(facts.TimeBoundary.PermissionDenied);
        Assert.Null(facts.Mlog.SafeNonZeroStartSequence);
        Assert.Null(facts.Mlog.ObservedRowCount);
        Assert.True(facts.Mlog.ObservedRangeUnavailable);

        // The pre-existing capability blocker (permission denied) keeps priority.
        var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(facts));
        AssertBlocked(decision, "mlog_permission_denied");
    }

    [Fact]
    public async Task Probe_EmptyOrMalformedBoundsRows_MapRangeUnavailable()
    {
        Func<OracleCapabilityQueryResult>[] cases =
        [
            () => OracleCapabilityQueryResult.FromRows(),
            () => OracleCapabilityQueryResult.FromRows(new object?[][] { new object?[] { 4001L, 5010L } }),
            () => OracleCapabilityQueryResult.FromRows(new object?[][] { new object?[] { null, null, null } }),
            () => OracleCapabilityQueryResult.FromRows(new object?[][] { new object?[] { null, null, 5L } }),
            () => OracleCapabilityQueryResult.FromRows(new object?[][] { new object?[] { 4001L, null, 5L } }),
            () => OracleCapabilityQueryResult.FromRows(new object?[][] { new object?[] { 5010L, 4001L, 3L } }),
            () => OracleCapabilityQueryResult.FromRows(new object?[][] { new object?[] { 4001L, 5010L, 0L } }),
            () => OracleCapabilityQueryResult.FromRows(new object?[][] { new object?[] { 4001L, 5010L, -1L } })
        ];

        foreach (var bounds in cases)
        {
            var query = new BoundsQuery(bounds, W1EFixtures.UnitOracleQuery());
            var facts = await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
                query, W1EFixtures.OracleMlogTable(), CancellationToken.None);

            Assert.Null(facts.Mlog.SafeNonZeroStartSequence);
            Assert.True(facts.Mlog.ObservedRangeUnavailable);
            Assert.Null(facts.Mlog.ObservedRowCount);
            Assert.Null(facts.Mlog.MinObservedSequence);
            Assert.Null(facts.Mlog.MaxObservedSequence);

            var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(facts));
            AssertBlocked(decision, MlogBoundaryAdjudicator.CoverageUnobservable);
        }
    }

    [Fact]
    public async Task Probe_IncompleteVisibleRange_KeepsObservationAndGapBlocker_NotUnavailable()
    {
        var query = new BoundsQuery(
            () => OracleCapabilityQueryResult.FromRows(new object?[][] { new object?[] { 1001L, 1004L, 3L } }),
            W1EFixtures.UnitOracleQuery());

        var capability = await OracleSourceCapabilityProbe.ProbeAsync(
            query, "MES", W1EFixtures.TableName, W1EFixtures.MlogTableName, CancellationToken.None);
        Assert.Contains("mlog_visible_sequence_range_incomplete", capability.Unknowns);

        var facts = await OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
            query, W1EFixtures.OracleMlogTable(), CancellationToken.None);

        Assert.Null(facts.Mlog.SafeNonZeroStartSequence);
        Assert.Equal(1001, facts.Mlog.MinObservedSequence);
        Assert.Equal(1004, facts.Mlog.MaxObservedSequence);
        Assert.Equal(3, facts.Mlog.ObservedRowCount);
        Assert.False(facts.Mlog.ObservedRangeUnavailable);
        Assert.Equal("mlog_unclosed_sequence_gaps", facts.Mlog.BlockerCode);

        var decision = MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(facts));
        AssertBlocked(decision, "mlog_unclosed_sequence_gaps");
    }

    [Fact]
    public void ToMlogSequenceFacts_RawCapability_RetainsRanges_AndFlagsOnlyUnobservableOnes()
    {
        var table = W1EFixtures.OracleMlogTable();

        var valid = SourceCapabilityMapping.ToMlogSequenceFacts(RawCapability(4001, 5010, 1010), table);
        Assert.Null(valid.SafeNonZeroStartSequence);
        Assert.Equal(4001, valid.MinObservedSequence);
        Assert.Equal(5010, valid.MaxObservedSequence);
        Assert.Equal(1010, valid.ObservedRowCount);
        Assert.False(valid.ObservedRangeUnavailable);

        var empty = SourceCapabilityMapping.ToMlogSequenceFacts(RawCapability(null, null, 0), table);
        Assert.Null(empty.SafeNonZeroStartSequence);
        Assert.Null(empty.MinObservedSequence);
        Assert.Null(empty.MaxObservedSequence);
        Assert.Equal(0, empty.ObservedRowCount);
        Assert.False(empty.ObservedRangeUnavailable);

        var permission = SourceCapabilityMapping.ToMlogSequenceFacts(
            RawCapability(4001, 5010, 1010, permissionDenied: true), table);
        Assert.True(permission.ObservedRangeUnavailable);
        // The raw observations stay mapped even when the range is flagged unavailable.
        Assert.Equal(4001, permission.MinObservedSequence);
        Assert.Equal(5010, permission.MaxObservedSequence);
        Assert.Equal(1010, permission.ObservedRowCount);
        Assert.Null(permission.SafeNonZeroStartSequence);

        var nullCount = SourceCapabilityMapping.ToMlogSequenceFacts(RawCapability(4001, 5010, null), table);
        Assert.True(nullCount.ObservedRangeUnavailable);
        Assert.Equal(4001, nullCount.MinObservedSequence);

        var missingBounds = SourceCapabilityMapping.ToMlogSequenceFacts(RawCapability(null, 5010, 5), table);
        Assert.True(missingBounds.ObservedRangeUnavailable);

        var inverted = SourceCapabilityMapping.ToMlogSequenceFacts(RawCapability(5010, 4001, 3), table);
        Assert.True(inverted.ObservedRangeUnavailable);
        // An inverted range is not an unclosed-gap observation: do not mislabel it from raw bounds.
        Assert.Null(inverted.BlockerCode);

        var zeroWithBounds = SourceCapabilityMapping.ToMlogSequenceFacts(RawCapability(4001, 5010, 0), table);
        Assert.True(zeroWithBounds.ObservedRangeUnavailable);

        var incomplete = SourceCapabilityMapping.ToMlogSequenceFacts(RawCapability(1001, 1004, 3), table);
        Assert.False(incomplete.ObservedRangeUnavailable);
        Assert.Equal("mlog_unclosed_sequence_gaps", incomplete.BlockerCode);
        Assert.Equal(1001, incomplete.MinObservedSequence);
        Assert.Equal(3, incomplete.ObservedRowCount);
    }

    // ---------------------------------------------------------------------------------------------
    // B. First full run: admission baseline and commit-time two-instant coverage comparison.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void ExplicitAnchor_StableObservation_AdmitsAndCommitsAnchoredAtStart()
    {
        var facts = Observed(4001, 5010, 1010);
        var request = Request(facts);
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);

        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admitted.Verdict);
        Assert.Equal(Anchor, admitted.StartSequence);
        Assert.Equal(Anchor, admitted.WatermarkSequence);
        Assert.Equal(MlogBoundaryStartSource.ExplicitInitialSequence, admitted.Source);
        Assert.Equal(4001, admitted.AdmittedObservedMinSequence);
        Assert.Equal(5010, admitted.AdmittedObservedMaxSequence);
        Assert.Equal(1010, admitted.AdmittedObservedRowCount);

        var rechecked = MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, Fresh(request, facts), Anchor);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, rechecked.Verdict);
        Assert.Equal(Anchor, rechecked.StartSequence);
        Assert.Equal(Anchor, rechecked.WatermarkSequence);
        Assert.Equal(4001, rechecked.AdmittedObservedMinSequence);

        var attached = MlogBoundaryAdjudicator.AttachAdmittedObservation(
            new SyncWatermark(null, admitted.WatermarkSequence, AdmittedAt), admitted);
        Assert.Equal(Anchor, attached.LastSequence);
        Assert.Equal(4001, attached.ObservedMinSequence);
        Assert.Equal(5010, attached.ObservedMaxSequence);
        Assert.Equal(1010, attached.ObservedRowCount);

        var stripped = MlogBoundaryAdjudicator.StripRunObservation(attached);
        Assert.Equal(Anchor, stripped.LastSequence);
        Assert.Null(stripped.ObservedMinSequence);
        Assert.Null(stripped.ObservedMaxSequence);
        Assert.Null(stripped.ObservedRowCount);
    }

    [Fact]
    public void ExistingCheckpoint_StableAndNormalAppend_KeepAdmittedAnchor()
    {
        var request = Request(Observed(4001, 5010, 1010), initialSequence: null, current: Checkpoint(Anchor));
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admitted.Verdict);
        Assert.Equal(Anchor, admitted.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.ExistingTrustedCheckpoint, admitted.Source);

        var stable = MlogBoundaryAdjudicator.RevalidateBeforeCommit(
            admitted, Fresh(request, Observed(4001, 5010, 1010)), Anchor);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, stable.Verdict);
        Assert.Equal(Anchor, stable.WatermarkSequence);

        var appended = MlogBoundaryAdjudicator.RevalidateBeforeCommit(
            admitted, Fresh(request, Observed(4001, 5050, 1050)), Anchor);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, appended.Verdict);
        Assert.Equal(Anchor, appended.StartSequence);
        Assert.Equal(Anchor, appended.WatermarkSequence);
        Assert.NotEqual(5050, appended.WatermarkSequence);
    }

    [Fact]
    public void RequiredPrefixDisappears_BlocksForExplicitAnchorAndTrustedCheckpoint()
    {
        // 4001..5010 -> 5001..5010: each range is contiguous and the same MAX, but the prefix the
        // run needs from 4001 is gone.
        var explicitRequest = Request(Observed(4001, 5010, 1010));
        var explicitAdmitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(explicitRequest);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, explicitAdmitted.Verdict);
        Assert.Equal(Anchor, explicitAdmitted.StartSequence);
        AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(
                explicitAdmitted, Fresh(explicitRequest, Observed(5001, 5010, 10)), Anchor),
            MlogBoundaryAdjudicator.LogPurgedPastBoundary);

        var checkpointRequest = Request(Observed(4001, 5010, 1010), initialSequence: null, current: Checkpoint(Anchor));
        var checkpointAdmitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(checkpointRequest);
        Assert.Equal(Anchor, checkpointAdmitted.StartSequence);
        AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(
                checkpointAdmitted, Fresh(checkpointRequest, Observed(5001, 5010, 10)), Anchor),
            MlogBoundaryAdjudicator.LogPurgedPastBoundary);
    }

    [Fact]
    public void RequiredPrefixDisappears_WhileRangeAlsoGrows_Blocks()
    {
        // 4001..5010 -> 5001..5050 (shorter prefix, larger maximum).
        var request = Request(Observed(4001, 5010, 1010));
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(
                admitted, Fresh(request, Observed(5001, 5050, 50)), Anchor),
            MlogBoundaryAdjudicator.LogPurgedPastBoundary);
    }

    [Fact]
    public void CleanupOfHistoryAtOrBeforeAnchor_IsNotRejected()
    {
        // 3001..5010 -> 3501..5010: the minimum moved, but the next needed sequence 4001 is intact.
        var first = Request(Observed(3001, 5010, 2010));
        var admittedFirst = MlogBoundaryAdjudicator.EvaluateBeforeFull(first);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admittedFirst.Verdict);
        var cleanedTo3501 = MlogBoundaryAdjudicator.RevalidateBeforeCommit(
            admittedFirst, Fresh(first, Observed(3501, 5010, 1510)), Anchor);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, cleanedTo3501.Verdict);
        Assert.Equal(Anchor, cleanedTo3501.StartSequence);
        Assert.Equal(Anchor, cleanedTo3501.WatermarkSequence);

        // 3001..5010 -> 4001..5010 (cleanup up to the anchor itself) is also allowed.
        var second = Request(Observed(3001, 5010, 2010));
        var admittedSecond = MlogBoundaryAdjudicator.EvaluateBeforeFull(second);
        var cleanedTo4001 = MlogBoundaryAdjudicator.RevalidateBeforeCommit(
            admittedSecond, Fresh(second, Observed(4001, 5010, 1010)), Anchor);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, cleanedTo4001.Verdict);
        Assert.Equal(Anchor, cleanedTo4001.WatermarkSequence);
    }

    [Fact]
    public void PreviouslyAboveAnchorRangeBecomesEmpty_Blocks()
    {
        var request = Request(Observed(4001, 5010, 1010));
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(
                admitted, Fresh(request, Observed(null, null, 0)), Anchor),
            MlogBoundaryAdjudicator.LogPurgedPastBoundary);
    }

    [Fact]
    public void RangeOnlyAtOrBelowAnchorBecomingEmpty_IsNotRejected()
    {
        // Every previously observed row is <= anchor: none of it was needed for continuation.
        var request = Request(Observed(3001, 4000, 1000));
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        var empty = MlogBoundaryAdjudicator.RevalidateBeforeCommit(
            admitted, Fresh(request, Observed(null, null, 0)), Anchor);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, empty.Verdict);
        Assert.Equal(Anchor, empty.StartSequence);
        Assert.Equal(Anchor, empty.WatermarkSequence);
    }

    [Fact]
    public void EmptyLogStable_OrAdjacentAppend_IsAccepted()
    {
        var request = Request(Observed(null, null, 0));
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admitted.Verdict);
        Assert.Equal(Anchor, admitted.StartSequence);
        Assert.Equal(0, admitted.AdmittedObservedRowCount);

        var stillEmpty = MlogBoundaryAdjudicator.RevalidateBeforeCommit(
            admitted, Fresh(request, Observed(null, null, 0)), Anchor);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, stillEmpty.Verdict);
        Assert.Equal(Anchor, stillEmpty.WatermarkSequence);

        // The next sequence after the anchor is exactly 4001: adjacent rows are normal progress.
        var adjacent = MlogBoundaryAdjudicator.RevalidateBeforeCommit(
            admitted, Fresh(request, Observed(4001, 4010, 10)), Anchor);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, adjacent.Verdict);
        Assert.Equal(Anchor, adjacent.WatermarkSequence);
    }

    [Fact]
    public void EmptyLogJumpingAboveNextSequence_BlocksAsCoverageUnproven()
    {
        var request = Request(Observed(null, null, 0));
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);

        // 5001..5010 out of an empty baseline: the gap from 4001 is unproven.
        AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(
                admitted, Fresh(request, Observed(5001, 5010, 10)), Anchor),
            MlogBoundaryAdjudicator.CoverageUnproven);

        // 4002 skips 4001, the very next needed sequence.
        AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(
                admitted, Fresh(request, Observed(4002, 4010, 9)), Anchor),
            MlogBoundaryAdjudicator.CoverageUnproven);
    }

    [Fact]
    public void RangeUnavailable_BlocksAtAdmissionAndCommit_UnlessIndependentlyProven()
    {
        var unavailable = Observed(null, null, null, rangeUnavailable: true);
        AssertBlocked(MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(unavailable)),
            MlogBoundaryAdjudicator.CoverageUnobservable);

        var request = Request(Observed(4001, 5010, 1010));
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(
                admitted, Fresh(request, Observed(null, null, null, rangeUnavailable: true)), Anchor),
            MlogBoundaryAdjudicator.CoverageUnobservable);

        // An independently proven safe start at/below the anchor covers the suffix even when the
        // visible range could not be observed.
        var independentlyProven = Observed(4001, 5010, 1010, safeStart: Anchor, rangeUnavailable: true);
        var provenAdmission = MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(independentlyProven));
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, provenAdmission.Verdict);
        Assert.Equal(Anchor, provenAdmission.StartSequence);

        var provenFresh = Observed(5001, 5010, 10, safeStart: Anchor, rangeUnavailable: true);
        var provenRecheck = MlogBoundaryAdjudicator.RevalidateBeforeCommit(
            provenAdmission, Fresh(Request(independentlyProven), provenFresh), Anchor);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, provenRecheck.Verdict);
        Assert.Equal(Anchor, provenRecheck.WatermarkSequence);
    }

    [Fact]
    public void LateCommitAtOrBelowAnchor_BlocksBelowBoundary()
    {
        var request = Request(Observed(4001, 5010, 1010));
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);

        // Sequence 4000 (<= the anchor) committed late and became visible.
        AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(
                admitted, Fresh(request, Observed(4000, 5010, 1011)), Anchor),
            MlogBoundaryAdjudicator.LateCommitBelowBoundary);
    }

    [Fact]
    public void LostFreshObservation_BlocksAsCoverageUnproven()
    {
        var request = Request(Observed(4001, 5010, 1010));
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);

        AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(
                admitted, Fresh(request, Observed(null, null, null)), Anchor),
            MlogBoundaryAdjudicator.CoverageUnproven);
    }

    [Fact]
    public void FirstStaticHighMin_IsNotGuessedAsPurge_AtAdmission_OrOnAnUnchangedRecheck()
    {
        // Only one static high MIN with no earlier observation: no purge inference is allowed.
        var request = Request(Observed(5001, 5010, 10));
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admitted.Verdict);
        Assert.Equal(Anchor, admitted.StartSequence);
        Assert.Equal(Anchor, admitted.WatermarkSequence);

        var unchanged = MlogBoundaryAdjudicator.RevalidateBeforeCommit(
            admitted, Fresh(request, Observed(5001, 5010, 10)), Anchor);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, unchanged.Verdict);
        Assert.Equal(Anchor, unchanged.WatermarkSequence);

        // The same holds for an existing trusted checkpoint (W1Fix06 regression path).
        var checkpointRequest = Request(Observed(5001, 5010, 10), initialSequence: null,
            current: Checkpoint(Anchor));
        var checkpointDecision = MlogBoundaryAdjudicator.EvaluateBeforeFull(checkpointRequest);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, checkpointDecision.Verdict);
        Assert.Equal(Anchor, checkpointDecision.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.ExistingTrustedCheckpoint, checkpointDecision.Source);

        // Only a subsequent forward move of the minimum past anchor + 1 is a purge signal.
        AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(
                admitted, Fresh(request, Observed(5501, 5510, 10)), Anchor),
            MlogBoundaryAdjudicator.LogPurgedPastBoundary);
    }

    [Fact]
    public void AnchorAtLongMaxValue_IsOverflowSafe()
    {
        var request = Request(
            Observed(long.MaxValue, long.MaxValue, 1), initialSequence: long.MaxValue);
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admitted.Verdict);
        Assert.Equal(long.MaxValue, admitted.StartSequence);

        var rechecked = MlogBoundaryAdjudicator.RevalidateBeforeCommit(
            admitted, Fresh(request, Observed(long.MaxValue, long.MaxValue, 1)), long.MaxValue);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, rechecked.Verdict);
        Assert.Equal(long.MaxValue, rechecked.WatermarkSequence);

        // anchor + 1 would wrap; min1 == anchor + 1 is the legal adjacent boundary here.
        var adjacentRequest = Request(
            Observed(long.MaxValue - 2, long.MaxValue, 3), initialSequence: long.MaxValue - 1);
        var adjacentAdmitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(adjacentRequest);
        Assert.Equal(long.MaxValue - 1, adjacentAdmitted.StartSequence);
        var adjacent = MlogBoundaryAdjudicator.RevalidateBeforeCommit(
            adjacentAdmitted, Fresh(adjacentRequest, Observed(long.MaxValue, long.MaxValue, 1)),
            long.MaxValue - 1);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, adjacent.Verdict);
        Assert.Equal(long.MaxValue - 1, adjacent.WatermarkSequence);
    }

    [Fact]
    public void ExistingGuardsKeepPriority_OverCoverageComparison()
    {
        var request = Request(Observed(4001, 5010, 1010));
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        var forkGone = Observed(5001, 5010, 10);

        // Candidate mismatch is checked before the coverage comparison.
        AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(
                admitted, Fresh(request, forkGone), 4001),
            MlogBoundaryAdjudicator.WatermarkMismatch);

        // Stale evidence stays stale even when the fresh facts show a disappeared prefix.
        AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(admitted, request, Anchor),
            MlogBoundaryAdjudicator.RevalidationNotFresh);
    }

    [Fact]
    public void AttachAndStrip_LeaveBlockedOrUnreadyBoundaryUnchanged_AndKeepNullsNull()
    {
        var boundary = new SyncWatermark(null, Anchor, AdmittedAt);

        var blocked = MlogBoundaryAdjudicator.EvaluateBeforeFull(
            Request(Observed(null, null, null, rangeUnavailable: true)));
        Assert.Equal(boundary, MlogBoundaryAdjudicator.AttachAdmittedObservation(boundary, blocked));

        var unreadyRequest = Request(Observed(null, null, 0), initialSequence: null, allowFullOnly: true);
        var unready = MlogBoundaryAdjudicator.EvaluateBeforeFull(unreadyRequest);
        Assert.Equal(MlogBoundaryVerdict.FullOnlyIncrementalUnready, unready.Verdict);
        Assert.Equal(boundary, MlogBoundaryAdjudicator.AttachAdmittedObservation(boundary, unready));

        // No observation at all (synthetic facts without Observed*): the boundary is unchanged.
        var noObservation = Observed(null, null, null);
        var admittedWithoutObservation = MlogBoundaryAdjudicator.EvaluateBeforeFull(Request(noObservation));
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admittedWithoutObservation.Verdict);
        Assert.Equal(boundary, MlogBoundaryAdjudicator.AttachAdmittedObservation(boundary, admittedWithoutObservation));

        // An empty observed log copies the zero count and leaves the absent bounds null.
        var emptyRequest = Request(Observed(null, null, 0));
        var emptyAdmitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(emptyRequest);
        var attached = MlogBoundaryAdjudicator.AttachAdmittedObservation(boundary, emptyAdmitted);
        Assert.Null(attached.ObservedMinSequence);
        Assert.Null(attached.ObservedMaxSequence);
        Assert.Equal(0, attached.ObservedRowCount);
    }

    // ---------------------------------------------------------------------------------------------
    // C. Cross-process restart: persisted observation baseline vs legacy boundary without one.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void ResumeWithPersistedObservation_StableAdmission_ThenPrefixLossAtCommitBlocks()
    {
        var persisted = Resume(Anchor, 4001, 5010, 1010);
        var request = Request(Observed(4001, 5010, 1010), initialSequence: null, resume: persisted);
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);

        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admitted.Verdict);
        Assert.Equal(Anchor, admitted.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.ResumedFullBoundary, admitted.Source);
        Assert.Equal(4001, admitted.AdmittedObservedMinSequence);
        Assert.Equal(5010, admitted.AdmittedObservedMaxSequence);
        Assert.Equal(1010, admitted.AdmittedObservedRowCount);

        AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(
                admitted, Fresh(request, Observed(5001, 5010, 10)), Anchor),
            MlogBoundaryAdjudicator.LogPurgedPastBoundary);
    }

    [Fact]
    public void ResumeWithPersistedObservation_PrefixLossAtRestart_BlocksImmediatelyAtAdmission()
    {
        var persisted = Resume(Anchor, 4001, 5010, 1010);
        var request = Request(Observed(5001, 5010, 10), initialSequence: null, resume: persisted);

        // No new baseline: 5001..5010 is compared with the persisted 4001..5010.
        AssertBlocked(MlogBoundaryAdjudicator.EvaluateBeforeFull(request),
            MlogBoundaryAdjudicator.LogPurgedPastBoundary);

        // Even with the full-only opt-in this is a hard coverage block, never a downgrade.
        AssertBlocked(MlogBoundaryAdjudicator.EvaluateBeforeFull(request with { AllowFullOnlyIncrementalUnready = true }),
            MlogBoundaryAdjudicator.LogPurgedPastBoundary);
    }

    [Fact]
    public void ResumeWithPersistedObservation_PreviouslyAboveAnchorBecameEmpty_BlocksAtAdmission()
    {
        var persisted = Resume(Anchor, 4001, 5010, 1010);
        var request = Request(Observed(null, null, 0), initialSequence: null, resume: persisted);
        AssertBlocked(MlogBoundaryAdjudicator.EvaluateBeforeFull(request),
            MlogBoundaryAdjudicator.LogPurgedPastBoundary);
    }

    [Fact]
    public void ResumeWithPersistedEmptyObservation_JumpingAboveAnchor_BlocksAsCoverageUnproven()
    {
        var persisted = Resume(Anchor, null, null, 0);
        Assert.True(MlogCoverageObservation.From(persisted).HasPersistedObservation);
        var request = Request(Observed(5001, 5010, 10), initialSequence: null, resume: persisted);
        AssertBlocked(MlogBoundaryAdjudicator.EvaluateBeforeFull(request),
            MlogBoundaryAdjudicator.CoverageUnproven);
    }

    [Fact]
    public void ResumeWithPersistedObservation_LateLowSequenceAtRestart_BlocksLateCommit()
    {
        var persisted = Resume(Anchor, 4001, 5010, 1010);
        var request = Request(Observed(4000, 5010, 1011), initialSequence: null, resume: persisted);
        AssertBlocked(MlogBoundaryAdjudicator.EvaluateBeforeFull(request),
            MlogBoundaryAdjudicator.LateCommitBelowBoundary);
    }

    [Fact]
    public void ResumeWithPersistedObservation_LostOrUnavailableObservation_BlocksAtAdmission()
    {
        var persisted = Resume(Anchor, 4001, 5010, 1010);

        var lost = Request(Observed(null, null, null), initialSequence: null, resume: persisted);
        AssertBlocked(MlogBoundaryAdjudicator.EvaluateBeforeFull(lost),
            MlogBoundaryAdjudicator.CoverageUnproven);

        var unavailable = Request(Observed(null, null, null, rangeUnavailable: true),
            initialSequence: null, resume: persisted);
        AssertBlocked(MlogBoundaryAdjudicator.EvaluateBeforeFull(unavailable),
            MlogBoundaryAdjudicator.CoverageUnobservable);
    }

    [Fact]
    public void ResumeWithPersistedObservation_KeepsEarlierBaseline_InDecisionAndAttach()
    {
        // Persisted baseline saw 3001..5010; the later current observation already lost the
        // irrelevant 3001..3500 part but still covers 4001..5010.
        var persisted = Resume(Anchor, 3001, 5010, 2010);
        var request = Request(Observed(4001, 5010, 1010), initialSequence: null, resume: persisted);
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);

        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admitted.Verdict);
        Assert.Equal(Anchor, admitted.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.ResumedFullBoundary, admitted.Source);
        // The earlier persisted observation is kept, not replaced by the current snapshot.
        Assert.Equal(3001, admitted.AdmittedObservedMinSequence);
        Assert.Equal(5010, admitted.AdmittedObservedMaxSequence);
        Assert.Equal(2010, admitted.AdmittedObservedRowCount);

        var attached = MlogBoundaryAdjudicator.AttachAdmittedObservation(
            new SyncWatermark(null, Anchor, AdmittedAt), admitted);
        Assert.Equal(3001, attached.ObservedMinSequence);
        Assert.Equal(5010, attached.ObservedMaxSequence);
        Assert.Equal(2010, attached.ObservedRowCount);

        // Cleanup to 3501..5010 is still irrelevant; losing 4001.. is blocked.
        var cleaned = MlogBoundaryAdjudicator.RevalidateBeforeCommit(
            admitted, Fresh(request, Observed(3501, 5010, 1510)), Anchor);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, cleaned.Verdict);

        AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(
                admitted, Fresh(request, Observed(5001, 5010, 10)), Anchor),
            MlogBoundaryAdjudicator.LogPurgedPastBoundary);
    }

    [Fact]
    public void ResumeWithPersistedObservation_IndependentSafeStartBelowAnchor_OverridesComparison()
    {
        var persisted = Resume(Anchor, 4001, 5010, 1010);
        var independent = Observed(5001, 5010, 10, safeStart: Anchor);
        var request = Request(independent, initialSequence: null, resume: persisted);

        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admitted.Verdict);
        Assert.Equal(Anchor, admitted.StartSequence);

        var rechecked = MlogBoundaryAdjudicator.RevalidateBeforeCommit(
            admitted, Fresh(request, Observed(5001, 5010, 10, safeStart: Anchor)), Anchor);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, rechecked.Verdict);
        Assert.Equal(Anchor, rechecked.WatermarkSequence);
    }

    [Fact]
    public void LegacyResumeWithoutPersistedObservation_HighCurrentMin_BlocksResumeCoverageUnproven()
    {
        // Old-format open boundary: only LastSequence=4000, no Observed* fields.
        var legacy = Resume(Anchor);
        var high = Request(Observed(5001, 5010, 10), initialSequence: null, resume: legacy);
        AssertBlocked(MlogBoundaryAdjudicator.EvaluateBeforeFull(high),
            MlogBoundaryAdjudicator.ResumeCoverageUnproven);

        // Even full-only opt-in must not turn an old resume into a new baseline.
        AssertBlocked(MlogBoundaryAdjudicator.EvaluateBeforeFull(high with { AllowFullOnlyIncrementalUnready = true }),
            MlogBoundaryAdjudicator.ResumeCoverageUnproven);

        // Positive control: the current range still covers anchor + 1, so the legacy resume holds.
        var covering = Request(Observed(4001, 5010, 1010), initialSequence: null, resume: legacy);
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(covering);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admitted.Verdict);
        Assert.Equal(Anchor, admitted.StartSequence);
        Assert.Equal(MlogBoundaryStartSource.ResumedFullBoundary, admitted.Source);
        // The admission observation becomes this run's baseline; a later prefix loss still blocks.
        Assert.Equal(4001, admitted.AdmittedObservedMinSequence);

        AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(
                admitted, Fresh(covering, Observed(5001, 5010, 10)), Anchor),
            MlogBoundaryAdjudicator.LogPurgedPastBoundary);
    }

    [Fact]
    public void LegacyResumeWithoutPersistedObservation_UnavailableOrOldStaticHigh_BlocksAppropriately()
    {
        var legacy = Resume(Anchor);

        var unavailable = Request(Observed(null, null, null, rangeUnavailable: true),
            initialSequence: null, resume: legacy);
        AssertBlocked(MlogBoundaryAdjudicator.EvaluateBeforeFull(unavailable),
            MlogBoundaryAdjudicator.CoverageUnobservable);

        // An independent safe start <= anchor covers the suffix despite the high static MIN.
        var independent = Request(Observed(5001, 5010, 10, safeStart: Anchor),
            initialSequence: null, resume: legacy);
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(independent);
        Assert.Equal(MlogBoundaryVerdict.ProvenReady, admitted.Verdict);
        Assert.Equal(Anchor, admitted.StartSequence);
    }

    [Fact]
    public void PersistedObservation_RoundTripsThroughWatermarkJson_AndStripOmitsFields()
    {
        var persisted = Resume(Anchor, 4001, 5010, 1010);
        var json = JsonSerializer.Serialize(persisted);
        Assert.Contains("ObservedMinSequence", json);
        Assert.Contains("\"ObservedMinSequence\":4001", json);
        Assert.Contains("\"ObservedMaxSequence\":5010", json);
        Assert.Contains("\"ObservedRowCount\":1010", json);

        var back = JsonSerializer.Deserialize<SyncWatermark>(json);
        Assert.Equal(persisted, back);

        var stripped = MlogBoundaryAdjudicator.StripRunObservation(persisted);
        var strippedJson = JsonSerializer.Serialize(stripped);
        Assert.DoesNotContain("ObservedMinSequence", strippedJson);
        Assert.DoesNotContain("ObservedMaxSequence", strippedJson);
        Assert.DoesNotContain("ObservedRowCount", strippedJson);
        Assert.Equal(Anchor, stripped.LastSequence);
    }
}
