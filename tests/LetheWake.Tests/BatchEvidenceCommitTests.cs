using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Planning;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// R3 supplement (04): frozen semantics of the optional atomic evidence-commit contract, exercised only
/// with the in-memory stand-in (no SQLite, no WAL, no migration, no W1 recovery logic). The trusted
/// expected physical target comes from configuration (never from the observation being checked); a
/// logical observation id gives each observation its own replay-stable idempotency key.
/// </summary>
public sealed class BatchEvidenceCommitTests
{
    private const string Label = "lw_0123456789abcdef0123456789abcdef_0123456789abcdef_4_0123456789abcdef";
    private const string Digest = "3b5acd5cefcd6e5b5a59813cc099bbe2f12112b4a43ea4fc6621689f32af9863";
    private const string LogicalTableName = "mes_work_order";
    private const string PhysicalTargetTable = "ods_mes_work_order";
    private static readonly DateTimeOffset s_at = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    // The trusted execution plan: the logical pipeline name (Identity.TableName) is mes_work_order while the
    // actual destination table is ods_mes_work_order. Only this config-derived target may become ExpectedTarget.
    private static readonly LetheWakeConfig s_config = new()
    {
        ProjectName = "proj-a",
        Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
        {
            ["mes_oracle"] = new() { Kind = SourceKind.Oracle, InstanceId = "mes-oracle-1" }
        },
        Doris = new DorisSinkConfig
        {
            ClusterId = "doris-a",
            Database = "ods_mfg",
            QueryHost = "doris-a",
            QueryPort = 9030
        }
    };

    // A second real execution-plan target: the same project/pipeline/table on another Doris cluster.
    // TablePlan.Create derives a genuine different SHA-256 TargetKey from it; the placeholder target keys
    // used before R4 no longer satisfy BatchEvidenceTarget.FromConfig's identity verification.
    private static readonly LetheWakeConfig s_otherTargetConfig = s_config with
    {
        Doris = s_config.Doris with { ClusterId = "doris-b" }
    };

    private static readonly TableSyncConfig s_table = new()
    {
        Name = LogicalTableName,
        PipelineId = "orders-01",
        SourceName = "mes_oracle",
        SourceTable = "WORK_ORDER",
        TargetTable = PhysicalTargetTable
    };

    // BatchEvidenceTarget.FromConfig (R4, 01) verifies identity.ProjectName/TableName/PipelineId/TargetKey
    // against the real TablePlan of (config, table). Keep the real SHA-256 TargetKey; only MappingHash keeps
    // the fixed fixture value because mapping isolation is exercised independently from target isolation.
    private static readonly PipelineIdentity s_identity =
        TablePlan.Create(s_config, s_table).Identity with { MappingHash = "map-hash-01" };

    private static readonly PipelineIdentity s_otherTargetIdentity =
        TablePlan.Create(s_otherTargetConfig, s_table).Identity with { MappingHash = "map-hash-01" };

    private static readonly string s_otherTargetKey = s_otherTargetIdentity.TargetKey;

    private static readonly BatchRange s_range = new()
    {
        Split = "split-4", Ordinal = 4, ExpectedRows = 50000, SourceRowEnd = 200000
    };

    [Fact]
    public async Task Commit_AtomicallyAppendsEvidenceAndWritesStage_ReturnsNextVersion()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var stream = Stream(s_identity);
        Assert.Null(await committer.ReadStateAsync(stream, default));

