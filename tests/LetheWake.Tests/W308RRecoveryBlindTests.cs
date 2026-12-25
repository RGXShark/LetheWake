using LetheWake.Contracts;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Core.Recovery;
using LetheWake.Storage.Sqlite;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W3-03 (R): F3 exact aggregation, complete stable paging, exact full-label detail, explicit
/// read-only recheck, controlled clock approval rejection, a real engine-allowed safe action, and
/// SQLite-persisted audit that survives a reopen. All fixtures are synthetic and offline.
/// </summary>
public sealed class W308RRecoveryReviewTests : IDisposable
{
    private const long ExpectedRows = 50_000;
    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string ConfigVersion = "cfg-w3rb_4k8-test";
    private static readonly DateTimeOffset s_now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w3rb_4k803-");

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

    [Fact]
    public async Task F3_FiveBatches_AggregatesThreeVerifiedAndTwoPending_ThenFourthEvidenceReaches200000_UnknownStillBlocks()
    {
        var clock = new W308RManualClock(s_now);
        var s = await SetupAsync(clock);
        var verifiedLabels = new[] { "w3rb_4k8f3__lw_verified_17d5b266e9ac19ac", "w3rb_4k8f3__lw_verified_0c0e9e9a47897e8d", "w3rb_4k8f3__lw_verified_99fefa388bc92795" };
        const string visibleMissing = "w3rb_4k8f3__lw_visible_7b8a0eb75d17581b";
        const string unknown = "w3rb_4k8f3__lw_unknown_6e5fa07d9d26b106";
        for (var i = 0; i < verifiedLabels.Length; i++)
        {
            await SeedEvidenceBatchAsync(s.Store, s.Binding, verifiedLabels[i], "VISIBLE", FullRows(),
                transactionId: $"txn-{261 + i}");
        }

        await SeedEvidenceBatchAsync(s.Store, s.Binding, visibleMissing, "VISIBLE", rows: null,
            transactionId: "txn-264");
        await SeedEvidenceBatchAsync(s.Store, s.Binding, unknown, "UNKNOWN", rows: null,
            firstError: "evt-f3-unknown-first");

        var snapshotBeforeGet = W1AEvidenceTestKit.Snapshot(Db);
        var page = await s.Service.ListAsync(s.Config, ConfigVersion, new RecoveryReviewQuery { PageSize = 20 },
            true, "op-1", default);

        // GET is strictly read-only: not even schema/audit initialization appears.
        Assert.Equal(snapshotBeforeGet, W1AEvidenceTestKit.Snapshot(Db));
        Assert.Equal(5, page.TotalBatches);
        Assert.Equal(5, page.Total);
        Assert.Equal(1, page.TotalPages);
        Assert.Equal(3, page.VerifiedCount);
        Assert.Equal(2, page.PendingCount);
        Assert.Equal(1, page.UnknownCount);
        Assert.Equal(0, page.ConflictCount);
        Assert.Equal(0, page.FailedCount);
        Assert.Equal(150_000, page.VerifiedRows);
        Assert.Equal(250_000, page.ExpectedRows);
        Assert.Equal(RecoveryBatchOutcome.VisibleCountsMissing,
            page.Items.Single(i => i.Label == visibleMissing).Outcome);
        Assert.Equal(RecoveryBatchOutcome.Unknown, page.Items.Single(i => i.Label == unknown).Outcome);
        Assert.Equal("evt-f3-unknown-first", page.Items.Single(i => i.Label == unknown).FirstErrorRef);
        var repeatedPage = await s.Service.ListAsync(s.Config, ConfigVersion,
            new RecoveryReviewQuery { PageSize = 20 }, true, "op-1", default);
        Assert.Equal(page.Items.Select(i => i.EvidenceVersion), repeatedPage.Items.Select(i => i.EvidenceVersion));
        Assert.All(page.Items, item =>
        {
            Assert.False(item.Availability.CanExecuteSafeAction);
            Assert.Empty(item.AllowedSafeActions);
            Assert.Matches("^[0-9a-f]{64}$", item.EvidenceVersion);
        });
        Assert.Equal(1, page.Items.Single(i => i.Label == unknown).EvidenceCount);

        var pendingPage = await s.Service.ListAsync(s.Config, ConfigVersion,
            new RecoveryReviewQuery { Status = "pending", PageSize = 20 }, true, "op-1", default);
        Assert.Equal(2, pendingPage.Total);
        Assert.Equal(2, pendingPage.FilteredCounts.TotalBatches);
        Assert.Equal(1, pendingPage.FilteredCounts.UnknownCount);
        var unknownPage = await s.Service.ListAsync(s.Config, ConfigVersion,
            new RecoveryReviewQuery { Status = "unknown", PageSize = 20 }, true, "op-1", default);
        Assert.Equal(1, unknownPage.Total);
        Assert.Equal(unknown, Assert.Single(unknownPage.Items).Label);

        // Append the fourth trusted row-count observation, keeping its original transaction id.
        var fourthBatch = Batch(visibleMissing);
        var fourthAnchor = Anchor(s.Binding, fourthBatch);
        await CommitAgainAsync(s.Store, s.Binding, fourthBatch,
            EvidenceFor(fourthAnchor, "VISIBLE", FullRows(), "txn-264"), expectedVersion: 1);

        var after = await s.Service.ListAsync(s.Config, ConfigVersion, new RecoveryReviewQuery { PageSize = 20 },
            true, "op-1", default);
        Assert.Equal(4, after.VerifiedCount);
        Assert.Equal(200_000, after.VerifiedRows);
        Assert.Equal(1, after.PendingCount);
        Assert.Equal(1, after.UnknownCount);
        Assert.Equal(0, after.ConflictCount);
        Assert.Equal(RecoveryBatchOutcome.Verified, after.Items.Single(i => i.Label == visibleMissing).Outcome);
        Assert.Equal(RecoveryBatchOutcome.Unknown, after.Items.Single(i => i.Label == unknown).Outcome);
        Assert.Equal(1, after.Items.Single(i => i.Label == unknown).EvidenceCount);
        Assert.All(after.Items, item => Assert.False(item.Availability.CanExecuteSafeAction));
        Assert.Equal(0, s.Sink.QueryAttempts);
        Assert.Equal(0, s.Sink.WriteAttempts);
        Assert.Equal(200_000L, after.Items.Sum(i => i.Outcome == RecoveryBatchOutcome.Verified
            ? i.ConfirmedRows : 0));
    }

