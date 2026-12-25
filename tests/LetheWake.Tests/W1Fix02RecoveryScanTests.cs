using System.Globalization;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Planning;
using LetheWake.Core.Recovery;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// W1-FIX-02: P1-1 bounded recovery scan must persist its cursor and resume across calls, coordinator
/// instances and SQLite reopens. Real temporary SQLite, synthetic batches only.
/// </summary>
public sealed class W1Fix02RecoveryScanTests : IDisposable
{
    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly string[] s_three = ["lw_fix02_a", "lw_fix02_b", "lw_fix02_c"];

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w1fix02-");
    private readonly ITestOutputHelper _output;

    public W1Fix02RecoveryScanTests(ITestOutputHelper output)
    {
        _output = output;
    }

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

    private static TransferBatch Batch(string label, int ordinal = 0, long expectedRows = 50_000) =>
        new(label, "run-w1fix02", SyncMode.Full, "split-1", ordinal, Digest, expectedRows, null, null,
            BatchStage.Dispatched);

    private static RecoveryCoordinationRequest Request(ExecutionPlanBinding binding) => new()
    {
        Identity = binding.Identity,
        ExpectedTarget = binding.ExpectedTarget,
        Mode = SyncMode.Full,
        RunId = "w1fix02"
    };

    private static RecoveryBatchAnchor Anchor(ExecutionPlanBinding binding, TransferBatch batch) =>
        RecoveryBatchAnchor.FromBatch(binding.Identity, binding.ExpectedTarget, batch);

    private ExecutionPlanBinding Binding()
    {
        var config = CreateConfig(Db);
        return ExecutionSnapshot.Create(config).Bind(0);
    }

    private async Task<SqliteStateStore> StoreWithBatchesAsync(ExecutionPlanBinding binding, params string[] labels)
    {
        var store = new SqliteStateStore(Db);
        await store.InitializeAsync(default);
        for (var i = 0; i < labels.Length; i++)
        {
            await store.RecordBatchAsync(binding.Identity, Batch(labels[i], i), default);
        }

        return store;
    }

    private static BatchRowCounts Counts(long expected) => new()
    {
        LoadedRows = expected,
        FilteredRows = 0,
        TotalRows = expected,
        UnselectedRows = 0
    };

