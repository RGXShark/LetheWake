using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W0 R3/R4-07 independent regression suite: a self-contained port of the nine R2 counterexamples from
/// artifacts/w0-review-r2/probe/Independent.cs (all preserved unchanged) plus the five R3 counterexamples
/// from artifacts/w0-review-r3/probe/Independent.cs. These tests read the real configs/lethewake.sample.json
/// and samples/plugins/lethewake.v2.json, derive identities and trusted targets with TablePlan.Create /
/// BatchEvidenceTarget.FromConfig, and use only the frozen contracts and the shared in-memory test doubles.
/// They deliberately do not call any private helper of BatchEvidenceCommitTests. See
/// artifacts/w0-r3/07/mapping.md and artifacts/w0-r4/07/mapping.md for the item-by-item equivalence maps.
/// </summary>
public sealed class W0IndependentRegressionTests
{
    private const string Label = "lw_0123456789abcdef0123456789abcdef_0123456789abcdef_4_0123456789abcdef";
    private const string Digest = "3b5acd5cefcd6e5b5a59813cc099bbe2f12112b4a43ea4fc6621689f32af9863";

    private static readonly DateTimeOffset s_at = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    private static readonly Lazy<LetheWakeConfig> s_sample = new(LoadSample);

    private static readonly BatchRange s_range = new()
    {
        Split = "split-4",
        Ordinal = 4,
        ExpectedRows = 50000,
        SourceRowEnd = 200000
    };

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task SamplePhysicalTableShouldBeAccepted(int index)
    {
        var sample = SampleAt(index);
        var expectedName = index == 0 ? "mes_work_order" : "wms_inventory_log";
        var expectedTable = index == 0 ? "ods_mes_work_order" : "ods_wms_inventory_log";

        // Normal control: the physical target table is not the pipeline's logical name. R2 conflated them.
        Assert.Equal(expectedName, sample.Identity.TableName);
        Assert.Equal(expectedTable, sample.Table.TargetTable);
        Assert.Equal(expectedTable, sample.Target.TargetTable);
        Assert.NotEqual(sample.Identity.TableName, sample.Table.TargetTable);
        Assert.Equal("ods_mfg", sample.Target.TargetDatabase);
        Assert.Equal("10.0.0.30", sample.Target.TargetInstance);
        Assert.Equal(sample.Identity.TargetKey, sample.Target.TargetKey);

        var committer = new InMemoryBatchEvidenceCommitter();
        var commit = CommitAt(sample, expectedVersion: 0, observationId: "sample-observation");
        Assert.Null(BatchEvidenceCommitRules.ValidateCommit(commit));
        Assert.True(BatchEvidenceCommitRules.MatchesExpectedTarget(sample.Target, sample.Identity, commit.Evidence));

        var result = await committer.CommitAsync(commit, default);

        Assert.True(result.Outcome == BatchEvidenceCommitOutcome.Applied,
            $"{sample.Identity.TableName} -> {sample.Table.TargetTable}: {result.Outcome} {result.ConflictCode}");
        Assert.Null(result.ConflictCode);
        Assert.Equal(1, result.Version);

        var state = await committer.ReadStateAsync(Stream(sample.Identity), default);
        Assert.NotNull(state);
        Assert.Equal(1, state!.Version);
        Assert.Equal(expectedTable, state.Evidence.TargetTable);
        Assert.Equal(sample.Target.TargetInstance, state.Evidence.TargetInstance);
        Assert.Equal(sample.Target.TargetDatabase, state.Evidence.TargetDatabase);
        Assert.Equal(BatchEvidenceStream.For(sample.Identity, Label), state.Stream);
        Assert.Single(await committer.QueryAsync(Query(sample.Identity), default));
    }