    [Fact]
    public async Task TwentyFiveBatches_PageSizeSeven_CoversEveryItemOnce_WithStableTotalsAndReadOnlyGets()
    {
        var clock = new W308RManualClock(s_now);
        var s = await SetupAsync(clock);
        var labels = Enumerable.Range(1, 25).Select(i => $"w3rb_4k8page__lw_{i:00}").ToArray();
        foreach (var label in labels)
        {
            await SeedBlankBatchAsync(s.Store, s.Binding, label);
        }

        var before = W1AEvidenceTestKit.Snapshot(Db);
        var collected = new List<string>();
        var firstPageTwo = Array.Empty<string>();
        for (var pageNumber = 1; pageNumber <= 4; pageNumber++)
        {
            var page = await s.Service.ListAsync(s.Config, ConfigVersion,
                new RecoveryReviewQuery { Page = pageNumber, PageSize = 7 }, true, "op-1", default);
            Assert.Equal(25, page.Total);
            Assert.Equal(25, page.TotalBatches);
            Assert.Equal(4, page.TotalPages);
            Assert.Equal(25, page.Counts.TotalBatches);
            Assert.Equal(25, page.PendingCount);
            Assert.Equal(25, page.UnknownCount);
            var expectedCount = pageNumber < 4 ? 7 : 4;
            Assert.Equal(expectedCount, page.Items.Count);
            collected.AddRange(page.Items.Select(i => i.Label));
            if (pageNumber == 2)
            {
                firstPageTwo = page.Items.Select(i => i.Label).ToArray();
            }
        }

        Assert.Equal(labels.OrderBy(l => l, StringComparer.Ordinal).ToArray(), collected);
        Assert.Equal(25, collected.Distinct(StringComparer.Ordinal).Count());
        var repeated = await s.Service.ListAsync(s.Config, ConfigVersion,
            new RecoveryReviewQuery { Page = 2, PageSize = 7 }, true, "op-1", default);
        Assert.Equal(firstPageTwo, repeated.Items.Select(i => i.Label).ToArray());
        var oneMatch = await s.Service.ListAsync(s.Config, ConfigVersion,
            new RecoveryReviewQuery { PageSize = 100, Q = "w3rb_4k8page__lw_17" }, true, "op-1", default);
        Assert.Equal(1, oneMatch.Total);
        Assert.Equal("w3rb_4k8page__lw_17", Assert.Single(oneMatch.Items).Label);
        var noneVerified = await s.Service.ListAsync(s.Config, ConfigVersion,
            new RecoveryReviewQuery { PageSize = 100, Status = "verified" }, true, "op-1", default);
        Assert.Equal(0, noneVerified.Total);
        Assert.Equal(before, W1AEvidenceTestKit.Snapshot(Db));
        Assert.Equal(0, s.Sink.QueryAttempts);
        Assert.Equal(0, s.Sink.WriteAttempts);
    }

    [Fact]
    public async Task Detail_RequiresExactFullLabel_DistinguishesSameSuffix_AndKeepsTimelineFirstError()
    {
        var clock = new W308RManualClock(s_now);
        var s = await SetupAsync(clock);
        const string verified = "lw_alpha__shared_suffix_7f3a";
        const string unknown = "lw_beta__shared_suffix_7f3a";
        await SeedEvidenceBatchAsync(s.Store, s.Binding, verified, "VISIBLE", FullRows(), "txn-alpha");
        await SeedEvidenceBatchAsync(s.Store, s.Binding, unknown, "UNKNOWN", null, null, "evt-first-beta");

        var alpha = await s.Service.GetAsync(s.Config, ConfigVersion, verified, true, "op-1", default);
        var beta = await s.Service.GetAsync(s.Config, ConfigVersion, unknown, true, "op-1", default);
        Assert.NotNull(alpha);
        Assert.NotNull(beta);
        Assert.Equal(verified, alpha!.Label);
        Assert.Equal(RecoveryBatchOutcome.Verified, alpha.Outcome);
        Assert.Equal(unknown, beta!.Label);
        Assert.Equal(RecoveryBatchOutcome.Unknown, beta.Outcome);
        Assert.Equal("evt-first-beta", beta.FirstErrorRef);
        Assert.True(beta.Timeline.Single().IsFirstError);
        Assert.Equal("evt-first-beta", beta.Timeline.Single().FirstErrorRef);
        Assert.True(beta.Availability.CanRecheck);
        Assert.True(beta.Availability.CanPreviewReplacement);
        Assert.False(beta.Availability.CanExecuteSafeAction);
        Assert.NotEqual(alpha.EvidenceVersion, beta.EvidenceVersion);
        Assert.Matches("^[0-9a-f]{64}$", alpha.EvidenceVersion);
        Assert.Matches("^[0-9a-f]{64}$", beta.EvidenceVersion);

        Assert.Null(await s.Service.GetAsync(s.Config, ConfigVersion,
            "shared_suffix_7f3a", true, "op-1", default));
        Assert.Null(await s.Service.GetAsync(s.Config, ConfigVersion,
            verified + "-other", true, "op-1", default));
        Assert.Equal(0, s.Sink.QueryAttempts);
        Assert.Equal(0, s.Sink.WriteAttempts);
    }

