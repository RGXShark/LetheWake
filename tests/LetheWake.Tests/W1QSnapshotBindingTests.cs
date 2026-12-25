using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// 08-Q independent W1-01 tests, written against the frozen P1 trusted entry
/// (<see cref="ExecutionSnapshot"/>, <see cref="ExecutionPlanBinding"/>,
/// <see cref="ExecutionBindingRules.Check"/>).
///
/// They exercise the real Core entry, not the old low-level (identity, config, table) mix: every identity,
/// expected target, target scope, stream and binding reference comes from one ExecutionSnapshot binding.
/// The original low-level counterexample (old identity + new config/table + old evidence => Applied) is kept
/// as read-only evidence in artifacts/w0-review-r4 and in OUT/08/w1-01-before (before.trx), never as an
/// assertion in this candidate-green suite.
/// </summary>
public sealed class W1QSnapshotBindingTests
{
    private const string Label = "lw_w1q_0123456789abcdef0123456789abcdef_0123456789abcdef_4_0123456789abcdef";
    private const string Digest = "3b5acd5cefcd6e5b5a59813cc099bbe2f12112b4a43ea4fc6621689f32af9863";
    private static readonly DateTimeOffset s_at = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
    private static readonly BatchRange s_range = new()
    {
        Split = "split-4",
        Ordinal = 4,
        ExpectedRows = 50000,
        SourceRowEnd = 200000
    };