        var result = await committer.CommitAsync(Commit(s_identity, 0, "key-1"), default);

        Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
        Assert.Equal(1, result.Version);
        Assert.Null(result.ConflictCode);
        var state = await committer.ReadStateAsync(stream, default);
        Assert.NotNull(state);
        Assert.Equal(1, state!.Version);
        Assert.Equal(stream, state.Stream);
        Assert.Equal(BatchStage.Dispatched, state.Batch.Stage);
        Assert.Equal(Evidence(s_identity), state.Evidence);
        Assert.Single(await committer.QueryAsync(Query(s_identity), default));
        Assert.Single(committer.Snapshot());
    }

    [Fact]
    public async Task FailedCommit_LeavesEvidenceAndStageUnchanged_BothSidesAtomic()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var stream = Stream(s_identity);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied,
            (await committer.CommitAsync(Commit(s_identity, 0, "key-1"), default)).Outcome);

        var stateBefore = await committer.ReadStateAsync(stream, default);
        var historyBefore = await committer.QueryAsync(Query(s_identity), default);
        committer.FaultBeforeApply = _ => new IOException("simulated_commit_interruption");

        var next = Commit(s_identity, 1, "key-2", attempt: 2, batchStage: BatchStage.Verified,
            evidenceStage: BatchEvidenceStage.Verified);
        await Assert.ThrowsAsync<IOException>(() => committer.CommitAsync(next, default));

        Assert.Equal(stateBefore, await committer.ReadStateAsync(stream, default));
        Assert.Equal(historyBefore, await committer.QueryAsync(Query(s_identity), default));
        Assert.Equal(1, (await committer.ReadStateAsync(stream, default))!.Version);
        Assert.Equal(BatchStage.Dispatched, (await committer.ReadStateAsync(stream, default))!.Batch.Stage);
        Assert.Single(committer.Snapshot());

        // The same call remains retryable after the interruption: nothing half-applied blocked it.
        committer.FaultBeforeApply = null;
        var retried = await committer.CommitAsync(next, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, retried.Outcome);
        Assert.Equal(2, retried.Version);
        var state = await committer.ReadStateAsync(stream, default);
        Assert.Equal(BatchStage.Verified, state!.Batch.Stage);
        Assert.Equal(BatchEvidenceStage.Verified, state.Evidence.Stage);
        Assert.Equal(2, committer.Snapshot().Count);
    }

    [Fact]
    public async Task VerbatimRetry_WithSameIdempotencyKeyAndContent_IsDuplicate_NoNewTransition()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var commit = Commit(s_identity, 0, "key-1");
        var first = await committer.CommitAsync(commit, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, first.Outcome);
        Assert.Equal(1, first.Version);

        var duplicate = await committer.CommitAsync(commit, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Duplicate, duplicate.Outcome);
        Assert.Equal(1, duplicate.Version);
        Assert.Equal(1, (await committer.ReadStateAsync(Stream(s_identity), default))!.Version);
        Assert.Single(committer.Snapshot());

        // A different logical commit then advances normally from the returned version.
        var next = await committer.CommitAsync(Commit(s_identity, first.Version, "key-2", attempt: 2), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, next.Outcome);
        Assert.Equal(2, next.Version);
        Assert.Equal(2, committer.Snapshot().Count);
    }

    [Fact]
    public async Task SameIdempotencyKey_WithDifferentContent_IsConflict_AndChangesNothing()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var first = Commit(s_identity, 0, "key-1");
        Assert.Equal(1, (await committer.CommitAsync(first, default)).Version);
        var before = await committer.ReadStateAsync(Stream(s_identity), default);

        var changed = first with { Evidence = first.Evidence with { Attempt = 2 } };
        var result = await committer.CommitAsync(changed, default);

        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.IdempotencyConflict, result.ConflictCode);
        Assert.Equal(1, result.Version);
        Assert.Equal(before, await committer.ReadStateAsync(Stream(s_identity), default));
        Assert.Single(committer.Snapshot());
    }

    [Fact]
    public async Task TwoCommitsRacingOnSameExpectedVersion_ExactlyOneSucceeds()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var a = Commit(s_identity, 0, "key-a", attempt: 1);
        var b = Commit(s_identity, 0, "key-b", attempt: 2);

        var results = await Task.WhenAll(
            Task.Run(() => committer.CommitAsync(a, default)),
            Task.Run(() => committer.CommitAsync(b, default)));

        Assert.Equal(1, results.Count(r => r.Outcome == BatchEvidenceCommitOutcome.Applied));
        var loser = Assert.Single(results, r => r.Outcome == BatchEvidenceCommitOutcome.Conflict);
        Assert.Equal(BatchEvidenceCommitCodes.VersionConflict, loser.ConflictCode);
        Assert.Equal(1, loser.Version);
        Assert.Equal(1, (await committer.ReadStateAsync(Stream(s_identity), default))!.Version);
        Assert.Single(committer.Snapshot());

        // The loser re-reads state (version 1) and can submit a new commit with the right ExpectedVersion.
        var winnerVersion = results.Single(r => r.Outcome == BatchEvidenceCommitOutcome.Applied).Version;
        var retry = await committer.CommitAsync(Commit(s_identity, winnerVersion, "key-c", attempt: 3), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, retry.Outcome);
        Assert.Equal(2, retry.Version);
    }

    [Fact]
    public async Task StaleExpectedVersion_IsConflict_WithCurrentVersionReturned()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        Assert.Equal(1, (await committer.CommitAsync(Commit(s_identity, 0, "key-1"), default)).Version);

        var stale = await committer.CommitAsync(Commit(s_identity, 0, "key-2", attempt: 2), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, stale.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.VersionConflict, stale.ConflictCode);
        Assert.Equal(1, stale.Version);
        Assert.Single(committer.Snapshot());
    }

    [Fact]
    public async Task NewEvidence_MakesOldDecisionStale_OnlyExactVersionIsCurrent()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var v1 = (await committer.CommitAsync(Commit(s_identity, 0, "key-1"), default)).Version;
        var state1 = await committer.ReadStateAsync(Stream(s_identity), default);
        var decision = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.Recheck, ReasonCode = "dispatch_unknown", EvidenceVersion = v1
        };
        var bound = decision.BindTo(state1!);
        Assert.True(BatchEvidenceCommitRules.IsDecisionCurrent(bound, state1));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, state1));

        var v2 = (await committer.CommitAsync(Commit(s_identity, v1, "key-2", attempt: 2), default)).Version;
        var state2 = await committer.ReadStateAsync(Stream(s_identity), default);
        Assert.Equal(2, v2);
        Assert.False(BatchEvidenceCommitRules.IsDecisionCurrent(bound, state2));
        Assert.False(BatchEvidenceCommitRules.IsDecisionCurrent(bound, null));

        // A decision without an EvidenceVersion (e.g. based on unversioned legacy observations) cannot be
        // bound at all: the old "null EvidenceVersion is stale" assertion survives as "no binding exists".
        var unversioned = decision with { EvidenceVersion = null };
        Assert.Throws<ArgumentException>(() => unversioned.BindTo(state2!));
        Assert.Throws<ArgumentException>(() => BoundRecoveryDecision.FromState(state2!, unversioned));

        var rebound = (decision with { EvidenceVersion = v2 }).BindTo(state2!);
        Assert.True(BatchEvidenceCommitRules.IsDecisionCurrent(rebound, state2));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(rebound, state2));
    }

    [Fact]
    public async Task SameProjectPipelineLabel_AcrossMappingsOrTargets_IsIsolated()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var mappingB = s_identity with { MappingHash = "map-hash-02" };
        // targetC is the second real TablePlan identity: same project/pipeline and mapping hash as
        // s_identity, but a genuine distinct SHA-256 TargetKey derived from s_otherTargetConfig.
        var targetC = s_otherTargetIdentity;
        Assert.NotEqual(s_identity.TargetKey, targetC.TargetKey);

        Assert.Equal(1, (await committer.CommitAsync(Commit(s_identity, 0, "key-a"), default)).Version);
        Assert.Equal(1, (await committer.CommitAsync(Commit(mappingB, 0, "key-b"), default)).Version);
        Assert.Equal(1, (await committer.CommitAsync(Commit(targetC, 0, "key-c"), default)).Version);

        Assert.Equal(1, (await committer.ReadStateAsync(Stream(s_identity), default))!.Version);
        Assert.Equal(1, (await committer.ReadStateAsync(Stream(mappingB), default))!.Version);
        Assert.Equal(1, (await committer.ReadStateAsync(Stream(targetC), default))!.Version);
        Assert.Equal("map-hash-01", (await committer.ReadStateAsync(Stream(s_identity), default))!.Evidence.MappingHash);
        Assert.Equal("map-hash-02", (await committer.ReadStateAsync(Stream(mappingB), default))!.Evidence.MappingHash);
        Assert.Equal(s_identity.TargetKey, (await committer.ReadStateAsync(Stream(s_identity), default))!.Evidence.TargetKey);
        Assert.Equal(s_otherTargetKey, (await committer.ReadStateAsync(Stream(targetC), default))!.Evidence.TargetKey);
        Assert.Equal("map-hash-01", (await committer.ReadStateAsync(Stream(targetC), default))!.Evidence.MappingHash);

        Assert.Equal([Evidence(s_identity)], await committer.QueryAsync(Query(s_identity), default));
        Assert.Equal([Evidence(mappingB)], await committer.QueryAsync(Query(mappingB), default));
        Assert.Equal([Evidence(targetC)], await committer.QueryAsync(Query(targetC), default));

        // ListByLabelAsync is a history view only: it deliberately filters by project/pipeline/label alone
        // and therefore returns all three streams. It must not be used as current recovery input.
        var history = await committer.ListByLabelAsync(s_identity.ProjectName, s_identity.PipelineId, Label, default);
        Assert.Equal(3, history.Count);
        Assert.Equal(3, history.Select(e => e.MappingHash + "|" + e.TargetKey).Distinct().Count());
    }

    [Fact]
    public async Task TypedQuery_FiltersByAttemptAndDigest_AndNeverSilentlyMergesConflicts()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var first = Commit(s_identity, 0, "key-1", attempt: 1);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, (await committer.CommitAsync(first, default)).Outcome);
        var second = Commit(s_identity, 1, "key-2", attempt: 1) with
        {
            Evidence = first.Evidence with { TransactionId = "txn-2" }
        };
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, (await committer.CommitAsync(second, default)).Outcome);
        var attempt2 = Commit(s_identity, 2, "key-3", attempt: 2);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, (await committer.CommitAsync(attempt2, default)).Outcome);

        Assert.Equal(3, (await committer.QueryAsync(Query(s_identity), default)).Count);
        Assert.Equal(2, (await committer.QueryAsync(Query(s_identity, attempt: 1), default)).Count);
        Assert.Single(await committer.QueryAsync(Query(s_identity, attempt: 2), default));
        Assert.Equal(3, (await committer.QueryAsync(Query(s_identity, digest: Digest), default)).Count);
        Assert.Empty(await committer.QueryAsync(Query(s_identity, digest: "other-digest"), default));

        // Two contradictory observations for the same attempt/digest are both returned; no merging.
        var both = await committer.QueryAsync(Query(s_identity, attempt: 1), default);
        Assert.Equal(["txn-1", "txn-2"], both.Select(e => e.TransactionId));
    }

    [Fact]
    public async Task LegacyUnversionedAppend_DoesNotCreateAVersion_FirstCommitIsVersionOne()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var legacy = Evidence(s_identity) with { TransactionId = "legacy-txn" };
        await committer.AppendAsync(legacy, default);

        Assert.Null(await committer.ReadStateAsync(Stream(s_identity), default));

        // Unversioned legacy observations never leak into the versioned recovery input ...
        Assert.Empty(await committer.QueryAsync(Query(s_identity), default));
        // ... but they are still conservatively discoverable and must be verified before a clean first write.
        Assert.Equal([legacy], await committer.QueryUnversionedLegacyAsync(Query(s_identity), default));
        Assert.Equal([legacy], await committer.ListByLabelAsync(s_identity.ProjectName, s_identity.PipelineId, Label, default));
        Assert.True(BatchEvidenceCommitRules.RequiresLegacyVerification(
            await committer.QueryUnversionedLegacyAsync(Query(s_identity), default)));
        Assert.False(BatchEvidenceCommitRules.RequiresLegacyVerification(
            await committer.QueryUnversionedLegacyAsync(Query(s_identity, attempt: 2), default)));

        var result = await committer.CommitAsync(Commit(s_identity, 0, "key-1"), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
        Assert.Equal(1, result.Version);
        var state = await committer.ReadStateAsync(Stream(s_identity), default);
        Assert.Equal(1, state!.Version);
        Assert.Equal(Evidence(s_identity), state.Evidence);
        Assert.Equal([Evidence(s_identity)], await committer.QueryAsync(Query(s_identity), default));
        Assert.Equal([legacy], await committer.QueryUnversionedLegacyAsync(Query(s_identity), default));
        Assert.Equal([legacy, Evidence(s_identity)],
            await committer.ListByLabelAsync(s_identity.ProjectName, s_identity.PipelineId, Label, default));
        Assert.Equal(2, committer.Snapshot().Count);

        // Appending legacy (unversioned) observations after a commit never moves the version.
        await committer.AppendAsync(legacy, default);
        Assert.Equal(1, (await committer.ReadStateAsync(Stream(s_identity), default))!.Version);
        Assert.Equal([Evidence(s_identity)], await committer.QueryAsync(Query(s_identity), default));
        Assert.Equal(2, (await committer.QueryUnversionedLegacyAsync(Query(s_identity), default)).Count);
        Assert.Equal(3, (await committer.ListByLabelAsync(
            s_identity.ProjectName, s_identity.PipelineId, Label, default)).Count);
    }

    [Fact]
    public async Task Commit_WithInconsistentIdentity_IsRejected_NoStateChange()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var commit = Commit(s_identity, 0, "key-1");
        var bad = commit with { Batch = commit.Batch with { Label = "lw_other" } };

        var result = await committer.CommitAsync(bad, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, result.ConflictCode);
        Assert.Null(await committer.ReadStateAsync(Stream(s_identity), default));
        Assert.Empty(committer.Snapshot());

        var badFormat = commit with { FormatVersion = 2 };
        var format = await committer.CommitAsync(badFormat, default);
        Assert.Equal(BatchEvidenceCommitCodes.FormatUnsupported, format.ConflictCode);
        Assert.Empty(committer.Snapshot());
    }

    [Fact]
    public async Task Commit_HonoursCancellation_WithoutStateChange()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => committer.CommitAsync(Commit(s_identity, 0, "key-1"), cancelled.Token));
        Assert.Null(await committer.ReadStateAsync(Stream(s_identity), default));
        Assert.Empty(committer.Snapshot());
    }

    [Fact]
    public void NoAtomicCapability_IsConservative_UnavailableResultNeverAuthorisesTwoStepFallback()
    {
        object storeOnly = new InMemoryBatchEvidenceStore();
        Assert.False(storeOnly is IBatchEvidenceCommitter);

        var unavailable = BatchEvidenceCommitRules.Unavailable(knownVersion: 3);
        Assert.Equal(BatchEvidenceCommitOutcome.Unavailable, unavailable.Outcome);
        Assert.Equal(3, unavailable.Version);
        Assert.Equal(BatchEvidenceCommitCodes.Unavailable, unavailable.ConflictCode);
    }

    [Fact]
    public void NewCommitDtos_RoundTripJson_WithBothProfiles()
    {
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };
        var result = new BatchEvidenceCommitResult
        {
            Outcome = BatchEvidenceCommitOutcome.Conflict,
            Version = 4,
            ConflictCode = BatchEvidenceCommitCodes.VersionConflict
        };
        var query = Query(s_identity, attempt: 2, digest: Digest);
        Assert.Equal(result, System.Text.Json.JsonSerializer.Deserialize<BatchEvidenceCommitResult>(
            System.Text.Json.JsonSerializer.Serialize(result, options), options));
        Assert.Equal(query, System.Text.Json.JsonSerializer.Deserialize<BatchEvidenceQuery>(
            System.Text.Json.JsonSerializer.Serialize(query, options), options));
    }

    [Fact]
    public async Task CCallSiteExample_CompilesAndRuns_FirstCommitAndStaleDecisionRejected()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        object store = committer;
        var target = Target(s_identity);

        var first = await RegisterInitialObservationAsync(
            store, s_identity, target, Batch(), Evidence(s_identity), "obs-initial-1", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, first.Outcome);
        Assert.Equal(1, first.Version);

        object plainStore = new InMemoryBatchEvidenceStore();
        var unavailable = await RegisterInitialObservationAsync(
            plainStore, s_identity, target, Batch(), Evidence(s_identity), "obs-initial-1", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Unavailable, unavailable.Outcome);

        var state = await committer.ReadStateAsync(Stream(s_identity), default);
        var decision = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.CommitProgress, ReasonCode = "evidence_verified",
            EvidenceVersion = state!.Version
        };
        var bound = decision.BindTo(state);
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, Stream(s_identity), state, RecoveryNextAction.CommitProgress));

        var next = await CommitWithDecisionAsync(store, s_identity, target, Batch(BatchStage.Verified),
            Evidence(s_identity, attempt: 2, stage: BatchEvidenceStage.Verified), bound,
            RecoveryNextAction.CommitProgress, "obs-progress-2", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, next.Outcome);
        Assert.Equal(2, next.Version);

        var stale = await CommitWithDecisionAsync(store, s_identity, target, Batch(BatchStage.Verified),
            Evidence(s_identity, attempt: 3, stage: BatchEvidenceStage.Verified), bound,
            RecoveryNextAction.CommitProgress, "obs-progress-3", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, stale.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.VersionConflict, stale.ConflictCode);
        Assert.Equal(2, stale.Version);
    }

    [Fact]
    public void TrustedTarget_IsDerivedFromConfig_NotFromTheLogicalPipelineName()
    {
        var target = Target(s_identity);
        Assert.Equal(LogicalTableName, s_identity.TableName);
        Assert.Equal(PhysicalTargetTable, target.TargetTable);
        Assert.NotEqual(s_identity.TableName, target.TargetTable);
        Assert.Equal(TablePlan.Create(s_config, s_table).Identity.TargetKey, s_identity.TargetKey);
        Assert.Equal(s_identity.TargetKey, target.TargetKey);
        Assert.Equal(64, s_identity.TargetKey.Length);
        Assert.Equal(64, s_otherTargetKey.Length);
        Assert.NotEqual(s_identity.TargetKey, s_otherTargetKey);
        Assert.Equal("doris-a", target.TargetInstance);
        Assert.Equal("ods_mfg", target.TargetDatabase);
        Assert.Equal(1, target.FormatVersion);
        Assert.Null(BatchEvidenceCommitRules.ValidateCommit(Commit(s_identity, 0, "key-1")));
    }

    [Fact]
    public async Task Commit_WithWrongPhysicalTarget_IsRejected_NoStateChange()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var otherTargetKey = s_otherTargetKey;
        Assert.NotEqual(s_identity.TargetKey, otherTargetKey);
        var commit = Commit(s_identity, 0, "key-1");
        var wrong = new[]
        {
            commit with { ExpectedTarget = commit.ExpectedTarget with { TargetInstance = "other-instance" } },
            commit with { ExpectedTarget = commit.ExpectedTarget with { TargetDatabase = "other_db" } },
            commit with { ExpectedTarget = commit.ExpectedTarget with { TargetTable = s_identity.TableName } },
            commit with { ExpectedTarget = commit.ExpectedTarget with { TargetKey = otherTargetKey } },
            commit with { Evidence = commit.Evidence with { TargetInstance = "other-instance" } },
            commit with { Evidence = commit.Evidence with { TargetDatabase = "other_db" } },
            commit with { Evidence = commit.Evidence with { TargetTable = s_identity.TableName } },
            commit with { Evidence = commit.Evidence with { TargetKey = otherTargetKey } }
        };

        foreach (var bad in wrong)
        {
            var result = await committer.CommitAsync(bad, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
            Assert.Equal(BatchEvidenceCommitCodes.IdentityMismatch, result.ConflictCode);
            Assert.Equal(0, result.Version);
            Assert.Null(await committer.ReadStateAsync(Stream(s_identity), default));
            Assert.Empty(await committer.QueryAsync(Query(s_identity), default));
            Assert.Empty(committer.Snapshot());
        }

        var applied = await committer.CommitAsync(commit, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, applied.Outcome);
        Assert.Equal(1, applied.Version);
    }

    [Fact]
    public async Task ConsumerBoundary_InitialRegistration_IsRejectedOnAnExistingStream()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var target = Target(s_identity);
        var first = await RegisterInitialObservationAsync(
            committer, s_identity, target, Batch(), Evidence(s_identity), "obs-init-1", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, first.Outcome);
        Assert.Equal(1, first.Version);

        var again = await RegisterInitialObservationAsync(
            committer, s_identity, target, Batch(), Evidence(s_identity, attempt: 2), "obs-init-2", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, again.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.DecisionStaleOrMismatched, again.ConflictCode);
        Assert.Equal(1, again.Version);
        Assert.Equal(1, (await committer.ReadStateAsync(Stream(s_identity), default))!.Version);
        Assert.Single(await committer.QueryAsync(Query(s_identity), default));
    }

    [Fact]
    public async Task ConsumerBoundary_InitialRegistration_RequiresLegacyVerification()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var legacy = Evidence(s_identity) with { TransactionId = "legacy-txn" };
        await committer.AppendAsync(legacy, default);

        var result = await RegisterInitialObservationAsync(
            committer, s_identity, Target(s_identity), Batch(), Evidence(s_identity), "obs-init-after-legacy", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.LegacyEvidenceUnverified, result.ConflictCode);
        Assert.Equal(0, result.Version);
        Assert.Null(await committer.ReadStateAsync(Stream(s_identity), default));
        Assert.Empty(await committer.QueryAsync(Query(s_identity), default));
        Assert.Equal([legacy], await committer.QueryUnversionedLegacyAsync(Query(s_identity), default));
    }

    [Fact]
    public async Task ConsumerBoundary_CrossStreamDecision_IsRejected()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var target = Target(s_identity);
        var first = await RegisterInitialObservationAsync(
            committer, s_identity, target, Batch(), Evidence(s_identity), "obs-a-1", default);
        Assert.Equal(1, first.Version);
        var stateA = await committer.ReadStateAsync(Stream(s_identity), default);
        var boundA = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.CommitProgress, ReasonCode = "evidence_verified",
            EvidenceVersion = stateA!.Version
        }.BindTo(stateA);

        // A different stream on the second real TablePlan target: distinct ProjectName, MappingHash and
        // genuine different SHA-256 TargetKey.
        var other = s_otherTargetIdentity with { ProjectName = "other", MappingHash = "map-hash-02" };
        var otherTarget = Target(other);
        Assert.NotEqual(s_identity.TargetKey, other.TargetKey);
        Assert.Equal(s_otherTargetKey, other.TargetKey);
        var seedOther = await RegisterInitialObservationAsync(
            committer, other, otherTarget, Batch(), Evidence(other), "obs-b-1", default);
        Assert.Equal(1, seedOther.Version);

        // Stream B is also at Version 1, so the version number alone matches; the bound stream identity does not.
        var foreign = await CommitWithDecisionAsync(committer, other, otherTarget, Batch(BatchStage.Verified),
            Evidence(other, attempt: 2, stage: BatchEvidenceStage.Verified), boundA,
            RecoveryNextAction.CommitProgress, "obs-b-2", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, foreign.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.DecisionStaleOrMismatched, foreign.ConflictCode);
        Assert.Equal(1, foreign.Version);
        Assert.Equal(1, (await committer.ReadStateAsync(Stream(other), default))!.Version);
        Assert.Single(await committer.QueryAsync(Query(other), default));
    }

    [Fact]
    public async Task ConsumerBoundary_ExistingDecision_WithoutCommittedState_IsRejected()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var phantomState = new BatchEvidenceCommittedState
        {
            Stream = Stream(s_identity),
            Version = 77,
            Evidence = Evidence(s_identity),
            Batch = Batch(),
            CommittedAtUtc = s_at
        };
        var bound = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.CommitProgress, ReasonCode = "evidence_verified", EvidenceVersion = 77
        }.BindTo(phantomState);

        var result = await CommitWithDecisionAsync(committer, s_identity, Target(s_identity),
            Batch(BatchStage.Verified), Evidence(s_identity, attempt: 2, stage: BatchEvidenceStage.Verified), bound,
            RecoveryNextAction.CommitProgress, "obs-empty-1", default);

        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.DecisionStaleOrMismatched, result.ConflictCode);
        Assert.Equal(0, result.Version);
        Assert.Null(await committer.ReadStateAsync(Stream(s_identity), default));
        Assert.Empty(committer.Snapshot());
    }

    [Fact]
    public async Task ConsumerBoundary_DecisionForAnotherAction_IsRejected()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var target = Target(s_identity);
        var first = await RegisterInitialObservationAsync(
            committer, s_identity, target, Batch(), Evidence(s_identity), "obs-action-1", default);
        Assert.Equal(1, first.Version);
        var state = await committer.ReadStateAsync(Stream(s_identity), default);
        var recheck = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.Recheck, ReasonCode = "dispatch_unknown", EvidenceVersion = state!.Version
        }.BindTo(state);
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(recheck, state));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            recheck, Stream(s_identity), state, RecoveryNextAction.CommitProgress));

        var result = await CommitWithDecisionAsync(committer, s_identity, target, Batch(BatchStage.Verified),
            Evidence(s_identity, attempt: 2, stage: BatchEvidenceStage.Verified), recheck,
            RecoveryNextAction.CommitProgress, "obs-action-2", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.DecisionStaleOrMismatched, result.ConflictCode);
        Assert.Equal(1, result.Version);
        Assert.Equal(1, (await committer.ReadStateAsync(Stream(s_identity), default))!.Version);
    }

    [Fact]
    public async Task ConsumerBoundary_InvalidBoundDecision_IsRejected()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var target = Target(s_identity);
        var first = await RegisterInitialObservationAsync(
            committer, s_identity, target, Batch(), Evidence(s_identity), "obs-invalid-1", default);
        Assert.Equal(1, first.Version);
        var state = await committer.ReadStateAsync(Stream(s_identity), default);
        var bound = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.CommitProgress, ReasonCode = "evidence_verified",
            EvidenceVersion = state!.Version
        }.BindTo(state);

        var invalid = new BoundRecoveryDecision?[]
        {
            null,
            bound with { FormatVersion = 2 },
            bound with { Decision = bound.Decision with { NextAction = (RecoveryNextAction)999 } },
            bound with { Decision = bound.Decision with { ReasonCode = " " } },
            bound with { Decision = bound.Decision with { EvidenceVersion = null } }
        };

        foreach (var bad in invalid)
        {
            var result = await CommitWithDecisionAsync(committer, s_identity, target, Batch(BatchStage.Verified),
                Evidence(s_identity, attempt: 2, stage: BatchEvidenceStage.Verified), bad,
                RecoveryNextAction.CommitProgress, "obs-invalid-2", default);
            Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
            Assert.Equal(BatchEvidenceCommitCodes.DecisionStaleOrMismatched, result.ConflictCode);
            Assert.Equal(1, result.Version);
            Assert.Equal(1, (await committer.ReadStateAsync(Stream(s_identity), default))!.Version);
        }

        Assert.Single(await committer.QueryAsync(Query(s_identity), default));
        Assert.Single(committer.Snapshot());
    }

    [Theory]
    [InlineData(RecoveryProhibition.None, true)]
    [InlineData(RecoveryProhibition.AdvanceWatermark, false)]
    [InlineData(RecoveryProhibition.ForceSuccess, false)]
    [InlineData(RecoveryProhibition.Resend, true)]
    public async Task ConsumerBoundary_CommitProgress_RespectsWatermarkAndForceSuccessProhibitions_Only(
        RecoveryProhibition prohibitions, bool allowed)
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var initial = await RegisterInitialObservationAsync(
            committer, s_identity, Target(s_identity), Batch(), Evidence(s_identity), "obs-progress-initial", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, initial.Outcome);
        Assert.Equal(1, initial.Version);

        var state = await committer.ReadStateAsync(Stream(s_identity), default);
        Assert.NotNull(state);
        var current = state!;
        Assert.Equal(1, current.Version);
        var historyBefore = await committer.QueryAsync(Query(s_identity), default);
        var snapshotBefore = committer.Snapshot();
        var bound = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.CommitProgress,
            ReasonCode = "evidence_verified",
            Prohibitions = prohibitions,
            EvidenceVersion = current.Version
        }.BindTo(current);

        // Positive controls: None and the unrelated Resend prohibition authorize CommitProgress.
        // Negative cases: AdvanceWatermark and ForceSuccess explicitly forbid it.
        Assert.Equal(allowed, RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, Stream(s_identity), current, RecoveryNextAction.CommitProgress));
        Assert.Equal(allowed, BatchEvidenceCommitRules.IsDecisionAuthorized(
            bound, Stream(s_identity), current, RecoveryNextAction.CommitProgress));

        var nextBatch = Batch(BatchStage.Verified);
        var nextEvidence = Evidence(s_identity, attempt: 2, stage: BatchEvidenceStage.Verified);
        var result = await CommitWithDecisionAsync(committer, s_identity, Target(s_identity), nextBatch,
            nextEvidence, bound, RecoveryNextAction.CommitProgress, "obs-progress-next", default);

        if (!allowed)
        {
            await AssertRejectedWithoutSideEffectsAsync(committer, current, historyBefore, snapshotBefore, result);
            return;
        }

        Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
        Assert.Null(result.ConflictCode);
        Assert.Equal(2, result.Version);
        var stateAfter = await committer.ReadStateAsync(Stream(s_identity), default);
        Assert.Equal(2, stateAfter!.Version);
        Assert.Equal(nextEvidence, stateAfter.Evidence);
        Assert.Equal(nextBatch.Stage, stateAfter.Batch.Stage);
        Assert.Equal(2, (await committer.QueryAsync(Query(s_identity), default)).Count);
        Assert.Equal(2, committer.Snapshot().Count);
    }

    [Fact]
    public async Task ConsumerBoundary_InitialRegistration_WithoutDecision_IsApplied_OnAFreshStream()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        Assert.True(RecoveryDecisionBindingRules.IsInitialRegistrationAllowed(null));
        Assert.Null(await committer.ReadStateAsync(Stream(s_identity), default));

        var evidence = Evidence(s_identity);
        var result = await RegisterInitialObservationAsync(
            committer, s_identity, Target(s_identity), Batch(), evidence, "obs-first-pure", default);

        Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
        Assert.Null(result.ConflictCode);
        Assert.Equal(1, result.Version);
        var state = await committer.ReadStateAsync(Stream(s_identity), default);
        Assert.NotNull(state);
        Assert.Equal(1, state!.Version);
        Assert.Equal(evidence, state.Evidence);
        Assert.Equal([evidence], await committer.QueryAsync(Query(s_identity), default));
        Assert.Single(committer.Snapshot());
        Assert.Empty(await committer.QueryUnversionedLegacyAsync(Query(s_identity), default));
    }

    [Fact]
    public async Task ConsumerBoundary_SendOriginal_WithoutProhibitions_IsApplied_AfterPureInitialRegistration()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var initialEvidence = Evidence(s_identity);
        var initial = await RegisterInitialObservationAsync(
            committer, s_identity, Target(s_identity), Batch(), initialEvidence,
            "obs-send-original-initial", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, initial.Outcome);
        Assert.Equal(1, initial.Version);

        var state = await committer.ReadStateAsync(Stream(s_identity), default);
        Assert.NotNull(state);
        var bound = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.SendOriginal,
            ReasonCode = "never_sent",
            Prohibitions = RecoveryProhibition.None,
            EvidenceVersion = state!.Version
        }.BindTo(state);
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, Stream(s_identity), state, RecoveryNextAction.SendOriginal));

        var nextEvidence = Evidence(s_identity);
        var result = await CommitWithDecisionAsync(committer, s_identity, Target(s_identity), Batch(), nextEvidence,
            bound, RecoveryNextAction.SendOriginal, "obs-send-original-1", default);

        Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
        Assert.Null(result.ConflictCode);
        Assert.Equal(2, result.Version);
        var stateAfter = await committer.ReadStateAsync(Stream(s_identity), default);
        Assert.Equal(2, stateAfter!.Version);
        Assert.Equal(nextEvidence, stateAfter.Evidence);
        Assert.Equal([initialEvidence, nextEvidence], await committer.QueryAsync(Query(s_identity), default));
        Assert.Equal(2, committer.Snapshot().Count);
    }

    [Fact]
    public async Task ConsumerBoundary_SendOriginal_WithResendProhibition_IsRejected_NoStateChange()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var initial = await RegisterInitialObservationAsync(
            committer, s_identity, Target(s_identity), Batch(), Evidence(s_identity), "obs-resend-initial", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, initial.Outcome);
        Assert.Equal(1, initial.Version);

        var state = await committer.ReadStateAsync(Stream(s_identity), default);
        Assert.NotNull(state);
        var current = state!;
        var historyBefore = await committer.QueryAsync(Query(s_identity), default);
        var snapshotBefore = committer.Snapshot();
        var bound = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.SendOriginal,
            ReasonCode = "never_sent",
            Prohibitions = RecoveryProhibition.Resend,
            EvidenceVersion = current.Version
        }.BindTo(current);
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, Stream(s_identity), current, RecoveryNextAction.SendOriginal));

        var result = await CommitWithDecisionAsync(committer, s_identity, Target(s_identity), Batch(),
            Evidence(s_identity), bound, RecoveryNextAction.SendOriginal, "obs-resend-1", default);

        await AssertRejectedWithoutSideEffectsAsync(committer, current, historyBefore, snapshotBefore, result);
        Assert.Equal(1, (await committer.ReadStateAsync(Stream(s_identity), default))!.Version);
        Assert.Single(await committer.QueryAsync(Query(s_identity), default));
        Assert.Single(committer.Snapshot());
    }

    [Fact]
    public async Task ConsumerBoundary_Recheck_WithAllKnownProhibitions_IsStillAuthorized_AndApplied()
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var initial = await RegisterInitialObservationAsync(
            committer, s_identity, Target(s_identity), Batch(), Evidence(s_identity), "obs-recheck-initial", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, initial.Outcome);
        Assert.Equal(1, initial.Version);

        var state = await committer.ReadStateAsync(Stream(s_identity), default);
        Assert.NotNull(state);
        var current = state!;
        var allKnown = RecoveryProhibition.Resend |
                       RecoveryProhibition.AdvanceWatermark |
                       RecoveryProhibition.AcknowledgeSourceLog |
                       RecoveryProhibition.PurgeSourceLog |
                       RecoveryProhibition.RefreshDownstream |
                       RecoveryProhibition.ReplaceTargetPartition |
                       RecoveryProhibition.DeleteEvidence |
                       RecoveryProhibition.ForceSuccess;
        Assert.Equal(0xFF, (int)allKnown);
        Assert.False(RecoveryDecisionBindingRules.HasUnknownProhibitions(allKnown));
        var bound = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.Recheck,
            ReasonCode = "dispatch_unknown",
            Prohibitions = allKnown,
            ManualReviewRequired = false,
            EvidenceVersion = current.Version
        }.BindTo(current);

        // The read-only action is not blanket-blocked by known write/resend prohibitions.
        Assert.False(RecoveryDecisionBindingRules.IsActionProhibited(RecoveryNextAction.Recheck, allKnown));
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, Stream(s_identity), current, RecoveryNextAction.Recheck));

        var nextEvidence = Evidence(s_identity, attempt: 2);
        var result = await CommitWithDecisionAsync(committer, s_identity, Target(s_identity), Batch(), nextEvidence,
            bound, RecoveryNextAction.Recheck, "obs-recheck-1", default);

        Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
        Assert.Null(result.ConflictCode);
        Assert.Equal(2, result.Version);
        var stateAfter = await committer.ReadStateAsync(Stream(s_identity), default);
        Assert.Equal(2, stateAfter!.Version);
        Assert.Equal(nextEvidence, stateAfter.Evidence);
        Assert.Equal(2, (await committer.QueryAsync(Query(s_identity), default)).Count);
        Assert.Equal(2, committer.Snapshot().Count);
    }

    [Theory]
    [InlineData(RecoveryNextAction.CommitProgress, RecoveryProhibition.AdvanceWatermark)]
    [InlineData(RecoveryNextAction.SendOriginal, RecoveryProhibition.Resend)]
    [InlineData(RecoveryNextAction.CommitProgress, (RecoveryProhibition)(1 << 8))]
    [InlineData(RecoveryNextAction.Recheck, (RecoveryProhibition)(1 << 8))]
    public async Task ConsumerBoundary_ConflictingOrUnknownProhibition_FromDirectOrJson_IsRejected_ThenLegalDecisionApplies(
        RecoveryNextAction nextAction, RecoveryProhibition prohibitions)
    {
        var committer = new InMemoryBatchEvidenceCommitter();
        var initial = await RegisterInitialObservationAsync(
            committer, s_identity, Target(s_identity), Batch(), Evidence(s_identity),
            "obs-contradiction-initial", default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, initial.Outcome);
        Assert.Equal(1, initial.Version);

        var stateBefore = await committer.ReadStateAsync(Stream(s_identity), default);
        Assert.NotNull(stateBefore);
        var current = stateBefore!;
        Assert.Equal(1, current.Version);
        var historyBefore = await committer.QueryAsync(Query(s_identity), default);
        var snapshotBefore = committer.Snapshot();

        var decision = new RecoveryDecision
        {
            NextAction = nextAction,
            ReasonCode = "contradictory_or_unknown_prohibition",
            Prohibitions = prohibitions,
            EvidenceVersion = current.Version
        };
        var bound = decision.BindTo(current);
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(bound, current));
        Assert.True(RecoveryDecisionBindingRules.IsActionProhibited(nextAction, prohibitions));
        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            bound, Stream(s_identity), current, nextAction));

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var deserialized = JsonSerializer.Deserialize<BoundRecoveryDecision>(
            JsonSerializer.Serialize(bound, options), options);
        Assert.NotNull(deserialized);
        Assert.Equal(bound, deserialized);
        Assert.Equal(prohibitions, deserialized!.Decision.Prohibitions);
        Assert.Equal(nextAction, deserialized.Decision.NextAction);
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionCurrent(deserialized, current));

        var attempt = nextAction == RecoveryNextAction.SendOriginal ? 1 : 2;
        var nextBatch = Batch();
        var nextEvidence = Evidence(s_identity, attempt: attempt);
        const string observationId = "obs-contradiction-retry";

        // Both the directly constructed and the JSON-deserialized bound decision are rejected with no
        // side effects: Conflict + DecisionStaleOrMismatched, version still 1, all three views unchanged.
        foreach (var candidate in new[] { bound, deserialized })
        {
            var rejected = await CommitWithDecisionAsync(committer, s_identity, Target(s_identity), nextBatch,
                nextEvidence, candidate, nextAction, observationId, default);
            await AssertRejectedWithoutSideEffectsAsync(committer, current, historyBefore, snapshotBefore, rejected);
        }

        // Same stream, same unchanged v1 state, and the same observationId (hence the same idempotency key)
        // as the rejected calls: a legal prohibition-free decision must still apply to v2. This proves the
        // rejected calls neither advanced the version nor poisoned the idempotency key.
        var legal = new RecoveryDecision
        {
            NextAction = nextAction,
            ReasonCode = "prohibition_cleared",
            Prohibitions = RecoveryProhibition.None,
            EvidenceVersion = current.Version
        }.BindTo(current);
        Assert.True(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            legal, Stream(s_identity), current, nextAction));

        var applied = await CommitWithDecisionAsync(committer, s_identity, Target(s_identity), nextBatch,
            nextEvidence, legal, nextAction, observationId, default);

        Assert.Equal(BatchEvidenceCommitOutcome.Applied, applied.Outcome);
        Assert.Null(applied.ConflictCode);
        Assert.Equal(2, applied.Version);
        var stateAfter = await committer.ReadStateAsync(Stream(s_identity), default);
        Assert.Equal(2, stateAfter!.Version);
        Assert.Equal(nextEvidence, stateAfter.Evidence);
        Assert.Equal(nextBatch.Stage, stateAfter.Batch.Stage);
        Assert.Equal(2, (await committer.QueryAsync(Query(s_identity), default)).Count);
        Assert.Equal(2, committer.Snapshot().Count);
    }

    /// <summary>
    /// Pure first registration: no decision exists yet. Allowed only for a stream without a committed state;
    /// unversioned legacy observations must be verified first. The trusted expected target and the stable
    /// logical observation id are supplied by the caller; the key is derived from the logical observation.
    /// </summary>
    private static async Task<BatchEvidenceCommitResult> RegisterInitialObservationAsync(
        object store, PipelineIdentity identity, BatchEvidenceTarget expectedTarget, TransferBatch batch,
        BatchEvidence evidence, string observationId, CancellationToken ct)
    {
        // No atomic capability: stop; never emulate the commit with AppendAsync + RecordBatchAsync.
        if (store is not IBatchEvidenceCommitter committer)
        {
            return BatchEvidenceCommitRules.Unavailable();
        }

        var stream = BatchEvidenceStream.For(identity, evidence.Label);
        var state = await committer.ReadStateAsync(stream, ct);
        if (!RecoveryDecisionBindingRules.IsInitialRegistrationAllowed(state))
        {
            return new BatchEvidenceCommitResult
            {
                Outcome = BatchEvidenceCommitOutcome.Conflict,
                Version = state?.Version ?? 0,
                ConflictCode = BatchEvidenceCommitCodes.DecisionStaleOrMismatched
            };
        }

        var legacy = await committer.QueryUnversionedLegacyAsync(Query(identity), ct);
        if (BatchEvidenceCommitRules.RequiresLegacyVerification(legacy))
        {
            return new BatchEvidenceCommitResult
            {
                Outcome = BatchEvidenceCommitOutcome.Conflict,
                Version = 0,
                ConflictCode = BatchEvidenceCommitCodes.LegacyEvidenceUnverified
            };
        }

        return await committer.CommitAsync(new BatchEvidenceCommit
        {
            Identity = identity,
            Batch = batch,
            Evidence = evidence,
            ExpectedTarget = expectedTarget,
            ExpectedVersion = state?.Version ?? 0,
            IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(
                evidence.Label, evidence.Attempt, observationId)
        }, ct);
    }

    /// <summary>
    /// Execute an already bound <see cref="BoundRecoveryDecision"/>: the consumer verifies the received
    /// binding as-is (never constructing or rebinding it from the current state) and never lets a missing
    /// state approve an existing decision. A stale binding on the same stream is a version conflict; a
    /// foreign stream, missing state, unauthorized action or invalid binding is a stale-or-mismatched conflict.
    /// </summary>
    private static async Task<BatchEvidenceCommitResult> CommitWithDecisionAsync(
        object store, PipelineIdentity identity, BatchEvidenceTarget expectedTarget, TransferBatch batch,
        BatchEvidence evidence, BoundRecoveryDecision? boundDecision, RecoveryNextAction requiredAction,
        string observationId, CancellationToken ct)
    {
        // No atomic capability: stop; never emulate the commit with AppendAsync + RecordBatchAsync.
        if (store is not IBatchEvidenceCommitter committer)
        {
            return BatchEvidenceCommitRules.Unavailable();
        }

        var stream = BatchEvidenceStream.For(identity, evidence.Label);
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
            return new BatchEvidenceCommitResult
            {
                Outcome = BatchEvidenceCommitOutcome.Conflict,
                Version = state?.Version ?? 0,
                ConflictCode = BatchEvidenceCommitCodes.DecisionStaleOrMismatched
            };
        }

        return await committer.CommitAsync(new BatchEvidenceCommit
        {
            Identity = identity,
            Batch = batch,
            Evidence = evidence,
            ExpectedTarget = expectedTarget,
            ExpectedVersion = state!.Version,
            IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(
                evidence.Label, evidence.Attempt, observationId)
        }, ct);
    }

    /// <summary>
    /// A decision rejected before commit must literally change nothing: same Conflict code, same version,
    /// same committed state, same versioned query result, same audit snapshot and no legacy observations.
    /// </summary>
    private static async Task AssertRejectedWithoutSideEffectsAsync(
        InMemoryBatchEvidenceCommitter committer,
        BatchEvidenceCommittedState stateBefore,
        IReadOnlyList<BatchEvidence> historyBefore,
        IReadOnlyList<BatchEvidence> snapshotBefore,
        BatchEvidenceCommitResult result)
    {
        Assert.Equal(BatchEvidenceCommitOutcome.Conflict, result.Outcome);
        Assert.Equal(BatchEvidenceCommitCodes.DecisionStaleOrMismatched, result.ConflictCode);
        Assert.Equal(stateBefore.Version, result.Version);

        var stateAfter = await committer.ReadStateAsync(Stream(s_identity), default);
        Assert.Equal(stateBefore, stateAfter);
        Assert.Equal(stateBefore.Version, stateAfter!.Version);
        Assert.Equal(historyBefore, await committer.QueryAsync(Query(s_identity), default));
        Assert.Equal(snapshotBefore, committer.Snapshot());
        Assert.Empty(await committer.QueryUnversionedLegacyAsync(Query(s_identity), default));
    }

    private static BatchEvidenceTarget Target(PipelineIdentity identity)
    {
        // FromConfig (R4, 01) verifies the identity against the real TablePlan. Pick the plan whose genuine
        // TargetKey the identity carries and pass the identity's own project/table/pipeline so that, for
        // example, Independent.cs's `s_identity with { PipelineId = "other" }` stays a valid planned identity.
        var config = string.Equals(identity.TargetKey, s_otherTargetKey, StringComparison.Ordinal)
            ? s_otherTargetConfig
            : s_config;
        var table = s_table with { Name = identity.TableName, PipelineId = identity.PipelineId };
        return BatchEvidenceTarget.FromConfig(identity, config with { ProjectName = identity.ProjectName }, table);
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

    private static BatchEvidence Evidence(PipelineIdentity identity, int attempt = 1,
        BatchEvidenceStage stage = BatchEvidenceStage.Observed)
    {
        var target = Target(identity);
        return new BatchEvidence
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
    }

    private static BatchEvidenceCommit Commit(PipelineIdentity identity, long expectedVersion, string key,
        int attempt = 1, BatchStage batchStage = BatchStage.Dispatched,
        BatchEvidenceStage evidenceStage = BatchEvidenceStage.Observed) => new()
    {
        Identity = identity,
        Batch = Batch(batchStage),
        Evidence = Evidence(identity, attempt, evidenceStage),
        ExpectedTarget = Target(identity),
        ExpectedVersion = expectedVersion,
        IdempotencyKey = key
    };
}