    [Fact]
    public async Task Recheck_FailedQueryAndWrongScopeKeepUnknownAndFirstError_ThenReadOnlyEvidenceAppendIsDeduplicated()
    {
        var clock = new W308RManualClock(s_now);
        var s = await SetupAsync(clock);
        const string label = "w3rb_4k8recheck__lw_unknown_batch";
        var seededBatch = await SeedEvidenceBatchAsync(s.Store, s.Binding, label, "UNKNOWN", null, null,
            "evt-orig-first");
        var anchor = Anchor(s.Binding, seededBatch);
        var initial = await s.Service.GetAsync(s.Config, ConfigVersion, label, true, "op-1", default);
        Assert.NotNull(initial);
        Assert.Equal(RecoveryBatchOutcome.Unknown, initial!.Outcome);
        Assert.Equal("evt-orig-first", initial.FirstErrorRef);

        s.Sink.NextQueryFailure = new InvalidOperationException("recovery_permission_denied");
        var unavailable = await s.Service.RecheckAsync(s.Config, ConfigVersion, label, null, true, "op-1",
            () => ConfigVersion, default);
        Assert.False(unavailable.RecheckSucceeded);
        Assert.Equal("append_audit_only", unavailable.LocalEffect);
        Assert.Equal("recovery_permission_denied", unavailable.ReasonCode);
        Assert.False(unavailable.EvidenceAppended);
        Assert.Equal(1, s.Sink.QueryAttempts);
        var afterFailure = await s.Service.GetAsync(s.Config, ConfigVersion, label, true, "op-1", default);
        Assert.Equal(RecoveryBatchOutcome.Unknown, afterFailure!.Outcome);
        Assert.Equal("evt-orig-first", afterFailure.FirstErrorRef);
        Assert.Equal(1, afterFailure.EvidenceCount);
        var auditStore = (IRecoveryAuditStore)s.Store;
        var audits = await auditStore.ListRecoveryAuditAsync(s.Config.ProjectName, null, label, 100, default);
        Assert.Contains(audits, a => a.Outcome == "unavailable" && a.ReasonCode == "recovery_permission_denied");

        var wrongTarget = await Assert.ThrowsAsync<RecoveryReviewException>(() =>
            s.Service.RecheckAsync(s.Config, ConfigVersion, label,
                new RecoveryReviewExpectation { TargetKey = "wrong-target" }, true, "op-1", () => ConfigVersion,
                default));
        Assert.Equal("recovery_target_mismatch", wrongTarget.Code);
        Assert.Equal(409, wrongTarget.StatusCode);
        Assert.Equal(1, s.Sink.QueryAttempts);

        var wrongProject = await Assert.ThrowsAsync<RecoveryReviewException>(() =>
            s.Service.RecheckAsync(s.Config, ConfigVersion, label,
                new RecoveryReviewExpectation { ProjectName = "other-project" }, true, "op-1", () => ConfigVersion,
                default));
        Assert.Equal("recovery_project_mismatch", wrongProject.Code);
        Assert.Equal(409, wrongProject.StatusCode);

        var staleConfig = await Assert.ThrowsAsync<RecoveryReviewException>(() =>
            s.Service.RecheckAsync(s.Config, ConfigVersion, label,
                new RecoveryReviewExpectation { ConfigVersion = "stale-config" }, true, "op-1", () => ConfigVersion,
                default));
        Assert.Equal("config_version_conflict", staleConfig.Code);
        Assert.Equal(409, staleConfig.StatusCode);

        var staleEvidence = await Assert.ThrowsAsync<RecoveryReviewException>(() =>
            s.Service.RecheckAsync(s.Config, ConfigVersion, label,
                new RecoveryReviewExpectation { EvidenceVersion = "stale-evidence" }, true, "op-1", () => ConfigVersion,
                default));
        Assert.Equal("evidence_version_conflict", staleEvidence.Code);
        Assert.Equal(409, staleEvidence.StatusCode);
        Assert.Equal(1, s.Sink.QueryAttempts);
        var stillUnknown = await s.Service.GetAsync(s.Config, ConfigVersion, label, true, "op-1", default);
        Assert.Equal(RecoveryBatchOutcome.Unknown, stillUnknown!.Outcome);
        Assert.Equal("evt-orig-first", stillUnknown.FirstErrorRef);
        Assert.Equal(1, stillUnknown.EvidenceCount);

        // Same logical UNKNOWN observation is suppressed (no second evidence/version).
        var stateBefore = await s.Store.ReadStateAsync(anchor.Stream, default);
        s.Sink.NextQuery = l => OutcomeFor(l, "UNKNOWN", null, null);
        var duplicate = await s.Service.RecheckAsync(s.Config, ConfigVersion, label, null, true, "op-1",
            () => ConfigVersion, default);
        Assert.True(duplicate.RecheckSucceeded);
        Assert.True(duplicate.DuplicateSuppressed);
        Assert.False(duplicate.EvidenceAppended);
        Assert.Equal("append_evidence_only", duplicate.LocalEffect);
        Assert.Equal(1, (await s.Store.ReadStateAsync(anchor.Stream, default))!.Version);
        Assert.Equal(1, duplicate.Batch!.EvidenceCount);

        // A different trusted read-only observation (VISIBLE + exact counts) is appended once.
        s.Sink.NextQuery = l => OutcomeFor(l, "VISIBLE", FullRows(), "txn-recheck-visible");
        var applied = await s.Service.RecheckAsync(s.Config, ConfigVersion, label, null, true, "op-1",
            () => ConfigVersion, default);
        Assert.True(applied.RecheckSucceeded);
        Assert.True(applied.EvidenceAppended);
        Assert.False(applied.DuplicateSuppressed);
        Assert.Equal("append_evidence_only", applied.LocalEffect);
        Assert.Equal(RecoveryBatchOutcome.Verified, applied.Batch!.Outcome);
        Assert.Equal("evt-orig-first", applied.Batch.FirstErrorRef);
        Assert.Equal(2, applied.Batch.EvidenceCount);
        Assert.Equal(2, applied.Batch.Timeline.Count);
        Assert.True(applied.Batch.Timeline.Single(e => e.IsFirstError).FirstErrorRef == "evt-orig-first");
        Assert.Equal(2, (await s.Store.ReadStateAsync(anchor.Stream, default))!.Version);
        Assert.Equal(0, s.Sink.WriteAttempts);
        Assert.True(applied.Batch.Availability.CanExecuteSafeAction);
        var finalAudits = await auditStore.ListRecoveryAuditAsync(s.Config.ProjectName, null, label, 100, default);
        Assert.Contains(finalAudits, a => a.Outcome == "applied" && a.Action == "recovery.recheck");
        Assert.Contains(finalAudits, a => a.Outcome == "duplicate" && a.ReasonCode == "recheck_duplicate_suppressed");
        Assert.Contains(finalAudits, a => a.Outcome == "denied" && a.ReasonCode == "recovery_target_mismatch");
    }