    // -----------------------------------------------------------------------------------------------------
    // 1. Same-source success through the single trusted entry.
    // -----------------------------------------------------------------------------------------------------
    [Fact]
    public async Task W1Q01_TrustedSnapshot_SameSource_CommitApplies()
    {
        var demo = LoadPluginDemoText();
        var config = ConfigDocument.Parse(demo.Text, demo.Path);
        var table = Assert.Single(config.Tables);
        var snapshot = ExecutionSnapshot.Create(config);
        var binding = snapshot.Bind(table.Name);

        Assert.Equal(1, snapshot.TableCount);
        Assert.Equal(table.Name, Assert.Single(snapshot.TableNames));
        Assert.Same(snapshot, binding.Snapshot);
        Assert.Equal(binding.TableName, binding.Identity.TableName);

        // Compatibility: the frozen snapshot derives exactly the same old plan values (no hash change).
        var legacyPlan = TablePlan.Create(config, table);
        Assert.Equal(legacyPlan.Identity, binding.Identity);
        Assert.Equal(legacyPlan.SourceKey, binding.SourceKey);
        Assert.Equal(BatchEvidenceTarget.FromConfig(legacyPlan.Identity, config, table), binding.ExpectedTarget);
        Assert.Equal(ExecutionBindingVerdict.Same,
            binding.Check(ExecutionBindingReference.FromIdentity(binding.Identity, binding.ExpectedTarget)).Verdict);

        var store = new InMemoryBatchEvidenceCommitter();
        var commit = CommitFor(binding);
        Assert.Null(BatchEvidenceCommitRules.ValidateCommit(commit));
        var result = await store.CommitAsync(commit, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
        Assert.Equal(1, result.Version);

        var state = await store.ReadStateAsync(binding.Stream(Label), default);
        Assert.NotNull(state);
        Assert.Equal(1, state!.Version);
        Assert.Equal(binding.Stream(Label), state.Stream);
        Assert.Equal(commit.Evidence, state.Evidence);
        Assert.Single(await store.QueryAsync(QueryFor(binding), default));
    }

    // -----------------------------------------------------------------------------------------------------
    // 2. Cross-directory rejection (same TargetKey!) and the zero-side-effect rejected path.
    // -----------------------------------------------------------------------------------------------------
    [Fact]
    public async Task W1Q01_CrossDirectory_OldReferenceMismatch_AndRejectedDispatchHasZeroSideEffects()
    {
        var demo = LoadPluginDemoText();
        var cfg1 = ConfigDocument.Parse(demo.Text, demo.Path);
        var cfg2 = ConfigDocument.Parse(demo.Text.Replace("./output", "./another-output"), demo.Path);
        var a = ExecutionSnapshot.Create(cfg1).Bind(0);
        var b = ExecutionSnapshot.Create(cfg2).Bind(0);

        Assert.Equal(a.TargetKey, b.TargetKey);
        Assert.NotEqual(a.MappingHash, b.MappingHash);
        Assert.NotEqual(a.TargetScope, b.TargetScope);

        var oldReference = ExecutionBindingReference.FromIdentity(a.Identity, a.ExpectedTarget);
        var check = b.Check(oldReference);
        Assert.Equal(ExecutionBindingVerdict.Mismatch, check.Verdict);
        Assert.True(check.IsMismatch);
        Assert.Equal(ExecutionBindingCodes.MappingMismatch, check.Code);
        Assert.False(check.IsSame);

        var store = new InMemoryBatchEvidenceCommitter();
        var putCalls = 0;

        async Task<bool> TryDispatchAsync(ExecutionPlanBinding current, ExecutionBindingReference persisted)
        {
            // The trusted check gates the dispatch before any PUT or evidence commit exists.
            if (!current.Check(persisted).IsSame)
            {
                return false;
            }

            putCalls++;
            await store.CommitAsync(CommitFor(current), default);
            return true;
        }

        Assert.False(await TryDispatchAsync(b, oldReference));
        Assert.Equal(0, putCalls);
        Assert.Empty(store.Snapshot());
        Assert.Null(await store.ReadStateAsync(b.Stream(Label), default));
        Assert.Empty(await store.QueryAsync(QueryFor(b), default));

        // A same-source reference is NOT blocked by the rejection: the gate did not poison the stream.
        Assert.True(await TryDispatchAsync(
            b, ExecutionBindingReference.FromIdentity(b.Identity, b.ExpectedTarget)));
        Assert.Equal(1, putCalls);
        Assert.Equal(1, (await store.ReadStateAsync(b.Stream(Label), default))!.Version);
        Assert.Single(store.Snapshot());
    }

    // -----------------------------------------------------------------------------------------------------
    // 3. The config changes while the execution window is running: the original snapshot stays isolated.
    // -----------------------------------------------------------------------------------------------------
    [Fact]
    public async Task W1Q01_ConfigChangedDuringExecution_OriginalSnapshotStaysIsolated_AndReloadIsMismatch()
    {
        var demo = LoadPluginDemoText();
        var config = ConfigDocument.Parse(demo.Text, demo.Path);
        var snapshot = ExecutionSnapshot.Create(config);
        var binding = snapshot.Bind("orders");
        var beforeIdentity = binding.Identity;
        var beforeTarget = binding.ExpectedTarget;
        var beforeScope = binding.TargetScope;
        var beforeFingerprint = snapshot.SnapshotFingerprint;
        var beforeDirectory = snapshot.GetConfigCopy().Connections["audit"].Options.GetProperty("Directory").GetString();

        // Mutate the very caller objects the snapshot was created from (dict entry, JsonObject, list).
        config.Connections["audit"] = config.Connections["audit"] with
        {
            Options = JsonSerializer.SerializeToElement(new { Directory = "./another-output" })
        };
        config.DocumentV2!["Pipelines"]![0]!["TargetTable"] = "changed_target";
        config.Tables[0].Columns.Add("injected_column");
        config.Tables[0].PrimaryKeys.Clear();

        // The old binding continues to serve the frozen values it was created with.
        Assert.Equal(beforeIdentity, binding.Identity);
        Assert.Equal(beforeTarget, binding.ExpectedTarget);
        Assert.Equal(beforeScope, binding.TargetScope);
        Assert.Equal(beforeFingerprint, snapshot.SnapshotFingerprint);
        Assert.Equal(beforeIdentity, snapshot.Bind("orders").Identity);
        Assert.Equal(beforeDirectory,
            snapshot.GetConfigCopy().Connections["audit"].Options.GetProperty("Directory").GetString());
        Assert.DoesNotContain("injected_column", snapshot.GetTableCopy(0).Columns);

        // A reload is a new snapshot: the persisted old binding must be reviewed/rejected, never assumed.
        var reloadedBinding = ExecutionSnapshot.Create(config).Bind("orders");
        var check = reloadedBinding.Check(ExecutionBindingReference.FromIdentity(binding.Identity, binding.ExpectedTarget));
        Assert.Equal(ExecutionBindingVerdict.Mismatch, check.Verdict);
        Assert.Equal(ExecutionBindingCodes.MappingMismatch, check.Code);

        // The in-flight lease can still finish with its isolated old binding (no mid-window "refresh").
        var store = new InMemoryBatchEvidenceCommitter();
        var result = await store.CommitAsync(CommitFor(binding), default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
        Assert.Equal(1, (await store.ReadStateAsync(binding.Stream(Label), default))!.Version);
    }

    // -----------------------------------------------------------------------------------------------------
    // 4. Restart after a reload: old work is not lost just because the new stream is empty.
    // -----------------------------------------------------------------------------------------------------
    [Fact]
    public async Task W1Q01_RestartAfterReload_OldWorkIsMismatch_NotACleanFirstWrite()
    {
        var demo = LoadPluginDemoText();
        var oldBinding = ExecutionSnapshot.Create(ConfigDocument.Parse(demo.Text, demo.Path)).Bind(0);
        var store = new InMemoryBatchEvidenceCommitter();
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, (await store.CommitAsync(CommitFor(oldBinding), default)).Outcome);
        var oldState = await store.ReadStateAsync(oldBinding.Stream(Label), default);
        Assert.NotNull(oldState);

        var newBinding = ExecutionSnapshot.Create(
            ConfigDocument.Parse(demo.Text.Replace("./output", "./another-output"), demo.Path)).Bind(0);

        // The trap: the new stream (new MappingHash) reads null and would look like a "clean first write".
        Assert.Null(await store.ReadStateAsync(newBinding.Stream(Label), default));
        var byEvidence = newBinding.Check(ExecutionBindingReference.FromEvidence(oldState!.Evidence));
        Assert.Equal(ExecutionBindingVerdict.Mismatch, byEvidence.Verdict);
        Assert.Equal(ExecutionBindingCodes.MappingMismatch, byEvidence.Code);
        var byOldIdentity = newBinding.Check(
            ExecutionBindingReference.FromIdentity(oldBinding.Identity, oldBinding.ExpectedTarget));
        Assert.Equal(ExecutionBindingVerdict.Mismatch, byOldIdentity.Verdict);

        // Old work remains reachable through the pipeline history view: it is a signal, not current-stream state.
        var history = await store.ListByPipelineAsync(
            oldBinding.Identity.ProjectName, oldBinding.Identity.PipelineId, default);
        Assert.NotEmpty(history);
        Assert.Contains(history, e => e.MappingHash == oldBinding.MappingHash);

        // No PUT and no commit on the mismatch. The old stream and its single record are untouched.
        var putCalls = 0;
        if (byEvidence.IsSame)
        {
            putCalls++;
            await store.CommitAsync(CommitFor(newBinding), default);
        }

        Assert.Equal(0, putCalls);
        Assert.Null(await store.ReadStateAsync(newBinding.Stream(Label), default));
        Assert.Equal(1, (await store.ReadStateAsync(oldBinding.Stream(Label), default))!.Version);
        Assert.Single(store.Snapshot());
    }

    // -----------------------------------------------------------------------------------------------------
    // 5. Same numerical version in different streams is independent (not a shared counter).
    // -----------------------------------------------------------------------------------------------------
    [Fact]
    public async Task W1Q01_SameVersionAcrossStreams_IsIndependent()
    {
        var demo = LoadPluginDemoText();
        var a = ExecutionSnapshot.Create(ConfigDocument.Parse(demo.Text, demo.Path)).Bind(0);
        var b = ExecutionSnapshot.Create(
            ConfigDocument.Parse(demo.Text.Replace("./output", "./another-output"), demo.Path)).Bind(0);
        Assert.NotEqual(a.Stream(Label), b.Stream(Label));

        var store = new InMemoryBatchEvidenceCommitter();
        Assert.Equal(1, (await store.CommitAsync(CommitFor(a), default)).Version);
        Assert.Equal(1, (await store.CommitAsync(CommitFor(b), default)).Version);

        var nextA = CommitFor(a, attempt: 2, expectedVersion: 1, idempotencyKey: "second");
        Assert.Equal(2, (await store.CommitAsync(nextA, default)).Version);
        Assert.Equal(2, (await store.ReadStateAsync(a.Stream(Label), default))!.Version);
        Assert.Equal(1, (await store.ReadStateAsync(b.Stream(Label), default))!.Version);
        Assert.Equal(2, (await store.QueryAsync(QueryFor(a), default)).Count);
        Assert.Equal(1, (await store.QueryAsync(QueryFor(b), default)).Count);
    }

    // -----------------------------------------------------------------------------------------------------
    // 6. Legal credential rotation: same binding, same stream, next version applies.
    // -----------------------------------------------------------------------------------------------------
    [Fact]
    public async Task W1Q01_LegalCredentialRotation_KeepsBindingSame_AndNextCommitApplies()
    {
        var config = LoadSample();
        var before = ExecutionSnapshot.Create(config).Bind(0);

        var rotated = config with
        {
            Doris = config.Doris with { Password = "w1q-rotated-secret", PasswordEnv = null, UsernameEnv = null }
        };
        var after = ExecutionSnapshot.Create(rotated).Bind(0);

        Assert.Equal(before.Identity, after.Identity);
        Assert.Equal(before.MappingHash, after.MappingHash);
        Assert.Equal(before.TargetKey, after.TargetKey);
        Assert.Equal(before.TargetScope, after.TargetScope);
        Assert.Equal(before.SnapshotFingerprint, after.SnapshotFingerprint);
        Assert.True(after.Check(ExecutionBindingReference.FromIdentity(before.Identity, before.ExpectedTarget)).IsSame);
        Assert.Equal(before.Stream(Label), after.Stream(Label));

        var store = new InMemoryBatchEvidenceCommitter();
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, (await store.CommitAsync(CommitFor(before), default)).Outcome);
        var next = CommitFor(after, attempt: 2, expectedVersion: 1, idempotencyKey: "after-credential-rotation");
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, (await store.CommitAsync(next, default)).Outcome);
        Assert.Equal(2, (await store.ReadStateAsync(before.Stream(Label), default))!.Version);
    }

    // -----------------------------------------------------------------------------------------------------
    // 7. Plugin-native target without Database: exact empty database, plugin scope, commit allowed.
    // -----------------------------------------------------------------------------------------------------
    [Fact]
    public async Task W1Q01_PluginNativeWithoutDatabase_BindsAndCommits()
    {
        var demo = LoadPluginDemoText();
        var config = ConfigDocument.Parse(demo.Text, demo.Path);
        var binding = ExecutionSnapshot.Create(config).Bind(0);

        Assert.Equal(BatchEvidenceTargetScopeKind.PluginNative, binding.TargetScopeKind);
        Assert.Equal(string.Empty, binding.ExpectedTarget.TargetDatabase);
        Assert.NotEqual(string.Empty, binding.TargetScope);
        Assert.Equal(binding.ExpectedTarget.TargetScope, binding.TargetScope);
        Assert.StartsWith("plugin:example.audit.ledger:", binding.TargetScope);
        Assert.True(BatchEvidenceCommitRules.IsExpectedTargetValid(binding.ExpectedTarget));

        var store = new InMemoryBatchEvidenceCommitter();
        var commit = CommitFor(binding);
        Assert.Null(BatchEvidenceCommitRules.ValidateCommit(commit));
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, (await store.CommitAsync(commit, default)).Outcome);
        var state = await store.ReadStateAsync(binding.Stream(Label), default);
        Assert.Equal(string.Empty, state!.Evidence.TargetDatabase);
        Assert.Equal("orders_checked", state.Evidence.TargetTable);
    }

    // -----------------------------------------------------------------------------------------------------
    // 8. Incomplete / legacy / future references are Review, never Same and never a clean first write.
    // -----------------------------------------------------------------------------------------------------
    [Fact]
    public void W1Q01_LegacyOrIncompleteReference_IsReview_NeverSame()
    {
        var binding = ExecutionSnapshot.Create(LoadPluginDemoTextConfig()).Bind(0);

        Assert.Equal(ExecutionBindingVerdict.Review, binding.Check(null).Verdict);
        Assert.Equal(ExecutionBindingCodes.ReferenceIncomplete, binding.Check(null).Code);

        var legacy = new ExecutionBindingReference
        {
            ProjectName = binding.Identity.ProjectName,
            PipelineId = binding.Identity.PipelineId,
            MappingHash = null,
            TargetKey = binding.TargetKey
        };
        Assert.Equal(ExecutionBindingVerdict.Review, binding.Check(legacy).Verdict);
        Assert.Equal(ExecutionBindingCodes.LegacyUnverified, binding.Check(legacy).Code);

        var noPipeline = ExecutionBindingReference.FromIdentity(binding.Identity) with { PipelineId = null };
        Assert.Equal(ExecutionBindingCodes.ReferenceIncomplete, binding.Check(noPipeline).Code);

        var future = ExecutionBindingReference.FromIdentity(binding.Identity) with { FormatVersion = 2 };
        Assert.Equal(ExecutionBindingCodes.ReferenceFormatUnsupported, binding.Check(future).Code);

        Assert.False(binding.Check(null).IsSame);
        Assert.False(binding.Check(legacy).IsSame);
    }

    // -----------------------------------------------------------------------------------------------------
    // 9. "Same" is not a resend authorisation: the full decision binding still must authorise the action.
    // -----------------------------------------------------------------------------------------------------
    [Fact]
    public async Task W1Q01_SameVerdict_IsNotResendAuthorization()
    {
        var binding = ExecutionSnapshot.Create(LoadPluginDemoTextConfig()).Bind(0);
        Assert.True(binding.Check(ExecutionBindingReference.FromIdentity(binding.Identity, binding.ExpectedTarget)).IsSame);

        var store = new InMemoryBatchEvidenceCommitter();
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, (await store.CommitAsync(CommitFor(binding), default)).Outcome);
        var state = await store.ReadStateAsync(binding.Stream(Label), default);
        Assert.NotNull(state);

        Assert.False(RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(
            null, binding.Stream(Label), state, RecoveryNextAction.SendOriginal));
    }

    // -----------------------------------------------------------------------------------------------------
    // 10. Snapshot selection is by exact frozen table name; bad selectors fail without mutation.
    // -----------------------------------------------------------------------------------------------------
    [Fact]
    public void W1Q01_SnapshotBind_RejectsUnknownAndOutOfRange_AndIgnoresMutatedTableValues()
    {
        var demo = LoadPluginDemoText();
        var config = ConfigDocument.Parse(demo.Text, demo.Path);
        var snapshot = ExecutionSnapshot.Create(config);
        Assert.Throws<ArgumentException>(() => snapshot.Bind("no-such-table"));
        Assert.Throws<ArgumentOutOfRangeException>(() => snapshot.Bind(99));

        var mutated = config.Tables[0] with { TargetTable = "forged_target", Columns = ["forged_column"] };
        var byObject = snapshot.Bind(mutated);
        Assert.Equal(snapshot.Bind(0).Identity, byObject.Identity);
        Assert.Equal(snapshot.Bind(0).ExpectedTarget, byObject.ExpectedTarget);
        Assert.NotEqual("forged_target", byObject.ExpectedTarget.TargetTable);
    }

    // -----------------------------------------------------------------------------------------------------
    // helpers
    // -----------------------------------------------------------------------------------------------------

    private static (string Path, string Text) LoadPluginDemoText()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null;
             directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "samples", "plugins", "lethewake.v2.json");
            if (File.Exists(path))
            {
                return (path, File.ReadAllText(path));
            }
        }

        throw new InvalidOperationException(
            "Could not locate samples/plugins/lethewake.v2.json from " + AppContext.BaseDirectory);
    }

    private static LetheWakeConfig LoadPluginDemoTextConfig()
    {
        var demo = LoadPluginDemoText();
        return ConfigDocument.Parse(demo.Text, demo.Path);
    }

    private static LetheWakeConfig LoadSample()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null;
             directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "configs", "lethewake.sample.json");
            if (File.Exists(path))
            {
                return ConfigDocument.Parse(File.ReadAllText(path), path);
            }
        }

        throw new InvalidOperationException(
            "Could not locate configs/lethewake.sample.json from " + AppContext.BaseDirectory);
    }

    private static BatchEvidenceQuery QueryFor(ExecutionPlanBinding binding) => new()
    {
        ProjectName = binding.Identity.ProjectName,
        PipelineId = binding.Identity.PipelineId,
        MappingHash = binding.MappingHash,
        TargetKey = binding.TargetKey,
        Label = Label
    };

    private static BatchEvidenceCommit CommitFor(
        ExecutionPlanBinding binding,
        int attempt = 1,
        long expectedVersion = 0,
        string idempotencyKey = "first")
    {
        return new BatchEvidenceCommit
        {
            Identity = binding.Identity,
            Batch = BatchFor(),
            Evidence = EvidenceFor(binding, attempt),
            ExpectedTarget = binding.ExpectedTarget,
            ExpectedVersion = expectedVersion,
            IdempotencyKey = idempotencyKey
        };
    }

    private static TransferBatch BatchFor() =>
        new(Label, "run-w1q", SyncMode.Full, "split-4", 4, Digest, 50000, null, null, BatchStage.Dispatched)
        {
            Binding = "binding-w1q",
            LayoutHash = "layout-w1q",
            DecisionDigest = "decision-w1q",
            SourceRowEnd = 200000
        };

    private static BatchEvidence EvidenceFor(ExecutionPlanBinding binding, int attempt) => new()
    {
        ProjectName = binding.Identity.ProjectName,
        PipelineId = binding.Identity.PipelineId,
        MappingHash = binding.MappingHash,
        TargetKey = binding.TargetKey,
        TargetInstance = binding.ExpectedTarget.TargetInstance,
        TargetDatabase = binding.ExpectedTarget.TargetDatabase,
        TargetTable = binding.ExpectedTarget.TargetTable,
        Label = Label,
        Digest = Digest,
        Range = s_range,
        Attempt = attempt,
        Stage = BatchEvidenceStage.Observed,
        Source = BatchEvidenceSource.LoadStateQuery,
        ObservedAtUtc = s_at,
        RemoteState = "VISIBLE",
        TransactionId = "txn-w1q",
        Rows = new BatchRowCounts { LoadedRows = 50000, FilteredRows = 0 }
    };
}