    [Fact]
    public async Task WrongPhysicalTargetMustNotApply()
    {
        var sample = SampleAt(0);
        var committer = new InMemoryBatchEvidenceCommitter();
        var valid = CommitAt(sample, expectedVersion: 0, observationId: "wrong-target");

        // The R2 counterexample: pipeline name as TargetTable plus a foreign cluster/database while the
        // original TargetKey is kept. The trusted expected target from TablePlan/config must reject it.
        var combined = valid with
        {
            Evidence = valid.Evidence with
            {
                TargetTable = sample.Identity.TableName,
                TargetInstance = "other-cluster",
                TargetDatabase = "other-db"
            }
        };

        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, BatchEvidenceCommitRules.ValidateCommit(combined));
        var rejected = await committer.CommitAsync(combined, default);

        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, rejected.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, rejected.ConflictCode);
        Assert.Equal(0, rejected.Version);
        Assert.Null(await committer.ReadStateAsync(Stream(sample.Identity), default));
        Assert.Empty(await committer.QueryAsync(Query(sample.Identity), default));
        Assert.Empty(await committer.QueryUnversionedLegacyAsync(Query(sample.Identity), default));
        Assert.Empty(committer.Snapshot());

        // Seed a valid version 1, then each single-field forgery must be rejected with all views unchanged.
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, (await committer.CommitAsync(valid, default)).Outcome);
        var stateBefore = await committer.ReadStateAsync(Stream(sample.Identity), default);
        var historyBefore = await committer.QueryAsync(Query(sample.Identity), default);
        Assert.NotNull(stateBefore);
        Assert.Single(historyBefore);

        var forgeries = new (string Field, BatchEvidence Evidence)[]
        {
            ("instance", valid.Evidence with { TargetInstance = "other-cluster" }),
            ("database", valid.Evidence with { TargetDatabase = "other-db" }),
            ("table", valid.Evidence with { TargetTable = sample.Identity.TableName }),
            ("targetKey", valid.Evidence with { TargetKey = "other-target-key" })
        };

        foreach (var (field, forgedEvidence) in forgeries)
        {
            var forged = valid with { Evidence = forgedEvidence, ExpectedVersion = 1 };
            Assert.True(
                BatchEvidenceCommitRules.ValidateCommit(forged) == BatchEvidenceCommitCodes.IdentityMismatch,
                $"{field}: {BatchEvidenceCommitRules.ValidateCommit(forged)}");

            var result = await committer.CommitAsync(forged, default);

            Assert.True(result.Outcome == BatchEvidenceCommitOutcome.Conflict, $"{field}: {result.Outcome}");
            Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, result.ConflictCode);
            Assert.Equal(1, result.Version);
            Assert.Equal(stateBefore, await committer.ReadStateAsync(Stream(sample.Identity), default));
            Assert.Equal(1, (await committer.ReadStateAsync(Stream(sample.Identity), default))!.Version);
            Assert.Equal(historyBefore, await committer.QueryAsync(Query(sample.Identity), default));
            Assert.Single(committer.Snapshot());
        }
    }

    [Fact]
    public async Task ContradictoryAppendMustBeIsolatedOrInvalidate()
    {
        var sample = SampleAt(0);
        var committer = new InMemoryBatchEvidenceCommitter();
        var first = CommitAt(sample, expectedVersion: 0, observationId: "first-observation");

        var applied = await committer.CommitAsync(first, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, applied.Outcome);
        Assert.Equal(1, applied.Version);

        var state = await committer.ReadStateAsync(Stream(sample.Identity), default);
        Assert.NotNull(state);
        var decision = DecisionAt(state!.Version).BindTo(state);

        await committer.AppendAsync(
            first.Evidence with { RemoteState = "ABORTED", TransactionId = "txn-2" }, default);

        var observations = await committer.QueryAsync(Query(sample.Identity, 1, Digest), default);
        var legacy = await committer.QueryUnversionedLegacyAsync(Query(sample.Identity, 1, Digest), default);
        var stateAfter = await committer.ReadStateAsync(Stream(sample.Identity), default);

        Assert.Equal(1, stateAfter!.Version);
        Assert.Equal(state, stateAfter);
        Assert.Single(observations);
        Assert.Equal("VISIBLE", observations[0].RemoteState);
        Assert.Single(legacy);
        Assert.Equal("ABORTED", legacy[0].RemoteState);
        Assert.Equal("txn-2", legacy[0].TransactionId);
        Assert.True(BatchEvidenceCommitRules.RequiresLegacyVerification(legacy));

        // Counterexample B's assertion, ported: a two-record adjudication input must never coexist with a
        // still-current decision. Here the versioned input stays at one record (isolation); the legacy
        // record is discoverable only through its own query and is not silently treated as absent.
        Assert.Equal(2, observations.Count + legacy.Count);
        Assert.False(observations.Count == 2 && BatchEvidenceCommitRules.IsDecisionCurrent(decision, stateAfter));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(decision, stateAfter));
        Assert.True(BatchEvidenceCommitRules.IsDecisionCurrent(decision, stateAfter));
    }

    [Fact]
    public async Task OtherStreamDecisionMustNotPassConsumer()
    {
        var a = SampleAt(0);
        var b = SampleAt(1);
        var committer = new InMemoryBatchEvidenceCommitter();

        var firstA = await committer.CommitAsync(CommitAt(a, 0, "obs-a-1"), default);
        var firstB = await committer.CommitAsync(CommitAt(b, 0, "obs-b-1"), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, firstA.Outcome);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, firstB.Outcome);
        Assert.Equal(1, firstA.Version);
        Assert.Equal(1, firstB.Version);

        var stateA = await committer.ReadStateAsync(Stream(a.Identity), default);
        var stateB = await committer.ReadStateAsync(Stream(b.Identity), default);
        Assert.NotNull(stateA);
        Assert.NotNull(stateB);
        Assert.Equal(1, stateA!.Version);
        Assert.Equal(1, stateB!.Version);
        Assert.NotEqual(stateA.Stream, stateB.Stream);

        var boundA = DecisionAt(stateA.Version).BindTo(stateA);

        // Control: the binding is current and authorized on its own stream and action.
        Assert.True(BatchEvidenceCommitRules.IsDecisionCurrent(boundA, stateA));
        Assert.True(BatchEvidenceCommitRules.IsDecisionAuthorized(
            boundA, stateA.Stream, stateA, RecoveryNextAction.CommitProgress));
        // The shared version number 1 does not make the bound decision usable for stream B.
        Assert.False(BatchEvidenceCommitRules.IsDecisionAuthorized(
            boundA, stateB.Stream, stateB, RecoveryNextAction.CommitProgress));

        var rejected = await CommitWithDecisionAsync(
            committer, b, Evidence(b.Identity, b.Target, attempt: 2), boundA,
            RecoveryNextAction.CommitProgress, "obs-b-2", default);

        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, rejected.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.DecisionStaleOrMismatched, rejected.ConflictCode);
        Assert.Equal(1, rejected.Version);
        Assert.Equal(stateB, await committer.ReadStateAsync(Stream(b.Identity), default));
        Assert.Single(await committer.QueryAsync(Query(b.Identity), default));

        // Control: the very same bound decision still works on its own stream.
        var accepted = await CommitWithDecisionAsync(
            committer, a, Evidence(a.Identity, a.Target, attempt: 2), boundA,
            RecoveryNextAction.CommitProgress, "obs-a-2", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, accepted.Outcome);
        Assert.Equal(2, accepted.Version);
    }

    [Fact]
    public async Task MissingStateMustNotApproveExistingDecision()
    {
        var sample = SampleAt(0);
        var committer = new InMemoryBatchEvidenceCommitter();
        var stream = Stream(sample.Identity);

        // An "existing" bound decision at version 77 whose committed state is now missing (empty stream).
        var phantomState = new BatchEvidenceCommittedState
        {
            Stream = stream,
            Version = 77,
            Evidence = Evidence(sample.Identity, sample.Target),
            Batch = Batch(),
            CommittedAtUtc = s_at
        };
        var existingDecision = DecisionAt(77).BindTo(phantomState);
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(existingDecision, phantomState));
        Assert.False(RecoveryDecisionBindingRules.IsInitialRegistrationAllowed(phantomState));

        var candidate = Evidence(sample.Identity, sample.Target);
        var rejected = await CommitWithDecisionAsync(
            committer, sample, candidate, existingDecision, RecoveryNextAction.CommitProgress,
            "obs-missing-state", default);

        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, rejected.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.DecisionStaleOrMismatched, rejected.ConflictCode);
        Assert.Equal(0, rejected.Version);
        Assert.Null(await committer.ReadStateAsync(stream, default));
        Assert.Empty(await committer.QueryAsync(Query(sample.Identity), default));
        Assert.Empty(committer.Snapshot());

        // Normal control: the same empty stream still allows a decision-less first registration.
        Assert.True(RecoveryDecisionBindingRules.IsInitialRegistrationAllowed(null));
        var first = await RegisterInitialObservationAsync(
            committer, sample, candidate, "obs-first-registration", default);

        Assert.Equal(BatchEvidenceCommitOutcome.Applied, first.Outcome);
        Assert.Equal(1, first.Version);
        Assert.Equal(1, (await committer.ReadStateAsync(stream, default))!.Version);
        Assert.Single(await committer.QueryAsync(Query(sample.Identity), default));
    }

    [Fact]
    public async Task TwoDistinctObservationsAtSameStageNeedDistinctKeys()
    {
        var sample = SampleAt(0);
        var committer = new InMemoryBatchEvidenceCommitter();

        var committed = Evidence(sample.Identity, sample.Target) with { RemoteState = "COMMITTED", Rows = null };
        var visible = Evidence(sample.Identity, sample.Target);
        Assert.Equal(1, committed.Attempt);
        Assert.Equal(1, visible.Attempt);
        Assert.Equal(BatchEvidenceStage.Observed, committed.Stage);
        Assert.Equal(BatchEvidenceStage.Observed, visible.Stage);
        Assert.NotEqual(committed, visible);

        var committedKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(Label, 1, "obs-committed");
        var visibleKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(Label, 1, "obs-visible");
        Assert.NotEqual(committedKey, visibleKey);
        Assert.Equal(committedKey, BatchEvidenceCommitRules.CreateObservationIdempotencyKey(Label, 1, "obs-committed"));

        var first = await RegisterInitialObservationAsync(
            committer, sample, committed, "obs-committed", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, first.Outcome);
        Assert.Equal(1, first.Version);

        var state = await committer.ReadStateAsync(Stream(sample.Identity), default);
        Assert.NotNull(state);
        var decision = DecisionAt(state!.Version).BindTo(state);

        var second = await CommitWithDecisionAsync(
            committer, sample, visible, decision, RecoveryNextAction.CommitProgress, "obs-visible", default);

        Assert.True(second.Outcome == BatchEvidenceCommitOutcome.Applied,
            $"COMMITTED to VISIBLE: {second.Outcome} {second.ConflictCode}");
        Assert.Equal(2, second.Version);

        var stateAfter = await committer.ReadStateAsync(Stream(sample.Identity), default);
        Assert.Equal(2, stateAfter!.Version);
        Assert.Equal(visible, stateAfter.Evidence);
        Assert.Equal(2, (await committer.QueryAsync(Query(sample.Identity, 1, Digest), default)).Count);

        // Same logical observation replayed verbatim: Duplicate with the original version; no new write.
        var replayFirst = await committer.CommitAsync(CommitAt(sample, 0, "obs-committed", committed), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Duplicate, replayFirst.Outcome);
        Assert.Equal(1, replayFirst.Version);
        var replaySecond = await committer.CommitAsync(CommitAt(sample, 1, "obs-visible", visible), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Duplicate, replaySecond.Outcome);
        Assert.Equal(2, replaySecond.Version);
        Assert.Equal(2, (await committer.ReadStateAsync(Stream(sample.Identity), default))!.Version);
        Assert.Equal(2, (await committer.QueryAsync(Query(sample.Identity), default)).Count);

        // Tampering with the content of a replayed key is still an idempotency conflict.
        var tampered = CommitAt(sample, 1, "obs-visible", visible) with
        {
            Evidence = visible with { TransactionId = "txn-tampered" }
        };
        var conflict = await committer.CommitAsync(tampered, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, conflict.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.IdempotencyConflict, conflict.ConflictCode);
        Assert.Equal(2, (await committer.ReadStateAsync(Stream(sample.Identity), default))!.Version);
    }

    [Fact]
    public void MismatchedSourceDecisionCannotBeDdlReady()
    {
        var column = MappingDecisionResolutionFixtures.Number("A", 15, 0);
        var schema = MappingDecisionResolutionFixtures.Schema(column);
        var row = StubMappingDecisionResolver.Demo().Resolve(schema, null, default).Columns.Single();
        Assert.NotNull(row.Decision);

        var bad = row with { Decision = row.Decision! with { SourceColumn = "B" } };
        var report = new MappingResolutionReport { Columns = [bad] };

        Assert.False(MappingResolutionRules.IsDdlReady(report));
        Assert.False(MappingResolutionRules.IsDdlReady(schema, report));

        var single = Assert.Throws<InvalidOperationException>(() => MappingResolutionRules.RequireDdlDecisions(report));
        Assert.Contains(MappingResolutionCodes.NotDecided, single.Message);
        var schemaChecked = Assert.Throws<InvalidOperationException>(
            () => MappingResolutionRules.RequireDdlDecisions(schema, report));
        Assert.Contains(MappingResolutionCodes.NotDecided, schemaChecked.Message);

        // Normal control: the untouched row is DDL-ready through both entry points.
        var good = new MappingResolutionReport { Columns = [row] };
        Assert.True(MappingResolutionRules.IsDdlReady(good));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, good));
        Assert.Equal(row.Decision, Assert.Single(MappingResolutionRules.RequireDdlDecisions(good)));
        Assert.Equal(row.Decision, Assert.Single(MappingResolutionRules.RequireDdlDecisions(schema, good)));
    }

    [Fact]
    public void MissingStatusMustNotDecideOnItsOwn()
    {
        var column = MappingDecisionResolutionFixtures.Number("A", 15, 0);
        var schema = MappingDecisionResolutionFixtures.Schema(column);
        var row = StubMappingDecisionResolver.Demo().Resolve(schema, null, default).Columns.Single();
        Assert.NotNull(row.Decision);

        // Omitting Status must not fall back to the old enum default (Decided).
        var missing = new MappingResolution { Column = column, Decision = row.Decision };
        Assert.Null(missing.Status);
        var report = new MappingResolutionReport { Columns = [missing] };

        Assert.False(MappingResolutionRules.IsDdlReady(report));
        Assert.False(MappingResolutionRules.IsDdlReady(schema, report));
        Assert.Throws<InvalidOperationException>(() => MappingResolutionRules.RequireDdlDecisions(report));
        Assert.Throws<InvalidOperationException>(() => MappingResolutionRules.RequireDdlDecisions(schema, report));

        // Normal control: an explicit Decided status is accepted through both entry points.
        var decided = new MappingResolution
        {
            Column = column, Decision = row.Decision, Status = MappingResolutionStatus.Decided
        };
        var good = new MappingResolutionReport { Columns = [decided] };
        Assert.True(MappingResolutionRules.IsDdlReady(good));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, good));
        Assert.Equal(row.Decision, Assert.Single(MappingResolutionRules.RequireDdlDecisions(good)));
        Assert.Equal(row.Decision, Assert.Single(MappingResolutionRules.RequireDdlDecisions(schema, good)));
    }

    // ----- W0 R4-07: five new R3 counterexamples (A..E), self-contained and independent of the shared helpers -----

    [Fact]
    public async Task R3_A_ExplicitBanOnWatermarkMustWin()
    {
        var sample = SampleAt(0);
        var allKnown = RecoveryProhibition.Resend | RecoveryProhibition.AdvanceWatermark |
                       RecoveryProhibition.AcknowledgeSourceLog | RecoveryProhibition.PurgeSourceLog |
                       RecoveryProhibition.RefreshDownstream | RecoveryProhibition.ReplaceTargetPartition |
                       RecoveryProhibition.DeleteEvidence | RecoveryProhibition.ForceSuccess;
        var unknownBit = (RecoveryProhibition)(1 << 8);

        // No-prohibition control: CommitProgress is authorized and consumes v1 -> v2.
        var control = new InMemoryBatchEvidenceCommitter();
        var controlFirst = await control.CommitAsync(CommitAt(sample, 0, "obs-ban-control-1"), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, controlFirst.Outcome);
        var controlState = await control.ReadStateAsync(Stream(sample.Identity), default);
        Assert.NotNull(controlState);
        Assert.Equal(1, controlState!.Version);
        var controlBound = DecisionAt(controlState.Version).BindTo(controlState);
        Assert.True(BatchEvidenceCommitRules.IsDecisionAuthorized(
            controlBound, controlState.Stream, controlState, RecoveryNextAction.CommitProgress));
        var controlNext = await CommitWithDecisionAsync(
            control, sample, Evidence(sample.Identity, sample.Target, attempt: 2), controlBound,
            RecoveryNextAction.CommitProgress, "obs-ban-control-2", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, controlNext.Outcome);
        Assert.Equal(2, controlNext.Version);

        // Explicit AdvanceWatermark prohibition must win over CommitProgress: the decision is still
        // current, but it does not authorize the action, and the consumer commits nothing.
        var committer = new InMemoryBatchEvidenceCommitter();
        var seeded = await committer.CommitAsync(CommitAt(sample, 0, "obs-ban-seed"), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, seeded.Outcome);
        var state = await committer.ReadStateAsync(Stream(sample.Identity), default);
        Assert.NotNull(state);
        Assert.Equal(1, state!.Version);
        var banned = DecisionAt(state.Version) with { Prohibitions = RecoveryProhibition.AdvanceWatermark };
        var bound = banned.BindTo(state);
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, state));
        Assert.False(BatchEvidenceCommitRules.IsDecisionAuthorized(
            bound, state.Stream, state, RecoveryNextAction.CommitProgress));

        // The action/prohibition matrix: explicit prohibition wins, unknown bits are conservative, and
        // known write/resend prohibitions are not a blanket ban on read-only actions.
        Assert.False(RecoveryDecisionBindingRules.HasUnknownProhibitions(allKnown));
        Assert.True(RecoveryDecisionBindingRules.HasUnknownProhibitions(unknownBit));
        Assert.True(RecoveryDecisionBindingRules.HasUnknownProhibitions(RecoveryProhibition.Resend | unknownBit));
        Assert.True(RecoveryDecisionBindingRules.IsActionProhibited(
            RecoveryNextAction.CommitProgress, RecoveryProhibition.AdvanceWatermark));
        Assert.True(RecoveryDecisionBindingRules.IsActionProhibited(
            RecoveryNextAction.CommitProgress, RecoveryProhibition.ForceSuccess));
        Assert.False(RecoveryDecisionBindingRules.IsActionProhibited(
            RecoveryNextAction.CommitProgress, RecoveryProhibition.Resend));
        Assert.True(RecoveryDecisionBindingRules.IsActionProhibited(
            RecoveryNextAction.SendOriginal, RecoveryProhibition.Resend));
        Assert.False(RecoveryDecisionBindingRules.IsActionProhibited(
            RecoveryNextAction.SendOriginal, RecoveryProhibition.AdvanceWatermark));
        Assert.False(RecoveryDecisionBindingRules.IsActionProhibited(RecoveryNextAction.Recheck, allKnown));
        Assert.False(RecoveryDecisionBindingRules.IsActionProhibited(RecoveryNextAction.Wait, allKnown));
        Assert.False(RecoveryDecisionBindingRules.IsActionProhibited(RecoveryNextAction.Recover, allKnown));

        // Directly constructed binding (never produced by BindTo): the same authorization gate applies.
        var directBound = new BoundRecoveryDecision
        {
            Stream = state.Stream,
            EvidenceVersion = state.Version,
            Decision = banned
        };
        Assert.False(BatchEvidenceCommitRules.IsDecisionAuthorized(
            directBound, state.Stream, state, RecoveryNextAction.CommitProgress));

        // The same contradictory payload stays rejected after a JSON round trip.
        var jsonOptions = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };
        var serialized = System.Text.Json.JsonSerializer.Serialize(banned, jsonOptions);
        var deserialized = System.Text.Json.JsonSerializer.Deserialize<RecoveryDecision>(serialized, jsonOptions);
        Assert.NotNull(deserialized);
        Assert.Equal(RecoveryProhibition.AdvanceWatermark, deserialized!.Prohibitions);
        Assert.False(BatchEvidenceCommitRules.IsDecisionAuthorized(
            deserialized.BindTo(state), state.Stream, state, RecoveryNextAction.CommitProgress));

        var stateBefore = state;
        var historyBefore = await committer.QueryAsync(Query(sample.Identity), default);
        var rejected = await CommitWithDecisionAsync(
            committer, sample, Evidence(sample.Identity, sample.Target, attempt: 2), bound,
            RecoveryNextAction.CommitProgress, "obs-ban-rejected", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, rejected.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.DecisionStaleOrMismatched, rejected.ConflictCode);
        Assert.Equal(1, rejected.Version);
        Assert.Equal(stateBefore, await committer.ReadStateAsync(Stream(sample.Identity), default));
        Assert.Equal(historyBefore, await committer.QueryAsync(Query(sample.Identity), default));
        Assert.Single(await committer.QueryAsync(Query(sample.Identity), default));
        Assert.Single(committer.Snapshot());

        // SendOriginal is the send action: a Resend prohibition rejects it; no prohibition is the control.
        var sendControl = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.SendOriginal,
            ReasonCode = "never_sent",
            EvidenceVersion = state.Version
        };
        Assert.True(BatchEvidenceCommitRules.IsDecisionAuthorized(
            sendControl.BindTo(state), state.Stream, state, RecoveryNextAction.SendOriginal));
        var resendBanned = sendControl with { Prohibitions = RecoveryProhibition.Resend };
        var resendBound = resendBanned.BindTo(state);
        Assert.False(BatchEvidenceCommitRules.IsDecisionAuthorized(
            resendBound, state.Stream, state, RecoveryNextAction.SendOriginal));
        Assert.True(BatchEvidenceCommitRules.IsDecisionAuthorized(
            (sendControl with { Prohibitions = RecoveryProhibition.AdvanceWatermark }).BindTo(state),
            state.Stream, state, RecoveryNextAction.SendOriginal));
        Assert.True(BatchEvidenceCommitRules.IsDecisionAuthorized(
            (DecisionAt(state.Version) with { Prohibitions = RecoveryProhibition.Resend }).BindTo(state),
            state.Stream, state, RecoveryNextAction.CommitProgress));
        var resendRejected = await CommitWithDecisionAsync(
            committer, sample, Evidence(sample.Identity, sample.Target, attempt: 2), resendBound,
            RecoveryNextAction.SendOriginal, "obs-resend-rejected", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, resendRejected.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.DecisionStaleOrMismatched, resendRejected.ConflictCode);
        Assert.Equal(1, resendRejected.Version);
        Assert.Single(committer.Snapshot());

        // Recheck is read-only: every known prohibition flag still permits it.
        var recheck = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.Recheck,
            ReasonCode = "dispatch_unknown",
            EvidenceVersion = state.Version,
            Prohibitions = allKnown
        };
        Assert.True(BatchEvidenceCommitRules.IsDecisionAuthorized(
            recheck.BindTo(state), state.Stream, state, RecoveryNextAction.Recheck));

        // An unknown prohibition bit is never permission: reject it conservatively for every action,
        // including Recheck, while the binding itself stays current.
        foreach (var action in new[]
                 {
                     RecoveryNextAction.Recheck, RecoveryNextAction.Wait, RecoveryNextAction.SendOriginal,
                     RecoveryNextAction.CommitProgress, RecoveryNextAction.ManualReview, RecoveryNextAction.Recover
                 })
        {
            Assert.True(RecoveryDecisionBindingRules.IsActionProhibited(action, unknownBit), action.ToString());
            var unknownDecision = new RecoveryDecision
            {
                NextAction = action,
                ReasonCode = "probe_unknown_prohibition",
                EvidenceVersion = state.Version,
                Prohibitions = unknownBit
            };
            var unknownBound = unknownDecision.BindTo(state);
            Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(unknownBound, state));
            Assert.False(BatchEvidenceCommitRules.IsDecisionAuthorized(
                unknownBound, state.Stream, state, action), action.ToString());
        }
    }

    [Fact]
    public void R3_B_UnconfirmedLossyMappingMustNotPassDdlGate()
    {
        var column = MappingDecisionResolutionFixtures.Number("A", 15, 0);
        var schema = MappingDecisionResolutionFixtures.Schema(column);
        var report = StubMappingDecisionResolver.Demo().Resolve(schema, null, default);
        var row = report.Columns.Single();
        var decision = row.Decision;
        Assert.NotNull(decision);
        Assert.False(decision!.IsLossy);

        // The original schema and Column are kept; only the Decision is changed to an unconfirmed
        // lossy mapping (or a contradictory confirmation combination).
        var badDecisions = new (string Name, MappingDecision Decision, string Code)[]
        {
            ("lossy NativeMetadata without confirmation",
                decision with { IsLossy = true, RuleSource = MappingRuleSource.NativeMetadata, ConfirmationReason = null },
                MappingResolutionCodes.ConfirmationRequired),
            ("lossy ExplicitConfig without confirmation",
                decision with { IsLossy = true, RuleSource = MappingRuleSource.ExplicitConfig, ConfirmationReason = null },
                MappingResolutionCodes.ConfirmationRequired),
            ("lossy ProviderRule without confirmation",
                decision with { IsLossy = true, RuleSource = MappingRuleSource.ProviderRule, ConfirmationReason = null },
                MappingResolutionCodes.ConfirmationRequired),
            ("lossy Confirmed without a reason",
                decision with { IsLossy = true, RuleSource = MappingRuleSource.Confirmed, ConfirmationReason = null },
                MappingResolutionCodes.ConfirmationRequired),
            ("lossy Confirmed with a blank reason",
                decision with { IsLossy = true, RuleSource = MappingRuleSource.Confirmed, ConfirmationReason = "   " },
                MappingResolutionCodes.InvalidDecision),
            ("lossy NonConfirmed with a confirmation reason",
                decision with { IsLossy = true, RuleSource = MappingRuleSource.NativeMetadata, ConfirmationReason = "operator_confirmed" },
                MappingResolutionCodes.InvalidDecision),
            ("lossless Confirmed without a reason",
                decision with { RuleSource = MappingRuleSource.Confirmed, ConfirmationReason = null },
                MappingResolutionCodes.ConfirmationRequired),
            ("lossless NonConfirmed with a confirmation reason",
                decision with { RuleSource = MappingRuleSource.NativeMetadata, ConfirmationReason = "operator_confirmed" },
                MappingResolutionCodes.InvalidDecision)
        };

        foreach (var (name, badDecision, code) in badDecisions)
        {
            var changed = report with { Columns = [row with { Decision = badDecision }] };
            Assert.False(MappingResolutionRules.IsDdlReady(changed), name);
            Assert.False(MappingResolutionRules.IsDdlReady(schema, changed), name);
            var single = Assert.Throws<InvalidOperationException>(
                () => MappingResolutionRules.RequireDdlDecisions(changed));
            var schemaChecked = Assert.Throws<InvalidOperationException>(
                () => MappingResolutionRules.RequireDdlDecisions(schema, changed));
            Assert.Contains(MappingResolutionCodes.NotDecided, single.Message);
            Assert.Contains(MappingResolutionCodes.NotDecided, schemaChecked.Message);
            Assert.Contains(code, single.Message);
            Assert.Contains(code, schemaChecked.Message);
        }

        // Positive control: the untouched lossless mapping is DDL-ready through both entry points.
        Assert.True(MappingResolutionRules.IsDdlReady(report));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        Assert.Equal(decision, Assert.Single(MappingResolutionRules.RequireDdlDecisions(report)));
        Assert.Equal(decision, Assert.Single(MappingResolutionRules.RequireDdlDecisions(schema, report)));

        // Positive control: a lossy mapping with explicit Confirmed source and reason is admissible.
        var confirmed = decision with
        {
            IsLossy = true,
            RuleSource = MappingRuleSource.Confirmed,
            ConfirmationReason = "operator_confirmed"
        };
        var confirmedReport = report with { Columns = [row with { Decision = confirmed }] };
        Assert.True(MappingResolutionRules.IsDdlReady(confirmedReport));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, confirmedReport));
        Assert.Equal(confirmed, Assert.Single(MappingResolutionRules.RequireDdlDecisions(confirmedReport)));
        Assert.Equal(confirmed, Assert.Single(MappingResolutionRules.RequireDdlDecisions(schema, confirmedReport)));

        // Positive control: a lossless Confirmed decision with a non-blank reason is also admissible.
        var confirmedLossless = decision with
        {
            RuleSource = MappingRuleSource.Confirmed,
            ConfirmationReason = "operator_confirmed"
        };
        var confirmedLosslessReport = report with { Columns = [row with { Decision = confirmedLossless }] };
        Assert.True(MappingResolutionRules.IsDdlReady(confirmedLosslessReport));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, confirmedLosslessReport));
    }

    [Fact]
    public void R3_C_DecisionSourcePrecisionAndScaleMustMatchColumn()
    {
        var column = MappingDecisionResolutionFixtures.Number("A", 15, 0);
        var schema = MappingDecisionResolutionFixtures.Schema(column);
        var report = StubMappingDecisionResolver.Demo().Resolve(schema, null, default);
        var row = report.Columns.Single();
        var decision = row.Decision!;
        Assert.False(decision.IsLossy);

        // Keep the report and original schema in agreement; only the Decision source metadata is wrong.
        var bad = new (string Name, ColumnSchema Column, MappingDecision Decision, string Detail)[]
        {
            ("Decision (9,4) vs Column (15,0)", column, decision with { Precision = 9, Scale = 4 },
                "Decision.Precision (9) does not match column Precision (15)"),
            ("only Precision 9 vs Column 15", column, decision with { Precision = 9 },
                "Decision.Precision (9) does not match column Precision (15)"),
            ("only Scale 4 vs Column 0", column, decision with { Scale = 4 },
                "Decision.Scale (4) does not match column Scale (0)"),
            ("Decision (null,0) vs Column (15,0)", column, decision with { Precision = null },
                "Decision.Precision (null) does not match column Precision (15)"),
            ("Decision (15,null) vs Column (15,0)", column, decision with { Scale = null },
                "Decision.Scale (null) does not match column Scale (0)"),
            ("Decision (0,0) vs Column (null,0)",
                MappingDecisionResolutionFixtures.Number("A", null, 0), decision with { Precision = 0, Scale = 0 },
                "Decision.Precision (0) does not match column Precision (null)"),
            ("Decision (null,0) vs Column (0,0)",
                MappingDecisionResolutionFixtures.Number("A", 0, 0), decision with { Precision = null, Scale = 0 },
                "Decision.Precision (null) does not match column Precision (0)"),
            ("Decision (15,0) vs Column (15,null)",
                MappingDecisionResolutionFixtures.Number("A", 15, null), decision with { Precision = 15, Scale = 0 },
                "Decision.Scale (0) does not match column Scale (null)")
        };

        foreach (var (name, badColumn, badDecision, detail) in bad)
        {
            var badSchema = MappingDecisionResolutionFixtures.Schema(badColumn);
            var badReport = DdlReport(badColumn, badDecision, badSchema.Fingerprint);
            Assert.False(MappingResolutionRules.IsDdlReady(badReport), name);
            Assert.False(MappingResolutionRules.IsDdlReady(badSchema, badReport), name);
            var single = Assert.Throws<InvalidOperationException>(
                () => MappingResolutionRules.RequireDdlDecisions(badReport));
            var schemaChecked = Assert.Throws<InvalidOperationException>(
                () => MappingResolutionRules.RequireDdlDecisions(badSchema, badReport));
            Assert.Contains(MappingResolutionCodes.NotDecided, single.Message);
            Assert.Contains("mapping_invalid_decision", single.Message);
            Assert.Contains(detail, single.Message);
            Assert.Contains(detail, schemaChecked.Message);
        }

        // Positive control: the unchanged NUMBER(15,0) pair is DDL-ready through both entry points.
        Assert.True(MappingResolutionRules.IsDdlReady(report));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        Assert.Equal(decision, Assert.Single(MappingResolutionRules.RequireDdlDecisions(report)));
        Assert.Equal(decision, Assert.Single(MappingResolutionRules.RequireDdlDecisions(schema, report)));
    }

    [Fact]
    public async Task R3_D_SwappedTablePairMustBeRejected()
    {
        var config = s_sample.Value;
        Assert.True(config.Tables.Count >= 2);
        var sample0 = SampleAt(0);
        var sample1 = SampleAt(1);
        Assert.Equal("mes_work_order", sample0.Identity.TableName);
        Assert.Equal("wms_inventory_log", sample1.Identity.TableName);
        Assert.Equal("ods_wms_inventory_log", sample1.Target.TargetTable);
        Assert.True(BatchEvidenceCommitRules.IsExpectedTargetValid(sample1.Target));

        // The factory must refuse both cross-wired identity/table pairs instead of minting a target key
        // from one pipeline and a physical table from another.
        var forward = Record.Exception(() =>
            BatchEvidenceTarget.FromConfig(sample0.Identity, config, sample1.Table));
        var reverse = Record.Exception(() =>
            BatchEvidenceTarget.FromConfig(sample1.Identity, config, sample0.Table));
        Assert.NotNull(forward);
        Assert.NotNull(reverse);
        Assert.IsAssignableFrom<ArgumentException>(forward);
        Assert.IsAssignableFrom<ArgumentException>(reverse);
        Assert.Contains("table_name_mismatch", forward!.Message);
        Assert.Contains("table_name_mismatch", reverse!.Message);

        // Bypassing the factory: pair table 0's identity/evidence with table 1's otherwise-valid
        // config-derived target; the commit validator must reject the mismatch and leave no state.
        var bypassCommit = CommitAt(sample0, 0, "obs-swap-bypass") with
        {
            ExpectedTarget = sample1.Target
        };
        Assert.Equal(
            BatchEvidenceCommitCodes.IdentityMismatch,
            BatchEvidenceCommitRules.ValidateCommit(bypassCommit));
        var committer = new InMemoryBatchEvidenceCommitter();
        var rejected = await committer.CommitAsync(bypassCommit, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, rejected.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, rejected.ConflictCode);
        Assert.Equal(0, rejected.Version);
        Assert.Null(await committer.ReadStateAsync(Stream(sample0.Identity), default));
        Assert.Empty(await committer.QueryAsync(Query(sample0.Identity), default));
        Assert.Empty(await committer.QueryUnversionedLegacyAsync(Query(sample0.Identity), default));
        Assert.Empty(committer.Snapshot());

        // Positive controls: each correctly paired identity/table still commits v1.
        var committer0 = new InMemoryBatchEvidenceCommitter();
        var applied0 = await committer0.CommitAsync(CommitAt(sample0, 0, "obs-swap-control-0"), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, applied0.Outcome);
        Assert.Equal(1, applied0.Version);
        var committer1 = new InMemoryBatchEvidenceCommitter();
        var applied1 = await committer1.CommitAsync(CommitAt(sample1, 0, "obs-swap-control-1"), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, applied1.Outcome);
        Assert.Equal(1, applied1.Version);
    }

    [Fact]
    public async Task R3_E_DemoLedgerPluginTargetShouldBeAcceptedAndIsolated()
    {
        // Read the real samples/plugins/lethewake.v2.json: example.audit.ledger with Directory "./output".
        var config = LoadPluginDemo();
        var table = Assert.Single(config.Tables);
        var identity = TablePlan.Create(config, table).Identity;
        var target = BatchEvidenceTarget.FromConfig(identity, config, table);
        var connection = config.Connections[table.TargetName!];
        Assert.Equal("example.audit.ledger", connection.ProviderId);
        Assert.Equal("example-output-01", connection.InstanceId);
        Assert.Equal("orders_checked", target.TargetTable);
        Assert.Equal("example-output-01", target.TargetInstance);
        Assert.Equal(string.Empty, target.TargetDatabase);
        Assert.Equal(BatchEvidenceTargetScopeKind.PluginNative, target.TargetScopeKind);
        Assert.False(string.IsNullOrWhiteSpace(target.TargetScope));
        Assert.StartsWith("plugin:example.audit.ledger:", target.TargetScope!);
        Assert.True(BatchEvidenceCommitRules.IsExpectedTargetValid(target));

        var sample = new SampleFixture(config, table, identity, target);
        var committer = new InMemoryBatchEvidenceCommitter();
        var result = await committer.CommitAsync(CommitAt(sample, 0, "obs-plugin-demo"), default);
        Assert.True(result.Outcome == BatchEvidenceCommitOutcome.Applied,
            $"example.audit.ledger target: outcome={result.Outcome} code={result.ConflictCode} db='{target.TargetDatabase}'");
        Assert.Equal(1, result.Version);
        var state = await committer.ReadStateAsync(Stream(identity), default);
        Assert.NotNull(state);
        Assert.Equal(1, state!.Version);
        Assert.Equal(string.Empty, state.Evidence.TargetDatabase);
        Assert.Equal("orders_checked", state.Evidence.TargetTable);
        Assert.Single(await committer.QueryAsync(Query(identity), default));

        // A PluginNative target must never fabricate or carry a database name, on ExpectedTarget or Evidence.
        var forgedExpected = target with { TargetDatabase = "forged_db" };
        Assert.False(BatchEvidenceCommitRules.IsExpectedTargetValid(forgedExpected));
        var forgedExpectedCommit = CommitAt(sample, 0, "obs-plugin-forged-expected-db") with
        {
            ExpectedTarget = forgedExpected,
            Evidence = Evidence(identity, target) with { TargetDatabase = "forged_db" }
        };
        Assert.Equal(BatchEvidenceCommitCodes.Invalid, BatchEvidenceCommitRules.ValidateCommit(forgedExpectedCommit));
        var forgedCommitter = new InMemoryBatchEvidenceCommitter();
        var forgedExpectedResult = await forgedCommitter.CommitAsync(forgedExpectedCommit, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, forgedExpectedResult.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.Invalid, forgedExpectedResult.ConflictCode);
        Assert.Equal(0, forgedExpectedResult.Version);
        Assert.Null(await forgedCommitter.ReadStateAsync(Stream(identity), default));
        Assert.Empty(forgedCommitter.Snapshot());

        var forgedEvidenceCommit = CommitAt(
            sample, 0, "obs-plugin-forged-evidence-db",
            Evidence(identity, target) with { TargetDatabase = "forged_db" });
        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, BatchEvidenceCommitRules.ValidateCommit(forgedEvidenceCommit));
        var forgedEvidenceResult = await forgedCommitter.CommitAsync(forgedEvidenceCommit, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, forgedEvidenceResult.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, forgedEvidenceResult.ConflictCode);
        Assert.Equal(0, forgedEvidenceResult.Version);
        Assert.Empty(forgedCommitter.Snapshot());

        // Empty means exactly empty: a blank database or missing plugin scope is invalid as well.
        Assert.False(BatchEvidenceCommitRules.IsExpectedTargetValid(target with { TargetDatabase = " " }));
        Assert.False(BatchEvidenceCommitRules.IsExpectedTargetValid(target with { TargetScope = null }));
        Assert.False(BatchEvidenceCommitRules.IsExpectedTargetValid(target with { TargetScope = " " }));

        // Doris still has to name its database: an empty database is not accepted (nor a plugin scope).
        var doris = SampleAt(0);
        Assert.Equal(BatchEvidenceTargetScopeKind.Database, doris.Target.TargetScopeKind);
        Assert.Null(doris.Target.TargetScope);
        var emptyDorisDatabase = doris.Target with { TargetDatabase = string.Empty };
        Assert.False(BatchEvidenceCommitRules.IsExpectedTargetValid(emptyDorisDatabase));
        var emptyDorisCommit = CommitAt(doris, 0, "obs-doris-empty-db") with
        {
            ExpectedTarget = emptyDorisDatabase,
            Evidence = Evidence(doris.Identity, doris.Target) with { TargetDatabase = string.Empty }
        };
        Assert.Equal(BatchEvidenceCommitCodes.Invalid, BatchEvidenceCommitRules.ValidateCommit(emptyDorisCommit));
        var emptyDorisCommitter = new InMemoryBatchEvidenceCommitter();
        var emptyDorisResult = await emptyDorisCommitter.CommitAsync(emptyDorisCommit, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, emptyDorisResult.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.Invalid, emptyDorisResult.ConflictCode);
        Assert.Empty(emptyDorisCommitter.Snapshot());

        // A different Directory changes the PluginNative TargetScope. TargetKey is frozen to instance+table,
        // so isolation comes from the MappingHash stream key and the scope-validated commit path.
        Assert.True(connection.Options.TryGetProperty("Directory", out var directoryElement));
        var directory = directoryElement.GetString() ?? string.Empty;
        Assert.False(string.IsNullOrWhiteSpace(directory));
        Assert.True(Path.IsPathFullyQualified(directory));
        var otherDirectory = directory + "-other";
        var otherOptions = System.Text.Json.JsonSerializer.SerializeToElement(new { Directory = otherDirectory });
        var otherConfig = config with
        {
            Connections = new Dictionary<string, PluginConnection>(config.Connections, StringComparer.OrdinalIgnoreCase)
            {
                [table.TargetName!] = connection with { Options = otherOptions }
            }
        };
        var otherIdentity = TablePlan.Create(otherConfig, table).Identity;
        var otherTarget = BatchEvidenceTarget.FromConfig(otherIdentity, otherConfig, table);
        Assert.Equal(BatchEvidenceTargetScopeKind.PluginNative, otherTarget.TargetScopeKind);
        Assert.Equal(string.Empty, otherTarget.TargetDatabase);
        Assert.True(BatchEvidenceCommitRules.IsExpectedTargetValid(otherTarget));
        Assert.NotEqual(target.TargetScope, otherTarget.TargetScope);
        Assert.NotEqual(identity.MappingHash, otherIdentity.MappingHash);
        Assert.Equal(identity.TargetKey, otherIdentity.TargetKey);

        var otherSample = new SampleFixture(otherConfig, table, otherIdentity, otherTarget);
        var isolated = new InMemoryBatchEvidenceCommitter();
        var appliedA = await isolated.CommitAsync(CommitAt(sample, 0, "obs-dir-a"), default);
        var appliedB = await isolated.CommitAsync(CommitAt(otherSample, 0, "obs-dir-b"), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, appliedA.Outcome);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, appliedB.Outcome);
        Assert.Equal(1, appliedA.Version);
        Assert.Equal(1, appliedB.Version);

        var stateA = await isolated.ReadStateAsync(Stream(identity), default);
        var stateB = await isolated.ReadStateAsync(Stream(otherIdentity), default);
        Assert.NotNull(stateA);
        Assert.NotNull(stateB);
        Assert.NotEqual(stateA!.Stream, stateB!.Stream);
        Assert.Equal(1, stateB.Version);
        Assert.Single(await isolated.QueryAsync(Query(identity), default));
        Assert.Single(await isolated.QueryAsync(Query(otherIdentity), default));

        // Directory A's evidence cannot be committed under directory B's identity.
        var cross = CommitAt(otherSample, 1, "obs-dir-cross", Evidence(identity, target));
        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, BatchEvidenceCommitRules.ValidateCommit(cross));
        var crossResult = await isolated.CommitAsync(cross, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, crossResult.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, crossResult.ConflictCode);
        Assert.Equal(1, crossResult.Version);
        Assert.Equal(stateB, await isolated.ReadStateAsync(Stream(otherIdentity), default));
        Assert.Single(await isolated.QueryAsync(Query(otherIdentity), default));
    }

    private static MappingResolutionReport DdlReport(ColumnSchema column, MappingDecision decision, string? fingerprint) => new()
    {
        Columns =
        [
            new MappingResolution
            {
                Column = column,
                Status = MappingResolutionStatus.Decided,
                Decision = decision
            }
        ],
        SchemaFingerprint = fingerprint
    };

    // ----- consumer boundary helpers (independent copies of the R3 call-site pattern) -----

    private static async Task<BatchEvidenceCommitResult> RegisterInitialObservationAsync(
        IBatchEvidenceCommitter committer, SampleFixture sample, BatchEvidence evidence, string observationId,
        CancellationToken ct)
    {
        var stream = BatchEvidenceStream.For(sample.Identity, evidence.Label);
        var state = await committer.ReadStateAsync(stream, ct);

        if (!RecoveryDecisionBindingRules.IsInitialRegistrationAllowed(state))
        {
            return Conflict(state?.Version ?? 0, BatchEvidenceCommitCodes.DecisionStaleOrMismatched);
        }

        var legacy = await committer.QueryUnversionedLegacyAsync(Query(sample.Identity), ct);
        if (BatchEvidenceCommitRules.RequiresLegacyVerification(legacy))
        {
            return Conflict(0, BatchEvidenceCommitCodes.LegacyEvidenceUnverified);
        }

        return await committer.CommitAsync(CommitAt(sample, state?.Version ?? 0, observationId, evidence), ct);
    }

    private static async Task<BatchEvidenceCommitResult> CommitWithDecisionAsync(
        IBatchEvidenceCommitter committer, SampleFixture sample, BatchEvidence evidence,
        BoundRecoveryDecision? boundDecision, RecoveryNextAction requiredAction, string observationId,
        CancellationToken ct)
    {
        var stream = BatchEvidenceStream.For(sample.Identity, evidence.Label);
        var state = await committer.ReadStateAsync(stream, ct);

        if (boundDecision is not null && boundDecision.Stream == stream && state is not null &&
            boundDecision.EvidenceVersion != state.Version)
        {
            return new BatchEvidenceCommitResult
            {
                Outcome = BatchEvidenceCommitOutcome.Conflict,
                Version = state.Version,
                ConflictCode = BatchEvidenceCommitCodes.VersionConflict
            };
        }

        if (!RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(boundDecision, stream, state, requiredAction))
        {
            return Conflict(state?.Version ?? 0, BatchEvidenceCommitCodes.DecisionStaleOrMismatched);
        }

        return await committer.CommitAsync(CommitAt(sample, state!.Version, observationId, evidence), ct);
    }

    private static BatchEvidenceCommitResult Conflict(long version, string conflictCode) => new()
    {
        Outcome = BatchEvidenceCommitOutcome.Conflict,
        Version = version,
        ConflictCode = conflictCode
    };

    // ----- sample / identity / target helpers (real configs/lethewake.sample.json + TablePlan.Create) -----

    private static SampleFixture SampleAt(int index)
    {
        var config = s_sample.Value;
        var table = config.Tables[index];
        var identity = TablePlan.Create(config, table).Identity;
        return new SampleFixture(
            config, table, identity, BatchEvidenceTarget.FromConfig(identity, config, table));
    }

    private static LetheWakeConfig LoadSample()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null;
             directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "configs", "lethewake.sample.json");
            if (File.Exists(path))
            {
                return ConfigDocument.Parse(File.ReadAllText(path), null);
            }
        }

        throw new InvalidOperationException(
            "Could not locate configs/lethewake.sample.json from " + AppContext.BaseDirectory);
    }

    private static LetheWakeConfig LoadPluginDemo()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null;
             directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "samples", "plugins", "lethewake.v2.json");
            if (File.Exists(path))
            {
                return ConfigDocument.Parse(File.ReadAllText(path), path);
            }
        }

        throw new InvalidOperationException(
            "Could not locate samples/plugins/lethewake.v2.json from " + AppContext.BaseDirectory);
    }

    private static BatchEvidenceStream Stream(PipelineIdentity identity) => BatchEvidenceStream.For(identity, Label);

    private static BatchEvidenceQuery Query(PipelineIdentity identity, int? attempt = null, string? digest = null) => new()
    {
        ProjectName = identity.ProjectName,
        PipelineId = identity.PipelineId,
        MappingHash = identity.MappingHash,
        TargetKey = identity.TargetKey,
        Label = Label,
        Attempt = attempt,
        Digest = digest
    };

    private static TransferBatch Batch(BatchStage stage = BatchStage.Dispatched) =>
        new(Label, "run-01", SyncMode.Full, "split-4", 4, Digest, 50000, null, null, stage)
        {
            Binding = "binding-01",
            LayoutHash = "layout-01",
            DecisionDigest = "decision-01",
            SourceRowEnd = 200000
        };

    private static BatchEvidence Evidence(PipelineIdentity identity, BatchEvidenceTarget target, int attempt = 1,
        BatchEvidenceStage stage = BatchEvidenceStage.Observed) => new()
    {
        ProjectName = identity.ProjectName,
        PipelineId = identity.PipelineId,
        MappingHash = identity.MappingHash,
        TargetKey = identity.TargetKey,
        TargetInstance = target.TargetInstance,
        TargetDatabase = target.TargetDatabase,
        TargetTable = target.TargetTable,
        Label = Label,
        Digest = Digest,
        Range = s_range,
        Attempt = attempt,
        Stage = stage,
        Source = BatchEvidenceSource.LoadStateQuery,
        ObservedAtUtc = s_at,
        RemoteState = "VISIBLE",
        TransactionId = "txn-1",
        Rows = new BatchRowCounts { LoadedRows = 50000, FilteredRows = 0 }
    };

    private static BatchEvidenceCommit CommitAt(SampleFixture sample, long expectedVersion, string observationId,
        BatchEvidence? evidence = null)
    {
        evidence ??= Evidence(sample.Identity, sample.Target);
        return new BatchEvidenceCommit
        {
            Identity = sample.Identity,
            Batch = Batch(),
            Evidence = evidence,
            ExpectedTarget = sample.Target,
            ExpectedVersion = expectedVersion,
            IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(
                evidence.Label, evidence.Attempt, observationId)
        };
    }

    private static RecoveryDecision DecisionAt(long? version) => new()
    {
        EvidenceVersion = version,
        ReasonCode = "probe",
        NextAction = RecoveryNextAction.CommitProgress
    };

    private sealed record SampleFixture(
        LetheWakeConfig Config, TableSyncConfig Table, PipelineIdentity Identity, BatchEvidenceTarget Target);
}