    [Fact]
    public async Task Approval_ExpiryReplayEvidenceDriftAndConfigDrift_AreRejectedWithAudit_AndOnlyOnceExecutes()
    {
        var clock = new W308RManualClock(s_now);
        var s = await SetupAsync(clock);
        var labels = Enumerable.Range(1, 4).Select(i => $"w3rb_4k8approval__lw_{i}").ToArray();
        for (var i = 0; i < labels.Length; i++)
        {
            await SeedEvidenceBatchAsync(s.Store, s.Binding, labels[i], "VISIBLE", FullRows(), $"txn-a-{i}");
        }

        var approvals = new RecoveryApprovalStore(clock);
        var planA = await s.Service.PlanAsync(s.Config, ConfigVersion, labels[0], null, approvals, true, "op-1", default);
        Assert.True(planA.IssuedApproval);
        Assert.Matches("^[0-9a-f]{64}$", planA.Token!);
        Assert.False(planA.ExecutedAnySwitch);
        Assert.False(planA.ReplacementPreview.ExecutedAnySwitch);
        Assert.Equal(planA.ExpiresAtUtc!.Value,
            planA.IssuedAtUtc!.Value + RecoveryApprovalStore.DefaultLifetime);

        clock.Now = s_now + TimeSpan.FromMinutes(6);
        var expired = await Assert.ThrowsAsync<RecoveryReviewException>(() =>
            s.Service.ExecuteAsync(s.Config, ConfigVersion, labels[0],
                new RecoveryReviewExecuteRequest { Token = planA.Token }, approvals, true, "op-1",
                () => ConfigVersion, default));
        Assert.Equal(RecoveryApprovalCodes.Expired, expired.Code);
        Assert.Equal(409, expired.StatusCode);
        Assert.Equal(BatchStage.Dispatched,
            (await s.Service.GetAsync(s.Config, ConfigVersion, labels[0], true, "op-1", default))!.LocalStage);

        clock.Now = s_now + TimeSpan.FromMinutes(10);
        var planB = await s.Service.PlanAsync(s.Config, ConfigVersion, labels[1], null, approvals, true, "op-1", default);
        Assert.True(planB.IssuedApproval);
        var firstExecution = await s.Service.ExecuteAsync(s.Config, ConfigVersion, labels[1],
            new RecoveryReviewExecuteRequest { Token = planB.Token }, approvals, true, "op-1",
            () => ConfigVersion, default);
        Assert.True(firstExecution.Executed);
        Assert.True(firstExecution.TokenConsumed);
        Assert.Equal(BatchStage.Verified, firstExecution.Batch!.LocalStage);
        var replay = await Assert.ThrowsAsync<RecoveryReviewException>(() =>
            s.Service.ExecuteAsync(s.Config, ConfigVersion, labels[1],
                new RecoveryReviewExecuteRequest { Token = planB.Token }, approvals, true, "op-1",
                () => ConfigVersion, default));
        Assert.Equal(RecoveryApprovalCodes.Replayed, replay.Code);
        Assert.Equal(409, replay.StatusCode);
        Assert.Equal(1, (await AuditListAsync(s, labels[1])).Count(a => a.Outcome == "applied"));
        Assert.Contains(await AuditListAsync(s, labels[1]), a => a.Outcome == "denied" && a.ReasonCode == RecoveryApprovalCodes.Replayed);

        var planC = await s.Service.PlanAsync(s.Config, ConfigVersion, labels[2], null, approvals, true, "op-1", default);
        Assert.True(planC.IssuedApproval);
        var batchC = Batch(labels[2]);
        var anchorC = Anchor(s.Binding, batchC);
        await CommitAgainAsync(s.Store, s.Binding, batchC,
            EvidenceFor(anchorC, "VISIBLE", FullRows(), "txn-a-2"), expectedVersion: 1);
        var evidenceDrift = await Assert.ThrowsAsync<RecoveryReviewException>(() =>
            s.Service.ExecuteAsync(s.Config, ConfigVersion, labels[2],
                new RecoveryReviewExecuteRequest { Token = planC.Token }, approvals, true, "op-1",
                () => ConfigVersion, default));
        Assert.Equal(RecoveryApprovalCodes.VersionMismatch, evidenceDrift.Code);
        Assert.Equal(409, evidenceDrift.StatusCode);
        Assert.Equal(BatchStage.Dispatched,
            (await s.Service.GetAsync(s.Config, ConfigVersion, labels[2], true, "op-1", default))!.LocalStage);

        var planD = await s.Service.PlanAsync(s.Config, ConfigVersion, labels[3], null, approvals, true, "op-1", default);
        Assert.True(planD.IssuedApproval);
        var configDrift = await Assert.ThrowsAsync<RecoveryReviewException>(() =>
            s.Service.ExecuteAsync(s.Config, "cfg-drifted", labels[3],
                new RecoveryReviewExecuteRequest { Token = planD.Token }, approvals, true, "op-1",
                () => "cfg-drifted", default));
        Assert.Equal(RecoveryApprovalCodes.VersionMismatch, configDrift.Code);
        Assert.Equal(BatchStage.Dispatched,
            (await s.Service.GetAsync(s.Config, ConfigVersion, labels[3], true, "op-1", default))!.LocalStage);

        Assert.Equal(0, s.Sink.WriteAttempts);
        Assert.Equal(0, s.Sink.QueryAttempts);
        Assert.Contains(await AuditListAsync(s, labels[2]), a => a.Outcome == "denied" &&
            a.ReasonCode == RecoveryApprovalCodes.VersionMismatch);
        Assert.Contains(await AuditListAsync(s, labels[3]), a => a.Outcome == "denied" &&
            a.ReasonCode == RecoveryApprovalCodes.VersionMismatch);
    }