    private static BatchEvidence Evidence(
        RecoveryBatchAnchor anchor, BatchEvidenceStage stage, string? remote, BatchRowCounts? rows,
        string? transactionId = null, int attempt = 1) => new()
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
        Stage = stage,
        Source = BatchEvidenceSource.LoadStateQuery,
        ObservedAtUtc = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero),
        RemoteState = remote,
        TransactionId = transactionId,
        Rows = rows
    };

    private static async Task<BatchEvidenceCommitResult> CommitEvidenceAsync(
        SqliteStateStore store, RecoveryBatchAnchor anchor, TransferBatch batch, BatchEvidence evidence,
        BatchStage stage, long expectedVersion, string observationId)
    {
        var commit = new BatchEvidenceCommit
        {
            Identity = anchor.Identity,
            Batch = batch with { Stage = stage },
            Evidence = evidence,
            ExpectedTarget = anchor.Target,
            ExpectedVersion = expectedVersion,
            IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(
                anchor.Label, evidence.Attempt, observationId)
        };
        return await store.CommitAsync(commit, default);
    }

    private static RecoveryLedger Ledger(RecoveryScanState state) => RecoveryAdjudicator.Adjudicate(
        state.Snapshots,
        new RecoveryAdjudicationContext { NowUtc = DateTimeOffset.UtcNow, RecheckBudgetRemaining = 10 });

    // ---------------------------------------------------------------------------------------------
    // P1-1 main probe: three Dispatched batches, maxScanQueries = 1.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task BoundedScan_ThreeDispatched_MaxOnePerCall_AdvancesToLastLabel_AndAdjudicates()
    {
        var binding = Binding();
        var inner = await StoreWithBatchesAsync(binding, s_three);
        var recording = new W1Fix02RecordingStore(inner);
        var coordinator = new RecoveryCoordinationService(recording, binding, maxScanQueries: 1);
        var codes = new List<string>();
        var states = new List<RecoveryScanState>();

        for (var round = 0; round < 4; round++)
        {
            recording.Round = round;
            var result = await coordinator.BeginRunAsync(Request(binding), default);
            codes.Add(result.ReasonCode);
            var state = coordinator.LastScanState!;
            states.Add(state);
            _output.WriteLine(
                $"round={round} probeLabels=[{string.Join(",", recording.Labels(round, "query"))}] " +
                $"probeCount={recording.Count(round, "query")} stateReads={recording.Count(round, "state")} " +
                $"legacyReads={recording.Count(round, "legacy")} next={state.NextIndex} complete={state.Complete} " +
                $"queriesUsed={state.QueriesUsed} queriesThisPass={state.QueriesThisPass} code={result.ReasonCode}");
        }

        // Round 1 is blocked by the budget; the cursor then advances one stable Label per call until the
        // last batch is probed and a real (non-budget) adjudication is produced.
        Assert.Equal("recovery_scan_budget_exhausted", codes[0]);
        Assert.Equal("recovery_scan_budget_exhausted", codes[1]);
        Assert.NotEqual("recovery_scan_budget_exhausted", codes[2]);
        Assert.NotEqual("recovery_scan_budget_exhausted", codes[3]);

        Assert.Equal(["lw_fix02_a"], recording.Labels(0, "query"));
        Assert.Equal(["lw_fix02_b"], recording.Labels(1, "query"));
        Assert.Equal(["lw_fix02_c"], recording.Labels(2, "query"));
        Assert.Empty(recording.Labels(3, "query"));
        Assert.Equal(1, recording.Count(0, "query"));
        Assert.Equal(1, recording.Count(1, "query"));
        Assert.Equal(1, recording.Count(2, "query"));
        Assert.Equal(0, recording.Count(3, "query"));

        Assert.False(states[0].Complete);
        Assert.True(states[0].BudgetExhausted);
        Assert.Equal(1, states[0].NextIndex);
        Assert.Equal(["lw_fix02_a"], states[0].ScannedLabels);
        Assert.Equal(1, states[0].QueriesUsed);
        Assert.Equal(1, states[0].QueriesThisPass);

        Assert.Equal(2, states[1].NextIndex);
        Assert.Equal(2, states[1].QueriesUsed);
        Assert.Equal(2, states[1].Passes);

        Assert.True(states[2].Complete);
        Assert.False(states[2].BudgetExhausted);
        Assert.Equal(3, states[2].NextIndex);
        Assert.Equal(3, states[2].QueriesUsed);
        Assert.Equal(1, states[2].QueriesThisPass);
        Assert.Equal(s_three, states[2].ScannedLabels);
        Assert.NotNull(states[2].ScanSetFingerprint);

        // A completed round is reused without re-probing: only the cheap state-version confirmation runs.
        Assert.True(states[3].Complete);
        Assert.Equal(0, states[3].QueriesThisPass);
        Assert.Equal(3, states[3].QueriesUsed);
        Assert.Equal(states[2].ScanSetFingerprint, states[3].ScanSetFingerprint);
        Assert.Equal(0, recording.Count(3, "query"));

        // One batch probe = ReadStateAsync + typed QueryAsync + legacy Query; the completion round also
        // confirms the three state versions.
        Assert.Equal(1, recording.Count(0, "state"));
        Assert.Equal(1, recording.Count(0, "legacy"));
        Assert.Equal(1, recording.Count(1, "state"));
        Assert.Equal(4, recording.Count(2, "state"));
        Assert.Equal(3, recording.Count(3, "state"));

        // The budget result is conservative: progress and resend are prohibited.
        var blocked = await RunAgainAsync(recording, coordinator, binding);
        Assert.NotEqual("recovery_scan_budget_exhausted", blocked);
    }

    private static async Task<string> RunAgainAsync(
        W1Fix02RecordingStore recording, RecoveryCoordinationService coordinator, ExecutionPlanBinding binding)
    {
        recording.Round = 4;
        var result = await coordinator.BeginRunAsync(Request(binding), default);
        return result.ReasonCode;
    }

    [Fact]
    public async Task IndependentP1_1_BoundedScanMakesProgress_FiveCalls_ExactShape()
    {
        var config = CreateConfig(Db);
        var binding = ExecutionSnapshot.Create(config).Bind(0);
        var store = new SqliteStateStore(Db);
        await store.InitializeAsync(default);
        foreach (var i in new[] { 1, 2, 3 })
        {
            await store.RecordBatchAsync(binding.Identity,
                new TransferBatch("lw_test_" + i, "r", SyncMode.Full, "a", i, "digest" + i, 1, null, null,
                    BatchStage.Dispatched), default);
        }

        var coordinator = new RecoveryCoordinationService(store, binding, maxScanQueries: 1);
        var codes = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var result = await coordinator.BeginRunAsync(new RecoveryCoordinationRequest
            {
                Identity = binding.Identity,
                ExpectedTarget = binding.ExpectedTarget,
                Mode = SyncMode.Full,
                RunId = "r"
            }, default);
            codes.Add(result.ReasonCode);
        }

        Assert.True(codes[0] == "recovery_scan_budget_exhausted" &&
                    codes.Any(code => code != "recovery_scan_budget_exhausted"), string.Join(",", codes));
        _output.WriteLine("independent P1-1 shape codes=" + string.Join(",", codes));
    }

    // ---------------------------------------------------------------------------------------------
    // Cross coordinator instance + reopened SQLite file.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task PersistedCursor_ResumesAcrossCoordinatorInstancesAndSqliteReopen()
    {
        var binding = Binding();
        var inner = await StoreWithBatchesAsync(binding, s_three);
        var recording = new W1Fix02RecordingStore(inner);

        var first = new RecoveryCoordinationService(recording, binding, maxScanQueries: 1);
        recording.Round = 0;
        var r0 = await first.BeginRunAsync(Request(binding), default);
        Assert.Equal("recovery_scan_budget_exhausted", r0.ReasonCode);
        Assert.Equal(["lw_fix02_a"], recording.Labels(0, "query"));
        Assert.Equal(1, first.LastScanState!.NextIndex);

        // A new coordinator over the same store resumes at the persisted cursor (label b, never a again).
        recording.Round = 1;
        var second = new RecoveryCoordinationService(recording, binding, maxScanQueries: 1);
        var r1 = await second.BeginRunAsync(Request(binding), default);
        Assert.Equal("recovery_scan_budget_exhausted", r1.ReasonCode);
        Assert.Equal(["lw_fix02_b"], recording.Labels(1, "query"));
        Assert.Equal(2, second.LastScanState!.NextIndex);

        // Simulate a process restart: drop the coordinator/store, clear the SQLite pool, reopen the file.
        TestDatabase.Release(Db);
        var reopened = new SqliteStateStore(Db);
        var restartedRecording = new W1Fix02RecordingStore(reopened) { Round = 2 };
        var third = new RecoveryCoordinationService(restartedRecording, binding, maxScanQueries: 1);
        var r2 = await third.BeginRunAsync(Request(binding), default);

        Assert.NotEqual("recovery_scan_budget_exhausted", r2.ReasonCode);
        Assert.Equal(["lw_fix02_c"], restartedRecording.Labels(2, "query"));
        Assert.True(third.LastScanState!.Complete);
        Assert.Equal(3, third.LastScanState!.NextIndex);
        Assert.Equal(3, third.LastScanState!.QueriesUsed);
        Assert.Equal(s_three, third.LastScanState!.ScannedLabels);

        // The durable record covers all three labels and the completed round fingerprint.
        var persisted = await ((IRecoveryScanProgressStore)reopened)
            .GetRecoveryScanProgressAsync(binding.Identity, default);
        Assert.NotNull(persisted);
        Assert.True(persisted!.Complete);
        Assert.Equal(3, persisted.NextIndex);
        Assert.NotNull(persisted.ScanSetFingerprint);
        Assert.Equal(s_three, persisted.Snapshots.Select(snapshot => snapshot.Anchor.Label).ToArray());
        Assert.Equal([0L, 0L, 0L], persisted.Snapshots.Select(snapshot => snapshot.EvidenceVersion).ToArray());

        _output.WriteLine(
            $"round0=[a] round1=[b] round2(after reopen)=[{string.Join(",", restartedRecording.Labels(2, "query"))}] " +
            $"persistedNextIndex={persisted.NextIndex} persistedFingerprint={persisted.ScanSetFingerprint}");
    }

    // ---------------------------------------------------------------------------------------------
    // Set change: add a batch / remove a batch invalidates the old round and rescans from label a.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ScanSetAddRemove_InvalidatesOldRound_AndRestartsFromFirstLabel()
    {
        var binding = Binding();
        var inner = await StoreWithBatchesAsync(binding, s_three);
        var recording = new W1Fix02RecordingStore(inner);
        var coordinator = new RecoveryCoordinationService(recording, binding, maxScanQueries: 1);

        recording.Round = 0;
        await coordinator.BeginRunAsync(Request(binding), default);
        Assert.Equal(["lw_fix02_a"], recording.Labels(0, "query"));

        // Add a fourth open batch: the persisted round (3 anchors, 1 already probed) is stale.
        await inner.RecordBatchAsync(binding.Identity, Batch("lw_fix02_d", 3), default);
        recording.Round = 1;
        var added = await coordinator.BeginRunAsync(Request(binding), default);
        Assert.Equal("recovery_scan_budget_exhausted", added.ReasonCode);
        Assert.True(coordinator.LastScanState!.Invalidated);
        Assert.Equal("recovery_scan_set_changed", coordinator.LastScanState!.InvalidationCode);
        Assert.Equal(4, coordinator.LastScanState!.BatchCount);
        Assert.Equal(["lw_fix02_a"], recording.Labels(1, "query"));
        Assert.Equal(1, coordinator.LastScanState!.NextIndex);

        recording.Round = 2;
        await coordinator.BeginRunAsync(Request(binding), default);
        Assert.Equal(["lw_fix02_b"], recording.Labels(2, "query"));
        recording.Round = 3;
        await coordinator.BeginRunAsync(Request(binding), default);
        Assert.Equal(["lw_fix02_c"], recording.Labels(3, "query"));
        recording.Round = 4;
        var completed = await coordinator.BeginRunAsync(Request(binding), default);
        Assert.NotEqual("recovery_scan_budget_exhausted", completed.ReasonCode);
        Assert.True(coordinator.LastScanState!.Complete);
        Assert.Equal(["lw_fix02_a", "lw_fix02_b", "lw_fix02_c", "lw_fix02_d"],
            coordinator.LastScanState!.ScannedLabels);

        // Remove batch b by closing it as Failed: set changed -> old round invalid -> rescan from label a.
        await inner.RecordBatchAsync(binding.Identity, Batch("lw_fix02_b", 1) with { Stage = BatchStage.Failed }, default);
        recording.Round = 5;
        var removed = await coordinator.BeginRunAsync(Request(binding), default);
        Assert.Equal("recovery_scan_budget_exhausted", removed.ReasonCode);
        Assert.True(coordinator.LastScanState!.Invalidated);
        Assert.Equal("recovery_scan_set_changed", coordinator.LastScanState!.InvalidationCode);
        Assert.Equal(3, coordinator.LastScanState!.BatchCount);
        Assert.Equal(["lw_fix02_a"], recording.Labels(5, "query"));
        Assert.Equal(1, coordinator.LastScanState!.NextIndex);

        recording.Round = 6;
        await coordinator.BeginRunAsync(Request(binding), default);
        Assert.Equal(["lw_fix02_c"], recording.Labels(6, "query"));
        recording.Round = 7;
        var final = await coordinator.BeginRunAsync(Request(binding), default);
        Assert.NotEqual("recovery_scan_budget_exhausted", final.ReasonCode);
        Assert.True(coordinator.LastScanState!.Complete);
        Assert.Equal(["lw_fix02_a", "lw_fix02_c", "lw_fix02_d"], coordinator.LastScanState!.ScannedLabels);

        _output.WriteLine("round0=[a]; +d -> round1 invalidated set_changed, probe=[a]; " +
                          "round2=[b] round3=[c] round4=[d] complete; -b -> round5 invalidated set_changed, " +
                          "probe=[a]; round6=[c] round7=[d] complete");
    }

    // ---------------------------------------------------------------------------------------------
    // Evidence-version change invalidates a completed round (or a mixed mid-round snapshot) safely.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task EvidenceVersionChange_AfterCompletedRound_InvalidatesAndRescansFromFirstLabel()
    {
        var binding = Binding();
        var inner = await StoreWithBatchesAsync(binding, s_three);
        var recording = new W1Fix02RecordingStore(inner);
        var coordinator = new RecoveryCoordinationService(recording, binding, maxScanQueries: 1);

        for (var round = 0; round < 3; round++)
        {
            recording.Round = round;
            await coordinator.BeginRunAsync(Request(binding), default);
        }

        Assert.True(coordinator.LastScanState!.Complete);
        Assert.NotNull(coordinator.LastScanState!.ScanSetFingerprint);
        var completedFingerprint = coordinator.LastScanState!.ScanSetFingerprint;

        // New evidence moves batch b's stream version 0 -> 1.
        var batchB = Batch("lw_fix02_b", 1);
        var anchorB = Anchor(binding, batchB);
        var commit = await CommitEvidenceAsync(inner, anchorB, batchB,
            Evidence(anchorB, BatchEvidenceStage.Observed, "UNKNOWN", null), BatchStage.Dispatched, 0,
            "w1fix02-evidence-change");
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, commit.Outcome);
        Assert.Equal(1, commit.Version);

        recording.Round = 3;
        var stale = await coordinator.BeginRunAsync(Request(binding), default);
        Assert.Equal("recovery_scan_budget_exhausted", stale.ReasonCode);
        Assert.True(coordinator.LastScanState!.Invalidated);
        Assert.Equal("recovery_scan_evidence_version_changed", coordinator.LastScanState!.InvalidationCode);
        Assert.Equal(["lw_fix02_a"], recording.Labels(3, "query"));
        Assert.Equal(1, coordinator.LastScanState!.NextIndex);
        Assert.NotEqual(completedFingerprint, coordinator.LastScanState!.ScanSetFingerprint);

        recording.Round = 4;
        await coordinator.BeginRunAsync(Request(binding), default);
        recording.Round = 5;
        var healed = await coordinator.BeginRunAsync(Request(binding), default);
        Assert.NotEqual("recovery_scan_budget_exhausted", healed.ReasonCode);
        Assert.True(coordinator.LastScanState!.Complete);
        Assert.Equal(s_three, coordinator.LastScanState!.ScannedLabels);

        var snapshotB = coordinator.LastScanState!.Snapshots.Single(snapshot => snapshot.Anchor.Label == "lw_fix02_b");
        Assert.Equal(1, snapshotB.EvidenceVersion);
        Assert.Single(snapshotB.Evidence);
        Assert.NotEqual(completedFingerprint, coordinator.LastScanState!.ScanSetFingerprint);

        _output.WriteLine("round0=[a] round1=[b] round2=[c] complete; commit b v0->v1; " +
                          "round3 invalidated evidence_version_changed, probe=[a]; round4=[b] round5=[c] complete");
    }

    [Fact]
    public async Task EvidenceVersionChange_MidRound_NeverStitchesOldSnapshots_AndRestartsSafely()
    {
        var binding = Binding();
        var inner = await StoreWithBatchesAsync(binding, s_three);
        var recording = new W1Fix02RecordingStore(inner);
        var coordinator = new RecoveryCoordinationService(recording, binding, maxScanQueries: 1);

        recording.Round = 0;
        await coordinator.BeginRunAsync(Request(binding), default);
        Assert.Equal(["lw_fix02_a"], recording.Labels(0, "query"));

        // Batch a changes after it was snapshotted at version 0, before the round completed.
        var batchA = Batch("lw_fix02_a", 0);
        var anchorA = Anchor(binding, batchA);
        var commit = await CommitEvidenceAsync(inner, anchorA, batchA,
            Evidence(anchorA, BatchEvidenceStage.Observed, "UNKNOWN", null), BatchStage.Dispatched, 0,
            "w1fix02-midround");
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, commit.Outcome);

        recording.Round = 1;
        await coordinator.BeginRunAsync(Request(binding), default); // b
        Assert.Equal(["lw_fix02_b"], recording.Labels(1, "query"));
        recording.Round = 2;
        var detected = await coordinator.BeginRunAsync(Request(binding), default); // c -> version mismatch

        Assert.Equal("recovery_scan_budget_exhausted", detected.ReasonCode);
        Assert.True(coordinator.LastScanState!.Invalidated);
        Assert.Equal("recovery_scan_evidence_version_changed", coordinator.LastScanState!.InvalidationCode);
        // The stale mixed round was discarded: the new round starts at cursor 0 (label a again).
        Assert.Equal(0, coordinator.LastScanState!.NextIndex);
        Assert.Empty(coordinator.LastScanState!.ScannedLabels);

        recording.Round = 3;
        await coordinator.BeginRunAsync(Request(binding), default);
        Assert.Equal(["lw_fix02_a"], recording.Labels(3, "query"));
        Assert.Equal(1, coordinator.LastScanState!.NextIndex);
        recording.Round = 4;
        await coordinator.BeginRunAsync(Request(binding), default);
        recording.Round = 5;
        var healed = await coordinator.BeginRunAsync(Request(binding), default);
        Assert.NotEqual("recovery_scan_budget_exhausted", healed.ReasonCode);
        Assert.True(coordinator.LastScanState!.Complete);
        Assert.Equal(s_three, coordinator.LastScanState!.ScannedLabels);

        var snapshotA = coordinator.LastScanState!.Snapshots.Single(snapshot => snapshot.Anchor.Label == "lw_fix02_a");
        Assert.Equal(1, snapshotA.EvidenceVersion);
        Assert.Single(snapshotA.Evidence);
    }

    // ---------------------------------------------------------------------------------------------
    // Duplicate labels: invalidate the round, never probe (ambiguous), never claim completion.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task DuplicateLabels_InvalidatePersistedRound_AndBlockConservatively()
    {
        var binding = Binding();
        var inner = await StoreWithBatchesAsync(binding, ["lw_fix02_a", "lw_fix02_b"]);
        var recording = new W1Fix02RecordingStore(inner);
        var coordinator = new RecoveryCoordinationService(recording, binding, maxScanQueries: 1);

        recording.Round = 0;
        await coordinator.BeginRunAsync(Request(binding), default);
        Assert.Equal(["lw_fix02_a"], recording.Labels(0, "query"));

        recording.OpenBatchesTransform = list => [.. list, list[0]];
        recording.Round = 1;
        var duplicate = await coordinator.BeginRunAsync(Request(binding), default);

        Assert.Equal(RecoveryNextAction.ManualReview, duplicate.Action);
        Assert.Equal("recovery_scan_duplicate_label", duplicate.ReasonCode);
        Assert.True(duplicate.ManualReviewRequired);
        Assert.Equal("recovery_scan_duplicate_label", duplicate.ManualReviewCode);
        Assert.Equal("recovery_scan_duplicate_label", coordinator.LastScanState!.InvalidationCode);
        Assert.Equal(0, recording.Count(1, "query")); // ambiguous set must not be probed at all
        Assert.Null(await ((IRecoveryScanProgressStore)inner)
            .GetRecoveryScanProgressAsync(binding.Identity, default));

        // Removing the duplicate starts a fresh round at the first label (old progress was invalidated).
        recording.OpenBatchesTransform = null;
        recording.Round = 2;
        var restarted = await coordinator.BeginRunAsync(Request(binding), default);
        Assert.Equal("recovery_scan_budget_exhausted", restarted.ReasonCode);
        Assert.Equal(["lw_fix02_a"], recording.Labels(2, "query"));
        Assert.Equal(1, coordinator.LastScanState!.NextIndex);
    }

    // ---------------------------------------------------------------------------------------------
    // P1-1 exception swallowing: sanitized issue kept, later labels still probed.
    // ---------------------------------------------------------------------------------------------

    private sealed class W1Fix02LabelProbeException(string message) : Exception(message);

    [Fact]
    public async Task LabelQueryFailure_IsSanitizedRecorded_AndLaterLabelsAreStillScanned()
    {
        var binding = Binding();
        var inner = await StoreWithBatchesAsync(binding, s_three);
        var recording = new W1Fix02RecordingStore(inner);
        var calls = new List<string>();
        var coordinator = new RecoveryCoordinationService(recording, binding,
            labelQuery: (label, _) =>
            {
                calls.Add(label);
                if (label == "lw_fix02_b")
                {
                    throw new W1Fix02LabelProbeException("SECRET-Authorization-Bearer-W1Q-TOKEN-9f3a7c21");
                }

                return Task.FromResult(new BatchTransportOutcome
                {
                    Receipt = new StreamLoadResult(label, "UNKNOWN", null, null, 0, null),
                    RemoteStateRaw = "UNKNOWN",
                    Source = BatchEvidenceSource.LoadStateQuery,
                    IsAmbiguous = true,
                    FormatVersion = 1
                });
            });

        var result = await coordinator.BeginRunAsync(Request(binding), default);

        Assert.Equal(["lw_fix02_a", "lw_fix02_b", "lw_fix02_c"], calls);
        var issue = Assert.Single(coordinator.LastScanState!.Issues);
        Assert.Equal("recovery_scan_label_query_failed", issue.Code);
        Assert.Equal("lw_fix02_b", issue.Label);
        Assert.Equal(nameof(W1Fix02LabelProbeException), issue.ExceptionType);
        Assert.NotNull(issue.HResult);

        // Only the sanitized code/type/label survive; no exception message/body/token is retained.
        var serialized = JsonSerializer.Serialize(coordinator.LastScanState);
        Assert.DoesNotContain("SECRET", serialized);
        Assert.DoesNotContain("W1Q-TOKEN", serialized);

        // The later label was still probed and its evidence committed; the failing label stays unresolved.
        var stateC = await inner.ReadStateAsync(BatchEvidenceStream.For(binding.Identity, "lw_fix02_c"), default);
        Assert.NotNull(stateC);
        Assert.Equal(1, stateC!.Version);
        Assert.Null(await inner.ReadStateAsync(BatchEvidenceStream.For(binding.Identity, "lw_fix02_b"), default));
        Assert.NotEqual("all_open_batches_verified", result.ReasonCode);
        Assert.NotEqual(RecoveryNextAction.None, result.Action);

        var persisted = await ((IRecoveryScanProgressStore)inner)
            .GetRecoveryScanProgressAsync(binding.Identity, default);
        Assert.NotNull(persisted);
        Assert.Contains(persisted!.Issues, existing =>
            existing.Code == "recovery_scan_label_query_failed" && existing.Label == "lw_fix02_b");

        _output.WriteLine(
            $"labelQueryCalls=[{string.Join(",", calls)}] issues=[{string.Join(",", coordinator.LastScanState.Issues.Select(i => $"{i.Code}:{i.Label}:{i.ExceptionType}"))}] " +
            $"result={result.ReasonCode}");
    }

    // ---------------------------------------------------------------------------------------------
    // F3: 150,000 -> 200,000 -> 250,000 ledger still works through the persisted coordinator.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task F3_FiveBatches_150000_Then_200000_ThenClear_ThroughPersistedCoordinator()
    {
        var binding = Binding();
        var inner = new SqliteStateStore(Db);
        await inner.InitializeAsync(default);
        var labels = Enumerable.Range(0, 5).Select(i => $"lw_fix02_f3_{i + 1:D2}").ToArray();
        var batches = labels.Select((label, i) => Batch(label, i)).ToArray();
        foreach (var batch in batches)
        {
            await inner.RecordBatchAsync(binding.Identity, batch, default);
        }

        for (var i = 0; i < 3; i++)
        {
            var anchor = Anchor(binding, batches[i]);
            var commit = await CommitEvidenceAsync(inner, anchor, batches[i],
                Evidence(anchor, BatchEvidenceStage.Verified, "VISIBLE", Counts(50_000), $"tx-{i}"),
                BatchStage.Verified, 0, "w1fix02-f3-verified");
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, commit.Outcome);
        }

        var fourth = Anchor(binding, batches[3]);
        var visible = await CommitEvidenceAsync(inner, fourth, batches[3],
            Evidence(fourth, BatchEvidenceStage.Observed, "VISIBLE", null, "264"),
            BatchStage.Dispatched, 0, "w1fix02-f3-visible");
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, visible.Outcome);

        var fifth = Anchor(binding, batches[4]);
        var unknown = await CommitEvidenceAsync(inner, fifth, batches[4],
            Evidence(fifth, BatchEvidenceStage.Observed, "UNKNOWN", null),
            BatchStage.Dispatched, 0, "w1fix02-f3-unknown");
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, unknown.Outcome);

        var coordinator = new RecoveryCoordinationService(inner, binding);
        await coordinator.BeginRunAsync(Request(binding), default);
        var ledger = Ledger(coordinator.LastScanState!);
        Assert.False(ledger.Clear);
        Assert.Equal(150_000, ledger.ConfirmedRows);
        Assert.Equal(250_000, ledger.ExpectedRows);
        Assert.Equal(2, ledger.UnresolvedCount);
        Assert.False(ledger.MayAdvanceWatermark);

        // Fill in the missing row-count proof for batch 4 (same attempt, new logical observation).
        var counts = await CommitEvidenceAsync(inner, fourth, batches[3],
            Evidence(fourth, BatchEvidenceStage.Observed, "VISIBLE", Counts(50_000), "264"),
            BatchStage.Dispatched, 1, "w1fix02-f3-counts");
        Assert.Equal(2, counts.Version);

        await coordinator.BeginRunAsync(Request(binding), default);
        var afterCounts = Ledger(coordinator.LastScanState!);
        Assert.False(afterCounts.Clear);
        Assert.Equal(200_000, afterCounts.ConfirmedRows);
        Assert.Equal(1, afterCounts.UnresolvedCount);
        Assert.Equal(RecoveryBatchOutcome.Verified, afterCounts.Batches[3].Outcome);
        Assert.Equal(RecoveryBatchOutcome.Unknown, afterCounts.Batches[4].Outcome);

        var final = await CommitEvidenceAsync(inner, fifth, batches[4],
            Evidence(fifth, BatchEvidenceStage.Verified, "VISIBLE", Counts(50_000)),
            BatchStage.Verified, 1, "w1fix02-f3-final");
        Assert.Equal(2, final.Version);

        var result = await coordinator.BeginRunAsync(Request(binding), default);
        var clear = Ledger(coordinator.LastScanState!);
        Assert.True(clear.Clear);
        Assert.Equal(250_000, clear.ConfirmedRows);
        Assert.True(clear.MayAdvanceWatermark);
        Assert.Equal(RecoveryNextAction.None, result.Action);
        Assert.Equal("all_open_batches_verified", result.ReasonCode);
        Assert.Equal(labels, result.VerifiedLabels);

        _output.WriteLine("F3 confirmed: 150000 -> 200000 -> 250000 (clear); VerifiedLabels=" +
                          string.Join(",", result.VerifiedLabels));
    }

    // ---------------------------------------------------------------------------------------------
    // Unknown transaction is never authorized for a resend (BeginRun or Decide without outcome).
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task UnknownTransaction_IsNeverResent_ByBeginRunOrDecide()
    {
        var binding = Binding();
        const string label = "lw_fix02_unknown";
        var batch = Batch(label, 0);
        var inner = new SqliteStateStore(Db);
        await inner.InitializeAsync(default);
        await inner.RecordBatchAsync(binding.Identity, batch, default);
        var anchor = Anchor(binding, batch);
        var commit = await CommitEvidenceAsync(inner, anchor, batch,
            Evidence(anchor, BatchEvidenceStage.Observed, "UNKNOWN", null), BatchStage.Dispatched, 0,
            "w1fix02-unknown");
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, commit.Outcome);

        var coordinator = new RecoveryCoordinationService(inner, binding);
        var begin = await coordinator.BeginRunAsync(Request(binding), default);
        Assert.NotEqual(RecoveryNextAction.SendOriginal, begin.Action);
        Assert.Equal(RecoveryNextAction.Recheck, begin.Action);
        Assert.True((begin.Prohibitions & RecoveryProhibition.Resend) != 0);

        var decide = await coordinator.DecideAsync(Request(binding) with { Batch = batch }, default);
        Assert.NotEqual(RecoveryNextAction.SendOriginal, decide.Action);
        Assert.Equal(RecoveryNextAction.Recheck, decide.Action);
        Assert.True((decide.Prohibitions & RecoveryProhibition.Resend) != 0);
        Assert.Equal(1, (await inner.ReadStateAsync(BatchEvidenceStream.For(binding.Identity, label), default))!.Version);

        _output.WriteLine($"unknown begin={begin.Action}/{begin.ReasonCode} decide={decide.Action}/{decide.ReasonCode}");
    }

    // ---------------------------------------------------------------------------------------------
    // Two streams (and the same label in another mapping) never share evidence.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task TwoStreams_DoNotCrossEvidence_AndAnotherMappingSameLabelIsInvisible()
    {
        var binding = Binding();
        var inner = new SqliteStateStore(Db);
        await inner.InitializeAsync(default);
        var batchA = Batch("lw_fix02_stream_a", 0);
        var batchB = Batch("lw_fix02_stream_b", 1);
        await inner.RecordBatchAsync(binding.Identity, batchA, default);
        await inner.RecordBatchAsync(binding.Identity, batchB, default);

        var anchorA = Anchor(binding, batchA);
        var commitA = await CommitEvidenceAsync(inner, anchorA, batchA,
            Evidence(anchorA, BatchEvidenceStage.Verified, "VISIBLE", Counts(50_000), "tx-a"),
            BatchStage.Verified, 0, "w1fix02-stream-a");
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, commitA.Outcome);

        // Another mapping has its own verified evidence for the same label: it must stay invisible here.
        var otherConfig = CreateConfig(Db) with { ProjectName = "w1fix02-other-project" };
        var otherBinding = ExecutionSnapshot.Create(otherConfig).Bind(0);
        var otherAnchor = RecoveryBatchAnchor.FromBatch(otherBinding.Identity, otherBinding.ExpectedTarget, batchA);
        var otherCommit = await CommitEvidenceAsync(inner, otherAnchor, batchA,
            Evidence(otherAnchor, BatchEvidenceStage.Verified, "VISIBLE", Counts(50_000), "tx-other"),
            BatchStage.Verified, 0, "w1fix02-other-mapping");
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, otherCommit.Outcome);

        var coordinator = new RecoveryCoordinationService(inner, binding);
        var result = await coordinator.BeginRunAsync(Request(binding), default);
        var snapshots = coordinator.LastScanState!.Snapshots;
        var snapA = snapshots.Single(snapshot => snapshot.Anchor.Label == batchA.Label);
        var snapB = snapshots.Single(snapshot => snapshot.Anchor.Label == batchB.Label);

        Assert.Equal(1, snapA.EvidenceVersion);
        Assert.Single(snapA.Evidence);
        Assert.All(snapA.Evidence, evidence => Assert.Equal(binding.Identity.MappingHash, evidence.MappingHash));
        Assert.Equal(0, snapB.EvidenceVersion);
        Assert.Empty(snapB.Evidence);

        var ledger = Ledger(coordinator.LastScanState!);
        Assert.Equal(50_000, ledger.ConfirmedRows);
        Assert.Equal(RecoveryBatchOutcome.Verified,
            ledger.Batches.Single(batch => batch.Anchor.Label == batchA.Label).Outcome);
        Assert.Equal(RecoveryBatchOutcome.DispatchedUnverified,
            ledger.Batches.Single(batch => batch.Anchor.Label == batchB.Label).Outcome);
        Assert.Contains(batchA.Label, result.VerifiedLabels);
        Assert.DoesNotContain(batchB.Label, result.VerifiedLabels);
    }

    // ---------------------------------------------------------------------------------------------
    // Default (unlimited) budget: the whole round is scanned in one call, then reused.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task DefaultUnlimitedBudget_ScansWholeRoundInOneCall_ThenReusesIt()
    {
        var binding = Binding();
        var labels = new[] { "lw_fix02_u1", "lw_fix02_u2", "lw_fix02_u3", "lw_fix02_u4", "lw_fix02_u5" };
        var inner = await StoreWithBatchesAsync(binding, labels);
        var recording = new W1Fix02RecordingStore(inner);
        var coordinator = new RecoveryCoordinationService(recording, binding); // maxScanQueries = int.MaxValue

        recording.Round = 0;
        var first = await coordinator.BeginRunAsync(Request(binding), default);
        Assert.NotEqual("recovery_scan_budget_exhausted", first.ReasonCode);
        Assert.True(coordinator.LastScanState!.Complete);
        Assert.Equal(5, coordinator.LastScanState!.NextIndex);
        Assert.Equal(5, coordinator.LastScanState!.QueriesUsed);
        Assert.Equal(5, coordinator.LastScanState!.QueriesThisPass);
        Assert.Equal(labels, coordinator.LastScanState!.ScannedLabels);
        Assert.Equal(labels, recording.Labels(0, "query"));
        Assert.Equal(5, recording.Count(0, "query"));
        Assert.Equal(10, recording.Count(0, "state")); // 5 probes + 5 version confirmations
        Assert.Equal(5, recording.Count(0, "legacy"));

        recording.Round = 1;
        var second = await coordinator.BeginRunAsync(Request(binding), default);
        Assert.NotEqual("recovery_scan_budget_exhausted", second.ReasonCode);
        Assert.Equal(0, coordinator.LastScanState!.QueriesThisPass);
        Assert.Equal(5, coordinator.LastScanState!.QueriesUsed);
        Assert.Equal(0, recording.Count(1, "query"));
        Assert.Equal(5, recording.Count(1, "state"));

        _output.WriteLine($"defaultBudget firstPassQueries={recording.Count(0, "query")} " +
                          $"secondPassQueries={recording.Count(1, "query")} complete={coordinator.LastScanState!.Complete}");
    }

    // ---------------------------------------------------------------------------------------------
    // Fallback: a store without the SQLite capability uses a process-local progress store.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task NonSqliteStore_FallsBackToProcessLocalProgress_AndStillResumes()
    {
        var config = CreateConfig(Path.Combine(_directory.FullName, "memory.db"));
        var binding = ExecutionSnapshot.Create(config).Bind(config.Tables.Single().Name);
        var store = new W1C2CoordinationStore();
        Assert.False(typeof(IRecoveryScanProgressStore).IsInstanceOfType(store));
        store.OpenBatches.AddRange(s_three.Select((label, ordinal) => new TransferBatch(
            label, "run-w1fix02", SyncMode.Full, "split-1", ordinal, Digest, 50_000, null, null,
            BatchStage.Dispatched)));

        var first = new RecoveryCoordinationService(store, binding, maxScanQueries: 1);
        var r0 = await first.BeginRunAsync(Request(binding), default);
        Assert.Equal("recovery_scan_budget_exhausted", r0.ReasonCode);
        Assert.Equal(["lw_fix02_a"], first.LastScanState!.ScannedLabels);

        var second = new RecoveryCoordinationService(store, binding, maxScanQueries: 1);
        var r1 = await second.BeginRunAsync(Request(binding), default);
        Assert.Equal("recovery_scan_budget_exhausted", r1.ReasonCode);
        Assert.Equal(2, second.LastScanState!.NextIndex);
        Assert.Equal(["lw_fix02_a", "lw_fix02_b"], second.LastScanState!.ScannedLabels);

        var third = new RecoveryCoordinationService(store, binding, maxScanQueries: 1);
        var r2 = await third.BeginRunAsync(Request(binding), default);
        Assert.NotEqual("recovery_scan_budget_exhausted", r2.ReasonCode);
        Assert.True(third.LastScanState!.Complete);
        Assert.Equal(s_three, third.LastScanState!.ScannedLabels);
    }

    // ---------------------------------------------------------------------------------------------
    // The new table is created lazily, is initialize-idempotent and is covered by the write fence.
    // ---------------------------------------------------------------------------------------------

    private long TableCount(string name)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Db,
            Pooling = false
        }.ToString());
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name";
        cmd.Parameters.AddWithValue("$name", name);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task RecoveryScanTable_IsLazyIdempotent_WriteFenced_AndDoesNotBreakInitialize()
    {
        var binding = Binding();
        var inner = await StoreWithBatchesAsync(binding, s_three);
        Assert.Equal(0, TableCount("recovery_scan_state"));

        var recording = new W1Fix02RecordingStore(inner);
        var coordinator = new RecoveryCoordinationService(recording, binding, maxScanQueries: 1);
        await coordinator.BeginRunAsync(Request(binding), default);
        Assert.Equal(1, TableCount("recovery_scan_state"));

        // A legacy InitializeAsync after the new table exists is still idempotent.
        await inner.InitializeAsync(default);
        await new SqliteStateStore(Db).InitializeAsync(default);
        Assert.Equal(1, TableCount("recovery_scan_state"));

        // The recorded progress survives the re-initialization and resumes at label b.
        recording.Round = 1;
        var continued = await coordinator.BeginRunAsync(Request(binding), default);
        Assert.Equal("recovery_scan_budget_exhausted", continued.ReasonCode);
        Assert.Equal(["lw_fix02_b"], recording.Labels(1, "query"));

        // A raw connection without the registered fence function cannot rewrite persisted progress.
        using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder
               {
                   DataSource = Db,
                   Pooling = false
               }.ToString()))
        {
            raw.Open();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = "UPDATE recovery_scan_state SET state_json = 'tampered'";
            var ex = Assert.Throws<SqliteException>(() => cmd.ExecuteNonQuery());
            Assert.True(
                ex.Message.Contains("lw_w1_write_authorized", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("no such function", StringComparison.OrdinalIgnoreCase), ex.Message);
        }
    }

    [Fact]
    public async Task CancelledScan_DoesNotAdvanceOrCorruptPersistedCursor()
    {
        var binding = Binding();
        var inner = await StoreWithBatchesAsync(binding, s_three);
        var recording = new W1Fix02RecordingStore(inner);
        var coordinator = new RecoveryCoordinationService(recording, binding, maxScanQueries: 1);

        recording.Round = 0;
        await coordinator.BeginRunAsync(Request(binding), default);
        Assert.Equal(1, coordinator.LastScanState!.NextIndex);

        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                coordinator.BeginRunAsync(Request(binding), cancelled.Token));
        }

        // Cancellation never records a bogus progress advance: the cursor is still at label b.
        var persisted = await ((IRecoveryScanProgressStore)inner)
            .GetRecoveryScanProgressAsync(binding.Identity, default);
        Assert.NotNull(persisted);
        Assert.Equal(1, persisted!.NextIndex);
        Assert.Equal(["lw_fix02_a"], persisted.Snapshots.Select(snapshot => snapshot.Anchor.Label).ToArray());
        Assert.DoesNotContain(coordinator.LastScanState?.Issues ?? [],
            issue => issue.Code == "recovery_scan_label_query_failed");

        recording.Round = 1;
        var resumed = await coordinator.BeginRunAsync(Request(binding), default);
        Assert.Equal("recovery_scan_budget_exhausted", resumed.ReasonCode);
        Assert.Equal(["lw_fix02_b"], recording.Labels(1, "query"));
        Assert.Equal(2, coordinator.LastScanState!.NextIndex);
    }
}