    [Fact]
    public async Task VerifiedBatch_FullApprovalFlow_ExecutesLocalStageReconciliation_PersistsAudit_AndSurvivesRestart()
    {
        var clock = new W308RManualClock(s_now);
        var s = await SetupAsync(clock);
        const string label = "w3rb_4k8safe__lw_verified_to_reconcile";
        var seededBatch = await SeedEvidenceBatchAsync(s.Store, s.Binding, label, "VISIBLE", FullRows(), "txn-safe");
        var anchor = Anchor(s.Binding, seededBatch);
        var checkpoint = new SyncWatermark(s_now.AddHours(-2), 42, s_now.AddHours(-2));
        await s.Store.InitializeCheckpointAsync(s.Binding.Identity, checkpoint, false, default);
        var before = await s.Service.GetAsync(s.Config, ConfigVersion, label, true, "op-1", default);
        Assert.NotNull(before);
        Assert.Equal(BatchStage.Dispatched, before!.LocalStage);
        Assert.Equal(RecoveryBatchOutcome.Verified, before.Outcome);
        Assert.Equal(RecoveryNextAction.CommitProgress, before.Decision.NextAction);
        Assert.True(before.Availability.CanExecuteSafeAction);
        Assert.Contains(RecoverySafeActionCodes.AcknowledgeVerifiedBatch, before.AllowedSafeActions);
        var versionBefore = (await s.Store.ReadStateAsync(anchor.Stream, default))!.Version;
        var checkpointBefore = await s.Store.GetCheckpointAsync(s.Binding.Identity, default);
        var approvals = new RecoveryApprovalStore(clock);
        var plan = await s.Service.PlanAsync(s.Config, ConfigVersion, label,
            new RecoveryReviewExpectation { ConfigVersion = ConfigVersion, EvidenceVersion = before.EvidenceVersion },
            approvals, true, "op-1", default);
        Assert.False(plan.ExecutedAnySwitch);
        Assert.False(plan.ReplacementPreview.ExecutedAnySwitch);
        Assert.False(plan.ReplacementPreview.PreviewReady);
        Assert.Contains("old_writers_not_isolated", plan.ReplacementPreview.StopReasons);
        Assert.Contains("source_boundary_unproven", plan.ReplacementPreview.StopReasons);
        Assert.Contains("target_identity_unproven", plan.ReplacementPreview.StopReasons);
        Assert.Equal("stopped_uncertain_work_no_switch", plan.ReplacementPreview.StopPoint);
        Assert.True(plan.SafeAction.Allowed);
        Assert.Equal(RecoverySafeActionCodes.AcknowledgeVerifiedBatch, plan.SafeAction.Action);
        Assert.False(plan.SafeAction.Executed);
        Assert.Empty(plan.SafeAction.MissingPrerequisites);
        Assert.True(plan.IssuedApproval);
        Assert.Matches("^[0-9a-f]{64}$", plan.Token!);
        Assert.Equal(plan.IssuedAtUtc!.Value + RecoveryApprovalStore.DefaultLifetime, plan.ExpiresAtUtc!.Value);
        // Preview alone leaves SQLite, stage, target and audit untouched.
        Assert.Equal(BatchStage.Dispatched,
            (await s.Service.GetAsync(s.Config, ConfigVersion, label, true, "op-1", default))!.LocalStage);
        Assert.Empty(await AuditListAsync(s, label));
        Assert.Equal(0, s.Sink.QueryAttempts);

        var execution = await s.Service.ExecuteAsync(s.Config, ConfigVersion, label,
            new RecoveryReviewExecuteRequest { Token = plan.Token, ConfigVersion = ConfigVersion,
                EvidenceVersion = plan.EvidenceVersion },
            approvals, true, "op-1", () => ConfigVersion, default);
        Assert.True(execution.Executed);
        Assert.True(execution.Applied);
        Assert.True(execution.TokenConsumed);
        Assert.Equal(RecoverySafeActionCodes.AcknowledgeVerifiedBatch, execution.Action);
        Assert.Equal("local_batch_stage_verified_and_audit", execution.LocalEffect);
        Assert.False(execution.ExecutedAnySwitch);
        Assert.False(execution.RemoteWritesIssued);
        Assert.False(execution.WatermarkAdvanced);
        Assert.False(execution.SourceLogAcknowledged);
        Assert.False(execution.DownstreamRefreshed);
        Assert.False(execution.TargetPartitionReplaced);
        Assert.Equal(BatchStage.Verified, execution.Batch!.LocalStage);
        Assert.Equal(RecoveryBatchOutcome.Verified, execution.Batch.Outcome);
        Assert.Equal(ExpectedRows, execution.Batch.ConfirmedRows);
        Assert.Equal(versionBefore, (await s.Store.ReadStateAsync(anchor.Stream, default))!.Version);
        Assert.Equal(checkpointBefore, await s.Store.GetCheckpointAsync(s.Binding.Identity, default));
        Assert.Equal(0, s.Sink.WriteAttempts);
        Assert.Equal(0, s.Sink.QueryAttempts);
        Assert.Empty(s.Sink.ReplacedPartitions);
        Assert.Empty(s.Sink.RefreshedMvs);
        var audits = await AuditListAsync(s, label);
        var applied = Assert.Single(audits, a => a.Outcome == "applied");
        Assert.Equal(execution.AuditId, applied.AuditId);
        Assert.Equal("recovery.acknowledge_verified_batch", applied.Action);
        Assert.Equal("op-1", applied.OperatorId);
        Assert.Equal(ConfigVersion, applied.ConfigVersion);
        Assert.Equal(plan.EvidenceVersion, applied.EvidenceVersion);
        Assert.Equal("batch_verified", applied.ReasonCode);

        // Simulated process restart: new connection/store/service object graph over the same SQLite.
        TestDatabase.Release(Db);
        var reopened = new SqliteStateStore(Db);
        await reopened.InitializeAsync(default);
        var reopenedRegistry = ConnectorRegistry.Create([], s.Sink, null);
        var restartedService = new RecoveryReviewService(reopened, reopenedRegistry, clock);
        var restarted = await restartedService.GetAsync(s.Config, ConfigVersion, label, true, "op-1", default);
        Assert.NotNull(restarted);
        Assert.Equal(BatchStage.Verified, restarted!.LocalStage);
        Assert.Equal(RecoveryBatchOutcome.Verified, restarted.Outcome);
        Assert.Equal(versionBefore, (await reopened.ReadStateAsync(anchor.Stream, default))!.Version);
        Assert.Equal(checkpointBefore, await reopened.GetCheckpointAsync(s.Binding.Identity, default));
        var persistedAudits = await ((IRecoveryAuditStore)reopened)
            .ListRecoveryAuditAsync(s.Config.ProjectName, null, label, 100, default);
        Assert.Equal(applied, Assert.Single(persistedAudits));
        Assert.Equal(0, s.Sink.WriteAttempts);
    }

    [Fact]
    public async Task ExecuteRejects_WhenAnotherUnknownBatchAppearsAfterPlan_ZeroStateWritesAndAuditedDenial()
    {
        var clock = new W308RManualClock(s_now);
        var s = await SetupAsync(clock);
        const string label = "w3rb_4k8blocked__lw_verified_planned";
        const string blocker = "w3rb_4k8blocked__lw_unknown_arrived";
        await SeedEvidenceBatchAsync(s.Store, s.Binding, label, "VISIBLE", FullRows(), "txn-planned");
        var approvals = new RecoveryApprovalStore(clock);
        var plan = await s.Service.PlanAsync(s.Config, ConfigVersion, label, null, approvals, true, "op-1", default);
        Assert.True(plan.IssuedApproval);
        await SeedEvidenceBatchAsync(s.Store, s.Binding, blocker, "UNKNOWN", null, null, "evt-blocker");
        var denied = await Assert.ThrowsAsync<RecoveryReviewException>(() =>
            s.Service.ExecuteAsync(s.Config, ConfigVersion, label,
                new RecoveryReviewExecuteRequest { Token = plan.Token }, approvals, true, "op-1",
                () => ConfigVersion, default));
        Assert.Equal("recovery_unresolved_batches", denied.Code);
        Assert.Equal(409, denied.StatusCode);
        var stillPending = await s.Service.GetAsync(s.Config, ConfigVersion, label, true, "op-1", default);
        Assert.Equal(BatchStage.Dispatched, stillPending!.LocalStage);
        var unknown = await s.Service.GetAsync(s.Config, ConfigVersion, blocker, true, "op-1", default);
        Assert.Equal(RecoveryBatchOutcome.Unknown, unknown!.Outcome);
        Assert.Contains(await AuditListAsync(s, label), a => a.Outcome == "denied" &&
            a.ReasonCode == "recovery_unresolved_batches");
        Assert.Equal(0, s.Sink.WriteAttempts);
        Assert.Equal(0, s.Sink.QueryAttempts);
    }

    [Fact]
    public async Task PlanToken_IsDisabledWithoutEditingOrReliableOperator_AndExecuteChecksOperatorBeforeConsume()
    {
        var clock = new W308RManualClock(s_now);
        var s = await SetupAsync(clock);
        const string label = "w3rb_4k8authorize__lw_verified";
        await SeedEvidenceBatchAsync(s.Store, s.Binding, label, "VISIBLE", FullRows(), "txn-auth");
        var approvals = new RecoveryApprovalStore(clock);

        var noEditing = await s.Service.PlanAsync(s.Config, ConfigVersion, label, null, approvals, false, "op-1", default);
        Assert.False(noEditing.IssuedApproval);
        Assert.Null(noEditing.Token);
        Assert.False(noEditing.SafeAction.Allowed);
        Assert.Contains("editing_enabled", noEditing.SafeAction.MissingPrerequisites);
        var noOperator = await s.Service.PlanAsync(s.Config, ConfigVersion, label, null, approvals, true, null, default);
        Assert.False(noOperator.IssuedApproval);
        Assert.Contains("reliable_operator", noOperator.SafeAction.MissingPrerequisites);
        var badOperator = await s.Service.PlanAsync(s.Config, ConfigVersion, label, null, approvals, true, " bad ", default);
        Assert.False(badOperator.IssuedApproval);
        var issued = await s.Service.PlanAsync(s.Config, ConfigVersion, label, null, approvals, true, "op-1", default);
        Assert.True(issued.IssuedApproval);
        Assert.NotNull(issued.Token);

        var disabled = await Assert.ThrowsAsync<RecoveryReviewException>(() =>
            s.Service.ExecuteAsync(s.Config, ConfigVersion, label,
                new RecoveryReviewExecuteRequest { Token = issued.Token }, approvals, false, "op-1",
                () => ConfigVersion, default));
        Assert.Equal("editing_disabled", disabled.Code);
        Assert.Equal(403, disabled.StatusCode);
        var wrongOperator = await Assert.ThrowsAsync<RecoveryReviewException>(() =>
            s.Service.ExecuteAsync(s.Config, ConfigVersion, label,
                new RecoveryReviewExecuteRequest { Token = issued.Token }, approvals, true, "another-op",
                () => ConfigVersion, default));
        Assert.Equal(RecoveryApprovalCodes.OperatorMismatch, wrongOperator.Code);
        Assert.Equal(403, wrongOperator.StatusCode);
        Assert.Equal(BatchStage.Dispatched,
            (await s.Service.GetAsync(s.Config, ConfigVersion, label, true, "op-1", default))!.LocalStage);

        var applied = await s.Service.ExecuteAsync(s.Config, ConfigVersion, label,
            new RecoveryReviewExecuteRequest { Token = issued.Token }, approvals, true, "op-1",
            () => ConfigVersion, default);
        Assert.True(applied.Applied);
        Assert.Equal(BatchStage.Verified, applied.Batch!.LocalStage);
        var audits = await AuditListAsync(s, label);
        Assert.Contains(audits, a => a.Outcome == "denied" && a.ReasonCode == "editing_disabled");
        Assert.Contains(audits, a => a.Outcome == "denied" && a.ReasonCode == RecoveryApprovalCodes.OperatorMismatch);
        Assert.Contains(audits, a => a.Outcome == "applied");
    }

    [Fact]
    public async Task W308R_ThirteenBatches_FrozenFiveLabels_PageSizeFive_CompletePagination_AndCrossProjectIsolation()
    {
        var clock = new W308RManualClock(s_now);
        var s = await SetupAsync(clock);
        string[] frozen =
        [
            "lw_37a1c2d3e4f50607_1122334455667701_1_aa00bb11cc22dd33",
            "lw_37a1c2d3e4f50607_1122334455667702_2_aa00bb11cc22dd34",
            "lw_37a1c2d3e4f50607_1122334455667703_3_aa00bb11cc22dd35",
            "lw_37a1c2d3e4f50607_1122334455667704_4_aa00bb11cc22dd36",
            "lw_37a1c2d3e4f50607_1122334455667705_5_aa00bb11cc22dd37"
        ];
        for (var i = 0; i < 3; i++)
            await SeedEvidenceBatchAsync(s.Store, s.Binding, frozen[i], "VISIBLE", FullRows(), $"txn-w3r-{i}");
        await SeedEvidenceBatchAsync(s.Store, s.Binding, frozen[3], "VISIBLE", rows: null, transactionId: "txn-w3r-3");
        await SeedEvidenceBatchAsync(s.Store, s.Binding, frozen[4], "UNKNOWN", rows: null, firstError: "evt-w3rb-frozen-unknown");
        var extra = Enumerable.Range(6, 8).Select(i => $"w3rb_4k8extra_{i:00}").ToArray();
        foreach (var label in extra) await SeedBlankBatchAsync(s.Store, s.Binding, label);

        var collected = new List<string>();
        for (var pageNumber = 1; pageNumber <= 3; pageNumber++)
        {
            var page = await s.Service.ListAsync(s.Config, ConfigVersion,
                new RecoveryReviewQuery { Page = pageNumber, PageSize = 5 }, true, "op-1", default);
            Assert.Equal(13, page.Total);
            Assert.Equal(13, page.TotalBatches);
            Assert.Equal(3, page.TotalPages);
            Assert.Equal(pageNumber < 3 ? 5 : 3, page.Items.Count);
            collected.AddRange(page.Items.Select(i => i.Label));
        }
        var expectedAll = frozen.Concat(extra).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedAll, collected.OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.Equal(13, collected.Distinct(StringComparer.Ordinal).Count());

        // The frozen five labels must be present exactly; counts remain 3 Verified/150,000 with 2 unresolved.
        var first = await s.Service.ListAsync(s.Config, ConfigVersion, new RecoveryReviewQuery { PageSize = 100 }, true, "op-1", default);
        Assert.Equal(3, first.VerifiedCount);
        Assert.Equal(10, first.PendingCount);
        Assert.Equal(150_000, first.VerifiedRows);
        Assert.Contains(first.Items, i => i.Label == frozen[3] && i.Outcome == RecoveryBatchOutcome.VisibleCountsMissing);
        Assert.Contains(first.Items, i => i.Label == frozen[4] && i.Outcome == RecoveryBatchOutcome.Unknown);

        // Cross-project requests cannot see these batches or their exact-label details.
        var foreignConfig = s.Config with { ProjectName = "w3rb_4k8_other" };
        var foreign = await s.Service.ListAsync(foreignConfig, ConfigVersion,
            new RecoveryReviewQuery { PageSize = 100 }, true, "op-1", default);
        Assert.Equal(0, foreign.Total);
        Assert.Equal(0, foreign.TotalBatches);
        Assert.Null(await s.Service.GetAsync(foreignConfig, ConfigVersion, frozen[0], true, "op-1", default));
    }
    private static async Task<IReadOnlyList<RecoveryAuditEntry>> AuditListAsync(W308RSetup s, string label) =>
        await ((IRecoveryAuditStore)s.Store).ListRecoveryAuditAsync(s.Config.ProjectName, null, label, 100, default);
    private async Task<W308RSetup> SetupAsync(W308RManualClock clock, W308RDorisSink? sink = null)
    {
        sink ??= new W308RDorisSink();
        var config = SyncEngineServiceTests.CreateConfig(Db);
        var store = new SqliteStateStore(Db);
        await store.InitializeAsync(default);
        var registry = ConnectorRegistry.Create([], sink, null);
        var service = new RecoveryReviewService(store, registry, clock);
        var binding = ExecutionSnapshot.Create(config).Bind(0);
        return new W308RSetup(config, store, service, binding, sink, clock);
    }

    private static TransferBatch Batch(string label, BatchStage stage = BatchStage.Dispatched) =>
        new(label, "w3rb_4k8-run", SyncMode.Full, "w3rb_4k8-split", 1, Digest, ExpectedRows, null, null, stage)
        {
            SourceRowEnd = ExpectedRows
        };

    private static RecoveryBatchAnchor Anchor(ExecutionPlanBinding binding, TransferBatch batch) =>
        RecoveryBatchAnchor.FromBatch(binding.Identity, binding.ExpectedTarget, batch);

    private static BatchRowCounts FullRows() => new()
    {
        LoadedRows = ExpectedRows,
        FilteredRows = 0,
        TotalRows = ExpectedRows,
        UnselectedRows = 0
    };

    private static BatchEvidence EvidenceFor(RecoveryBatchAnchor anchor, string remote, BatchRowCounts? rows,
        string? transactionId, string? firstError = null, int attempt = 1) => new()
    {
        ProjectName = anchor.Identity.ProjectName,
        PipelineId = anchor.Identity.PipelineId,
        MappingHash = anchor.Identity.MappingHash,
        TargetKey = anchor.Identity.TargetKey,
        TargetInstance = anchor.Target.TargetInstance,
        TargetDatabase = anchor.Target.TargetDatabase,
        TargetTable = anchor.Target.TargetTable,
        Label = anchor.Label,
        Digest = anchor.Digest,
        Range = anchor.Range,
        Attempt = attempt,
        Stage = BatchEvidenceStage.Observed,
        Source = BatchEvidenceSource.LoadStateQuery,
        ObservedAtUtc = s_now,
        RemoteState = remote,
        TransactionId = transactionId,
        Rows = rows,
        FirstErrorRef = firstError
    };

    private static async Task<TransferBatch> SeedEvidenceBatchAsync(
        SqliteStateStore store, ExecutionPlanBinding binding, string label, string remote, BatchRowCounts? rows = null,
        string? transactionId = null, string? firstError = null, BatchStage stage = BatchStage.Dispatched,
        long expectedVersion = 0)
    {
        var batch = Batch(label, stage);
        var anchor = Anchor(binding, batch);
        var evidence = EvidenceFor(anchor, remote, rows, transactionId, firstError);
        var result = await store.CommitAsync(new BatchEvidenceCommit
        {
            Identity = binding.Identity,
            Batch = batch,
            Evidence = evidence,
            ExpectedTarget = binding.ExpectedTarget,
            ExpectedVersion = expectedVersion,
            IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(
                label, evidence.Attempt, "w3rb_4k803-" + Guid.NewGuid().ToString("N"))
        }, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
        return batch;
    }

    private static async Task<TransferBatch> SeedBlankBatchAsync(
        SqliteStateStore store, ExecutionPlanBinding binding, string label)
    {
        var batch = Batch(label);
        await store.RecordBatchAsync(binding.Identity, batch, default);
        return batch;
    }

    private static async Task CommitAgainAsync(
        SqliteStateStore store, ExecutionPlanBinding binding, TransferBatch batch, BatchEvidence evidence,
        long expectedVersion)
    {
        var result = await store.CommitAsync(new BatchEvidenceCommit
        {
            Identity = binding.Identity,
            Batch = batch,
            Evidence = evidence,
            ExpectedTarget = binding.ExpectedTarget,
            ExpectedVersion = expectedVersion,
            IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(
                batch.Label, evidence.Attempt, "w3rb_4k803-" + Guid.NewGuid().ToString("N"))
        }, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
    }

    private static BatchTransportOutcome OutcomeFor(string label, string remote, BatchRowCounts? rows,
        string? transactionId, string? targetTable = null)
    {
        var state = remote.ToUpperInvariant() switch
        {
            "VISIBLE" or "SUCCESS" => LoadState.Visible,
            "COMMITTED" or "PUBLISH TIMEOUT" => LoadState.Committed,
            _ => LoadState.Pending
        };
        return new BatchTransportOutcome
        {
            Receipt = new StreamLoadResult(label, remote, rows?.LoadedRows, rows?.FilteredRows, 0, null,
                Confirmation: state, TotalRows: rows?.TotalRows, UnselectedRows: rows?.UnselectedRows,
                TargetTable: targetTable),
            RemoteStateRaw = remote,
            TransactionId = transactionId,
            Rows = rows,
            Source = BatchEvidenceSource.LoadStateQuery
        };
    }

    private sealed class W308RManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class W308RDorisSink : SyncEngineServiceTests.FakeDorisSink, IDorisTransportDetailProvider
    {
        public int QueryAttempts { get; private set; }
        public int WriteAttempts { get; private set; }
        public Func<string, BatchTransportOutcome>? NextQuery { get; set; }
        public Exception? NextQueryFailure { get; set; }

        public override Task<StreamLoadResult> WriteStreamLoadAsync(
            DorisSinkConfig sink, TableSyncConfig table, ReadOnlyMemory<byte> payload, string label,
            CompressionKind compression, string? temporaryPartitionName, CancellationToken ct)
        {
            WriteAttempts++;
            throw new InvalidOperationException("unexpected_remote_put");
        }

        public Task<BatchTransportOutcome> WriteStreamLoadDetailedAsync(
            DorisSinkConfig sink, TableSyncConfig table, ReadOnlyMemory<byte> payload, string label,
            CompressionKind compression, string? temporaryPartitionName, CancellationToken ct)
        {
            WriteAttempts++;
            throw new InvalidOperationException("unexpected_remote_put");
        }

        public Task<BatchTransportOutcome> QueryLoadDetailedAsync(
            DorisSinkConfig sink, string label, CancellationToken ct)
        {
            QueryAttempts++;
            if (NextQueryFailure is { } failure)
            {
                NextQueryFailure = null;
                throw failure;
            }

            var next = NextQuery ?? throw new InvalidOperationException("query_not_planned");
            return Task.FromResult(next(label));
        }
    }

    private sealed record W308RSetup(
        LetheWakeConfig Config,
        SqliteStateStore Store,
        RecoveryReviewService Service,
        ExecutionPlanBinding Binding,
        W308RDorisSink Sink,
        W308RManualClock Clock);
}
