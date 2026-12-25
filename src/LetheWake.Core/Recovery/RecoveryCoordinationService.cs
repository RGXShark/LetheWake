using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Pipeline;
using LetheWake.Core.Planning;

namespace LetheWake.Core.Recovery;

/// <summary>
/// The concrete <see cref="IRecoveryCoordinator"/> called by 04-C1. This is the single producer of
/// <see cref="RecoveryNextAction.SendOriginal"/> results. It never sends: it reads the persisted
/// evidence, validates the trusted execution binding and returns the one authorised action.
/// </summary>
/// <remarks>
/// Constructor contract for 04-C1 (must be constructed inside the execution lease, from the same
/// <see cref="ExecutionPlanBinding"/> used by the run):
/// <c>new RecoveryCoordinationService(journal, binding, clock, retryPolicy, recheckBudget)</c>.
/// <c>journal</c> is the same <c>IRecoveryStore</c> passed to the pipeline; when it also implements
/// <see cref="IBatchEvidenceCommitter"/>, <see cref="IBatchEvidenceStore"/> and
/// <see cref="IRecoveryInventory"/> those optional capabilities are detected with <c>is</c>.
/// Without the committer capability every call is answered conservatively (ManualReview, zero writes).
/// </remarks>
public sealed class RecoveryCoordinationService : IRecoveryCoordinator
{
    private readonly IRecoveryStore _store;
    private readonly ExecutionPlanBinding _binding;
    private readonly TimeProvider _clock;
    private readonly RecoveryRetryPolicy _retry;
    private readonly int _recheckBudget;
    private readonly int _maxScanQueries;
    private readonly IBatchEvidenceCommitter? _committer;
    private readonly Func<string, CancellationToken, Task<BatchTransportOutcome>>? _labelQuery;
    private readonly IRecoveryScanProgressStore _scanProgress;

    public RecoveryCoordinationService(
        IRecoveryStore store,
        ExecutionPlanBinding binding,
        TimeProvider? clock = null,
        RecoveryRetryPolicy? retry = null,
        int recheckBudget = 3,
        int maxScanQueries = int.MaxValue,
        Func<string, CancellationToken, Task<BatchTransportOutcome>>? labelQuery = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(binding);
        _store = store;
        _binding = binding;
        _clock = clock ?? TimeProvider.System;
        _retry = retry ?? RecoveryRetryPolicy.Default;
        _recheckBudget = Math.Max(0, recheckBudget);
        _maxScanQueries = Math.Max(1, maxScanQueries);
        _committer = store as IBatchEvidenceCommitter;
        _labelQuery = labelQuery;
        _scanProgress = RecoveryScanProgressStores.For(store);
    }

    public TimeProvider Clock => _clock;

    /// <summary>Audit detail of the most recent <see cref="BeginRunAsync"/> (diagnostic lookup of old work).</summary>
    public RecoveryBindingAudit? LastAudit { get; private set; }

    /// <summary>
    /// Diagnostic detail of the most recent <see cref="BeginRunAsync"/> budgeted scan: cursor, fingerprints
    /// and sanitized label-query issues. Null when the call stopped before any scan (blocked request,
    /// no open batches).
    /// </summary>
    public RecoveryScanState? LastScanState { get; private set; }

    /// <summary>Sanitized issues retained by the most recent scan round.</summary>
    public IReadOnlyList<RecoveryScanIssue> LastScanIssues => LastScanState?.Issues ?? [];

    public async Task<RecoveryCoordinationResult> BeginRunAsync(RecoveryCoordinationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        LastScanState = null;

        var requestProblem = ValidateRequest(request);
        if (requestProblem is not null) return Blocked(requestProblem);

        if (_committer is null) return Blocked(BatchEvidenceCommitCodes.Unavailable);

        // W1-01: reloaded/new snapshot work is never a clean first write just because its new
        // MappingHash query is empty. Check the whole project's open work, evidence history and
        // checkpoints against the trusted plan binding first.
        var (audit, oldWorkBlock) = await AuditOldWorkAsync(request, ct).ConfigureAwait(false);
        LastAudit = audit;
        if (oldWorkBlock is not null) return Blocked(oldWorkBlock);

        var open = await _store.GetOpenBatchesAsync(request.Identity, ct).ConfigureAwait(false);
        foreach (var batch in open)
        {
            if (!string.Equals(batch.Binding, request.Binding, StringComparison.Ordinal))
            {
                return Blocked("recovery_binding_mismatch");
            }

            if (batch.LayoutHash is { } layout && request.LayoutHash is not null &&
                !string.Equals(layout, request.LayoutHash, StringComparison.Ordinal))
            {
                return Blocked("recovery_binding_mismatch");
            }
        }

        if (open.Count == 0)
        {
            await DropScanRoundAsync(ct).ConfigureAwait(false);
            LastScanState = null;
            return new RecoveryCoordinationResult
            {
                Action = RecoveryNextAction.None,
                ReasonCode = "no_open_batches"
            };
        }

        // P1-1: stable identity order. The complete Label ordinal is the only batch identity used for
        // the cursor (never a suffix or a local ordinal); the cursor is persisted per trusted identity.
        var anchors = OrderAnchors(open);
        if (HasDuplicateLabels(anchors))
        {
            await DropScanRoundAsync(ct).ConfigureAwait(false);
            LastScanState = new RecoveryScanState
            {
                BatchCount = anchors.Length,
                BudgetExhausted = true,
                Invalidated = true,
                InvalidationCode = "recovery_scan_duplicate_label",
                ScannedLabels = anchors.Select(anchor => anchor.Label).ToArray()
            };
            return Blocked("recovery_scan_duplicate_label");
        }

        var round = await ScanRoundAsync(anchors, ct).ConfigureAwait(false);
        if (!round.Progress.Complete)
        {
            // We have not looked at every open batch; never report the partial result as clear.
            // A partial round never yields VerifiedLabels: only a fully probed round under one
            // consistent evidence version set may be adjudicated.
            return BudgetExhausted();
        }

        var ledger = RecoveryAdjudicator.Adjudicate(round.Progress.Snapshots, Context());

        // A restart can leave durably Prepared/Dispatched batches behind. When a real read-only
        // target query capability is available, use it to complete the evidence (never a write).
        if (_labelQuery is not null)
        {
            var recheck = await RecheckOpenBatchesAsync(request, open, ledger, ct).ConfigureAwait(false);
            await MergeScanIssuesAsync(recheck.Issues, ct).ConfigureAwait(false);
            if (recheck.DuplicateLabel) return Blocked("recovery_scan_duplicate_label");
            if (recheck.BudgetExhausted) return BudgetExhausted();
            ledger = recheck.Ledger;
        }

        var result = Map(ledger);

        // BeginRun has no Request.Batch, so it can never identify an exact batch to resend. A
        // retry-eligible persisted batch is surfaced as a stop: the caller must call DecideAsync
        // with that persisted Batch to obtain the SendOriginal authorisation for it.
        if (result.Action == RecoveryNextAction.SendOriginal)
        {
            return result with
            {
                Action = RecoveryNextAction.Recheck,
                ReasonCode = "recovery_retry_requires_batch_decision",
                Prohibitions = result.Prohibitions | RecoveryProhibition.Resend,
                ManualReviewRequired = false,
                ManualReviewCode = null,
                BoundDecision = null
            };
        }

        return result;
    }

    public async Task<RecoveryCoordinationResult> DecideAsync(RecoveryCoordinationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var requestProblem = ValidateRequest(request);
        if (requestProblem is not null) return Blocked(requestProblem);
        if (_committer is null) return Blocked(BatchEvidenceCommitCodes.Unavailable);
        if (request.Batch is null) return Blocked("recovery_batch_missing");

        var anchor = RecoveryBatchAnchor.FromBatch(_binding.Identity, _binding.ExpectedTarget, request.Batch);

        if (request.Outcome is not null)
        {
            if (string.IsNullOrWhiteSpace(request.ObservationId)) return Blocked("recovery_observation_id_required");

            var evidence = EvidenceFromOutcome(anchor, request);
            var context = Context(resendBlocked: request.Outcome.IsAmbiguous);

            // Idempotent replay of the same logical observation: the timestamp is not part of the
            // observation identity, so a repeated DecideAsync call must not create another version.
            var replay = await FindReplayAsync(anchor, evidence, context, ct).ConfigureAwait(false);
            if (replay is not null) return MapReview(replay);

            var state = await _committer.ReadStateAsync(anchor.Stream, ct).ConfigureAwait(false);
            var commitBatch = BatchAfterOutcome(anchor, request);

            var outcome = state is null
                ? await RegisterInitialAsync(request, anchor, evidence, ct, commitBatch).ConfigureAwait(false)
                : await CommitObservationAsync(request, anchor, evidence, context, ct, commitBatch).ConfigureAwait(false);

            if (!outcome.Accepted)
            {
                if (outcome.ReasonCode == BatchEvidenceCommitCodes.DecisionStaleOrMismatched)
                {
                    // A concurrent update moved the stream. Adjudicate the fresh state instead of retrying blindly.
                    return MapReview(await ReviewOneAsync(anchor, context, ct).ConfigureAwait(false));
                }

                return Blocked(outcome.ReasonCode);
            }
        }

        // No outcome: this is the pre-retry check. Re-read the evidence and adjudicate.
        var contextAfter = Context(resendBlocked: request.Outcome?.IsAmbiguous == true);
        return MapReview(await ReviewOneAsync(anchor, contextAfter, ct).ConfigureAwait(false));
    }

    private async Task<RecoveryRegistrationResult> RegisterInitialAsync(
        RecoveryCoordinationRequest request, RecoveryBatchAnchor anchor, BatchEvidence evidence, CancellationToken ct,
        TransferBatch? commitBatch = null)
    {
        var coordinator = new RecoveryCoordinator(_committer!, _clock);
        return await coordinator.RegisterInitialAsync(
            PlanBinding(request), anchor, evidence, commitBatch ?? request.Batch!, request.ObservationId!, ct: ct)
            .ConfigureAwait(false);
    }

    private async Task<RecoveryRegistrationResult> CommitObservationAsync(
        RecoveryCoordinationRequest request,
        RecoveryBatchAnchor anchor,
        BatchEvidence evidence,
        RecoveryAdjudicationContext context,
        CancellationToken ct,
        TransferBatch? commitBatch = null)
    {
        var before = await ReviewOneAsync(anchor, context, ct).ConfigureAwait(false);
        var coordinator = new RecoveryCoordinator(_committer!, _clock);
        return await coordinator.CommitWithDecisionAsync(
            PlanBinding(request), anchor, evidence, commitBatch ?? request.Batch!,
            before.BoundDecision, before.Decision.NextAction, request.ObservationId!, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The batch row persisted with the observation keeps the receipt the outcome carried (the legacy
    /// ConfirmAsync did the same) and marks an explicit failure as Failed. An accepted outcome is NOT
    /// promoted to Verified here: the executor calls ConfirmAsync after the "remote" progress report,
    /// and the crash window between DecideAsync and ConfirmAsync is handled by the BeginRun recheck.
    /// </summary>
    private TransferBatch BatchAfterOutcome(RecoveryBatchAnchor anchor, RecoveryCoordinationRequest request)
    {
        var batch = request.Batch!;
        if (request.Outcome is not { } outcome) return batch;
        var receipt = outcome.Receipt;
        if (batch.Receipt is { } prior) receipt = LoadEvidence.Combine(prior, receipt);
        var failed = receipt.State == LoadState.Failed && receipt.Label == batch.Label &&
                     (receipt.TargetTable is null ||
                      string.Equals(receipt.TargetTable, anchor.Target.TargetTable, StringComparison.Ordinal));
        return batch with { Receipt = receipt, Stage = failed ? BatchStage.Failed : batch.Stage };
    }

    private async Task<RecoveryBatchReview> ReviewOneAsync(
        RecoveryBatchAnchor anchor, RecoveryAdjudicationContext context, CancellationToken ct)
    {
        var scan = await new RecoveryBatchScanner(_committer!)
            .ScanAsync([anchor], null, null, ct).ConfigureAwait(false);
        return RecoveryAdjudicator.Adjudicate(scan.Cursor.Snapshots, context).Batches.Single();
    }

    private RecoveryAdjudicationContext Context(bool resendBlocked = false) => new()
    {
        NowUtc = _clock.GetUtcNow(),
        Retry = _retry,
        RecheckBudgetRemaining = _recheckBudget,
        Prohibitions = resendBlocked ? RecoveryProhibition.Resend : RecoveryProhibition.None
    };

    private string? ValidateRequest(RecoveryCoordinationRequest request)
    {
        if (request.FormatVersion != 1) return "recovery_format_unsupported";
        if (request.Identity is null || request.ExpectedTarget is null) return "recovery_request_invalid";
        if (!Equals(request.Identity, _binding.Identity)) return "recovery_binding_mismatch";
        if (!Equals(request.ExpectedTarget, _binding.ExpectedTarget)) return "recovery_target_mismatch";
        if (!RecoveryDecisionBindingRules.IsStreamValid(BatchEvidenceStream.For(request.Identity, "probe")))
        {
            return "recovery_stream_invalid";
        }

        return null;
    }

    private async Task<RecoveryBatchReview?> FindReplayAsync(
        RecoveryBatchAnchor anchor, BatchEvidence candidate, RecoveryAdjudicationContext context, CancellationToken ct)
    {
        var existing = await _committer!.QueryAsync(anchor.Query, ct).ConfigureAwait(false);
        if (!existing.Any(e => SameLogicalObservation(e, candidate))) return null;
        return await ReviewOneAsync(anchor, context, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Identity of a logical observation (attempt, stage, source, remote state, transaction, rows).
    /// The wall-clock observation instant is deliberately excluded: retrying the same logical
    /// observation with the same observation id must be a no-op, not a second version.
    /// </summary>
    private static bool SameLogicalObservation(BatchEvidence left, BatchEvidence right) =>
        left.FormatVersion == right.FormatVersion &&
        left.Attempt == right.Attempt &&
        left.Stage == right.Stage &&
        left.Source == right.Source &&
        string.Equals(left.RemoteState, right.RemoteState, StringComparison.Ordinal) &&
        string.Equals(left.TransactionId, right.TransactionId, StringComparison.Ordinal) &&
        Equals(left.Rows, right.Rows) &&
        string.Equals(left.Digest, right.Digest, StringComparison.Ordinal) &&
        Equals(left.Range, right.Range) &&
        string.Equals(left.FirstErrorRef, right.FirstErrorRef, StringComparison.Ordinal);

    private BatchEvidence EvidenceFromOutcome(RecoveryBatchAnchor anchor, RecoveryCoordinationRequest request)
    {
        var outcome = request.Outcome!;
        var receipt = outcome.Receipt;
        var remote = outcome.RemoteStateRaw ?? (string.IsNullOrWhiteSpace(receipt.Status) ? null : receipt.Status);
        var rows = outcome.Rows;
        if (rows is null &&
            (receipt.LoadedRows is not null || receipt.FilteredRows is not null ||
             receipt.TotalRows is not null || receipt.UnselectedRows is not null))
        {
            rows = new BatchRowCounts
            {
                LoadedRows = receipt.LoadedRows,
                FilteredRows = receipt.FilteredRows,
                TotalRows = receipt.TotalRows,
                UnselectedRows = receipt.UnselectedRows
            };
        }

        return new BatchEvidence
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
            Attempt = request.Attempt is > 0 ? request.Attempt.Value : 1,
            Stage = BatchEvidenceStage.Observed,
            Source = outcome.Source,
            ObservedAtUtc = _clock.GetUtcNow(),
            RemoteState = remote,
            TransactionId = outcome.TransactionId,
            Rows = rows,
            FirstErrorRef = request.FirstErrorRef ?? outcome.FirstErrorRef
        };
    }

    private static RecoveryPlanBinding PlanBinding(RecoveryCoordinationRequest request) => new()
    {
        Identity = request.Identity,
        Target = request.ExpectedTarget,
        Binding = request.Binding
    };

    private async Task<(RecoveryBindingAudit Audit, string? Block)> AuditOldWorkAsync(
        RecoveryCoordinationRequest request, CancellationToken ct)
    {
        var identity = _binding.Identity;
        IReadOnlyList<OpenWork> work = [];
        if (_store is IRecoveryInventory inventory)
        {
            work = await inventory.ListOpenWorkAsync(identity.ProjectName, ct).ConfigureAwait(false);
        }

        var current = await _store.GetOpenBatchesAsync(identity, ct).ConfigureAwait(false);
        var audit = RecoveryBindingAuditor.Audit(PlanBinding(request), current, work);
        if (!audit.Compatible)
        {
            // Report the frozen execution-binding code for the persisted old work so diagnostics
            // can pinpoint the old batch (LastAudit.OldWork carries its label/mapping/binding).
            if (audit.OldWork.Count > 0)
            {
                var first = audit.OldWork[0];
                var check = _binding.Check(new ExecutionBindingReference
                {
                    ProjectName = first.ProjectName,
                    PipelineId = first.PipelineId,
                    MappingHash = first.MappingHash,
                    TargetKey = first.TargetKey
                });
                if (!check.IsSame) return (audit, check.Code);
            }

            return (audit, audit.ReasonCode);
        }

        // Closed historical evidence and checkpoints of an earlier mapping are NOT old work: a table
        // may legitimately switch e.g. from UpdateTime to ordered MLOG (a new MappingHash). They are
        // diagnostic clues only and are judged by the existing initialization / legacy-attestation
        // gates. Only still-open contradictory work blocks here (the inventory check above).
        return (audit, null);
    }

    /// <summary>
    /// Completes evidence for leftover Prepared/Dispatched batches using one real read-only target
    /// query each (no payload, no write, no resend). A durably Prepared batch never crossed the
    /// Dispatched transition, so it is closed as Failed just like the legacy reconciliation did, and
    /// the run re-reads its source data. Everything else is re-adjudicated on the appended evidence.
    /// </summary>
    private async Task<RecoveryRecheckOutcome> RecheckOpenBatchesAsync(
        RecoveryCoordinationRequest request, IReadOnlyList<TransferBatch> initialOpen, RecoveryLedger ledger,
        CancellationToken ct)
    {
        var needsRecheck = ledger.Batches.Any(b =>
            b.Outcome != RecoveryBatchOutcome.Verified || b.Anchor.LocalStage != BatchStage.Verified);
        if (!needsRecheck) return new RecoveryRecheckOutcome { Ledger = ledger };

        var receipts = new Dictionary<string, StreamLoadResult>(StringComparer.Ordinal);
        var changed = false;
        var issues = new List<RecoveryScanIssue>();

        foreach (var review in ledger.Batches)
        {
            var label = review.Anchor.Label;
            var batch = initialOpen.FirstOrDefault(b => string.Equals(b.Label, label, StringComparison.Ordinal));
            if (batch is null) continue;

            if (review.Outcome == RecoveryBatchOutcome.PreparedNotSent)
            {
                // Prepared is durably recorded before the Dispatched transition: no request was sent.
                // Close it as Failed (same as the legacy reconciliation) so the caller re-reads fresh
                // data into a new batch; this is not a resend of an unknown transaction.
                await _store.RecordBatchAsync(request.Identity, batch with { Stage = BatchStage.Failed }, ct)
                    .ConfigureAwait(false);
                changed = true;
                continue;
            }

            if (review.Outcome == RecoveryBatchOutcome.Verified &&
                review.Anchor.LocalStage == BatchStage.Verified && batch.Receipt is not null)
            {
                continue; // already fully verified and locally finalised
            }

            if (review.Outcome is RecoveryBatchOutcome.Failed or RecoveryBatchOutcome.Conflict
                or RecoveryBatchOutcome.CountMismatch or RecoveryBatchOutcome.Invalid
                or RecoveryBatchOutcome.LegacyUnverified or RecoveryBatchOutcome.Superseded
                or RecoveryBatchOutcome.Aborted)
            {
                // Terminal or manually reviewed states are not decided by a read-only status query.
                continue;
            }

            BatchTransportOutcome queried;
            try
            {
                queried = await _labelQuery!(label, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                // P1-1: never silently swallow a failed read-only recheck. Keep a sanitized diagnostic
                // (machine code + label + exception type/HResult; never the message/body, which may
                // carry credentials or remote bodies) and continue with the later labels, so one broken
                // probe cannot mask the remaining batches. The ledger stays unresolved for this label.
                issues.Add(new RecoveryScanIssue
                {
                    Code = "recovery_scan_label_query_failed",
                    Label = label,
                    ExceptionType = exception.GetType().Name,
                    HResult = exception.HResult,
                    ObservedAtUtc = _clock.GetUtcNow()
                });
                continue;
            }

            var merged = MergePreviousReceipt(batch.Receipt, queried);
            receipts[label] = merged.Receipt;

            var attempt = review.Attempt > 0 ? review.Attempt : 1;
            var pseudo = request with
            {
                Batch = batch,
                Outcome = merged,
                ObservationId = "recheck-" + Guid.NewGuid().ToString("N"),
                Attempt = attempt
            };
            var evidence = EvidenceFromOutcome(review.Anchor, pseudo);
            var state = await _committer!.ReadStateAsync(review.Anchor.Stream, ct).ConfigureAwait(false);
            var registration = state is null
                ? await RegisterInitialAsync(pseudo, review.Anchor, evidence, ct).ConfigureAwait(false)
                : await CommitObservationAsync(pseudo, review.Anchor, evidence, Context(), ct).ConfigureAwait(false);
            if (registration.Accepted) changed = true;
        }

        if (!changed) return new RecoveryRecheckOutcome { Ledger = ledger, Issues = issues };

        var openNow = await _store.GetOpenBatchesAsync(request.Identity, ct).ConfigureAwait(false);
        var anchorsNow = OrderAnchors(openNow);
        if (HasDuplicateLabels(anchorsNow))
        {
            await DropScanRoundAsync(ct).ConfigureAwait(false);
            if (LastScanState is { } current)
            {
                LastScanState = current with
                {
                    Invalidated = true,
                    InvalidationCode = "recovery_scan_duplicate_label",
                    BudgetExhausted = true
                };
            }

            return new RecoveryRecheckOutcome { Ledger = ledger, DuplicateLabel = true, Issues = issues };
        }

        // The evidence commits above changed evidence versions (and possibly the open set). The
        // persisted round is therefore stale: ScanRoundAsync invalidates it and rescans from the
        // first label under the same bounded cursor. A partial rescan never yields a final verdict.
        var roundNow = await ScanRoundAsync(anchorsNow, ct).ConfigureAwait(false);
        if (!roundNow.Progress.Complete)
        {
            return new RecoveryRecheckOutcome { Ledger = ledger, BudgetExhausted = true, Issues = issues };
        }

        var updated = RecoveryAdjudicator.Adjudicate(roundNow.Progress.Snapshots, Context());

        if (updated.Clear)
        {
            // C1's VerifiedLabels path requires the persisted batch to be Stage=Verified with a valid
            // receipt (ApplyVerifiedLabelsAsync). Promote a locally Dispatched-but-evidence-verified
            // batch so the caller only has to skip it; it is never re-sent.
            foreach (var review in updated.Batches.Where(b => b.Outcome == RecoveryBatchOutcome.Verified))
            {
                var batch = openNow.FirstOrDefault(b =>
                    string.Equals(b.Label, review.Anchor.Label, StringComparison.Ordinal));
                if (batch is null || batch.Stage == BatchStage.Verified && batch.Receipt is not null) continue;
                if (!receipts.TryGetValue(batch.Label, out var receipt))
                {
                    receipt = batch.Receipt;
                }

                if (receipt is null) continue;
                await _store.RecordBatchAsync(request.Identity,
                    batch with { Receipt = receipt, Stage = BatchStage.Verified }, ct).ConfigureAwait(false);
            }
        }

        return new RecoveryRecheckOutcome { Ledger = updated, Issues = issues };
    }

    /// <summary>
    /// Combines a previous receipt with the fresh read-only lookup the same way ConfirmAsync always
    /// did (LoadEvidence.Combine). An explicit conflict is carried as a distinct marker the
    /// adjudicator turns into a Conflict review (never a silent merge).
    /// </summary>
    private static BatchTransportOutcome MergePreviousReceipt(StreamLoadResult? prior, BatchTransportOutcome latest)
    {
        if (prior is null) return latest;

        var receipt = LoadEvidence.Combine(prior, latest.Receipt);
        if (receipt.Message == LoadEvidence.Conflict)
        {
            return latest with { RemoteStateRaw = "load_evidence_conflict", Rows = null };
        }

        return latest with { Receipt = receipt, RemoteStateRaw = receipt.Status, Rows = RowsFromReceipt(receipt) };
    }

    private static BatchRowCounts? RowsFromReceipt(StreamLoadResult receipt) =>
        receipt.LoadedRows.HasValue || receipt.FilteredRows.HasValue || receipt.TotalRows.HasValue ||
        receipt.UnselectedRows.HasValue
            ? new BatchRowCounts
            {
                LoadedRows = receipt.LoadedRows,
                FilteredRows = receipt.FilteredRows,
                TotalRows = receipt.TotalRows,
                UnselectedRows = receipt.UnselectedRows
            }
            : null;

    private static string[] VerifiedLabels(RecoveryLedger ledger) =>
        ledger.Batches.Where(b => b.Outcome == RecoveryBatchOutcome.Verified)
            .Select(b => b.Anchor.Label).ToArray();

    /// <summary>Maps a whole-round ledger into the one action C1 may execute.</summary>
    private RecoveryCoordinationResult Map(RecoveryLedger ledger)
    {
        var verifiedLabels = VerifiedLabels(ledger);
        if (ledger.Clear)
        {
            return new RecoveryCoordinationResult
            {
                Action = RecoveryNextAction.None,
                ReasonCode = "all_open_batches_verified",
                VerifiedLabels = verifiedLabels
            };
        }

        return MapReview(PickBlocking(ledger), verifiedLabels);
    }

    private static RecoveryBatchReview PickBlocking(RecoveryLedger ledger)
    {
        return ledger.Batches.FirstOrDefault(b => b.Decision.NextAction == RecoveryNextAction.ManualReview)
            ?? ledger.Batches.FirstOrDefault(b => b.Decision.NextAction == RecoveryNextAction.SendOriginal)
            ?? ledger.Batches.FirstOrDefault(b => b.Decision.NextAction == RecoveryNextAction.Recheck)
            ?? ledger.Batches.FirstOrDefault(b => b.Decision.NextAction == RecoveryNextAction.Wait)
            ?? ledger.Batches.First(b => b.Outcome != RecoveryBatchOutcome.Verified);
    }

    private RecoveryCoordinationResult MapReview(RecoveryBatchReview review) =>
        MapReview(review, VerifiedLabels(new RecoveryLedger { Batches = [review], EvaluatedAtUtc = _clock.GetUtcNow() }));

    private RecoveryCoordinationResult MapReview(RecoveryBatchReview review, IReadOnlyList<string> verifiedLabels) => new()
    {
        Action = review.Decision.NextAction,
        ReasonCode = review.Decision.ReasonCode,
        Prohibitions = review.Decision.Prohibitions,
        ManualReviewRequired = review.Decision.ManualReviewRequired,
        ManualReviewCode = review.Decision.ManualReviewCode,
        RecheckAfterUtc = review.Decision.RecheckAfterUtc,
        EvidenceVersion = review.EvidenceVersion > 0 ? review.EvidenceVersion : null,
        BoundDecision = review.BoundDecision,
        VerifiedLabels = verifiedLabels
    };

    private static RecoveryCoordinationResult Blocked(string reason) => new()
    {
        Action = RecoveryNextAction.ManualReview,
        ReasonCode = reason,
        ManualReviewRequired = true,
        ManualReviewCode = reason,
        Prohibitions = RecoveryWatermarkSafety.ProgressProhibitions | RecoveryProhibition.Resend
    };

    private sealed record RecoveryRecheckOutcome
    {
        public required RecoveryLedger Ledger { get; init; }
        public bool BudgetExhausted { get; init; }
        public bool DuplicateLabel { get; init; }
        public IReadOnlyList<RecoveryScanIssue> Issues { get; init; } = [];
    }

    private sealed record RecoveryScanRound(
        RecoveryScanProgress Progress, bool Invalidated, string? InvalidationCode);

    /// <summary>Complete Label ordinal order; the sorted order is the identity of the cursor position.</summary>
    private RecoveryBatchAnchor[] OrderAnchors(IReadOnlyList<TransferBatch> open) =>
        open.Select(batch => RecoveryBatchAnchor.FromBatch(_binding.Identity, _binding.ExpectedTarget, batch))
            .OrderBy(anchor => anchor.Label, StringComparer.Ordinal)
            .ToArray();

    private static bool HasDuplicateLabels(IReadOnlyList<RecoveryBatchAnchor> anchors)
    {
        for (var i = 1; i < anchors.Count; i++)
        {
            if (string.Equals(anchors[i - 1].Label, anchors[i].Label, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private Task DropScanRoundAsync(CancellationToken ct) =>
        _scanProgress.DeleteRecoveryScanProgressAsync(_binding.Identity, ct);

    private RecoveryCoordinationResult BudgetExhausted() => new()
    {
        Action = RecoveryNextAction.Recheck,
        ReasonCode = "recovery_scan_budget_exhausted",
        Prohibitions = RecoveryWatermarkSafety.ProgressProhibitions | RecoveryProhibition.Resend,
        RecheckAfterUtc = _clock.GetUtcNow() + TimeSpan.FromSeconds(30),
        VerifiedLabels = []
    };

    /// <summary>
    /// Verifies a persisted round against the current open set: same ordered anchors (label, stage,
    /// digest, range, binding), a valid cursor shape and, for a complete round, the recorded
    /// label+stage+evidence-version fingerprint. Any mismatch returns a machine code so the caller
    /// safely invalidates the old round instead of stitching snapshots together.
    /// </summary>
    private static string? ScanProgressProblem(
        RecoveryScanProgress progress, IReadOnlyList<RecoveryBatchAnchor> anchors, string setFingerprint)
    {
        if (progress.FormatVersion != RecoveryScanProgress.CurrentFormatVersion)
        {
            return "recovery_scan_progress_unsupported";
        }

        if (progress.BatchCount != anchors.Count ||
            !string.Equals(progress.SetFingerprint, setFingerprint, StringComparison.Ordinal))
        {
            return "recovery_scan_set_changed";
        }

        if (progress.NextIndex < 0 || progress.NextIndex > progress.BatchCount ||
            progress.Snapshots.Count != progress.NextIndex)
        {
            return "recovery_scan_cursor_invalid";
        }

        for (var i = 0; i < progress.NextIndex; i++)
        {
            if (!Equals(progress.Snapshots[i].Anchor, anchors[i]))
            {
                return "recovery_scan_set_changed";
            }
        }

        if (progress.Complete)
        {
            if (progress.NextIndex != anchors.Count) return "recovery_scan_cursor_invalid";
            if (string.IsNullOrEmpty(progress.ScanSetFingerprint)) return "recovery_scan_fingerprint_missing";
            if (!string.Equals(progress.ScanSetFingerprint,
                    RecoveryScanFingerprint.ForRound(progress.Snapshots), StringComparison.Ordinal))
            {
                return "recovery_scan_fingerprint_mismatch";
            }
        }
        else if (progress.ScanSetFingerprint is not null || progress.NextIndex == anchors.Count)
        {
            return "recovery_scan_fingerprint_mismatch";
        }

        return null;
    }

    private async Task<bool> SnapshotsStillCurrentAsync(
        IReadOnlyList<RecoveryBatchSnapshot> snapshots, CancellationToken ct)
    {
        foreach (var snapshot in snapshots)
        {
            var current = await _committer!.ReadStateAsync(snapshot.Anchor.Stream, ct).ConfigureAwait(false);
            if ((current?.Version ?? 0) != snapshot.EvidenceVersion)
            {
                return false;
            }
        }

        return true;
    }

    private static RecoveryScanState ToScanState(
        RecoveryScanProgress progress, int queriesThisPass, bool invalidated, string? invalidationCode) => new()
    {
        SetFingerprint = progress.SetFingerprint,
        ScanSetFingerprint = progress.ScanSetFingerprint,
        BatchCount = progress.BatchCount,
        NextIndex = progress.NextIndex,
        QueriesUsed = progress.QueriesUsed,
        QueriesThisPass = queriesThisPass,
        Passes = progress.Passes,
        Complete = progress.Complete,
        BudgetExhausted = !progress.Complete,
        Invalidated = invalidated,
        InvalidationCode = invalidationCode,
        ScannedLabels = progress.Snapshots.Select(snapshot => snapshot.Anchor.Label).ToArray(),
        Issues = progress.Issues,
        Snapshots = progress.Snapshots
    };

    private static RecoveryScanProgress NewScanProgress(
        string setFingerprint, int batchCount, DateTimeOffset now) => new()
    {
        SetFingerprint = setFingerprint,
        BatchCount = batchCount,
        StartedAtUtc = now,
        UpdatedAtUtc = now
    };

    /// <summary>
    /// Runs/reuses the durable round for the current ordered anchors. A partial round resumes exactly
    /// where the previous budget ran out; a completed round is only reused after its evidence versions
    /// are re-verified, and any set/evidence change discards it and safely rescans from the first label.
    /// </summary>
    private async Task<RecoveryScanRound> ScanRoundAsync(
        IReadOnlyList<RecoveryBatchAnchor> anchors, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var setFingerprint = RecoveryScanFingerprint.ForSet(anchors);

        var stored = await _scanProgress.GetRecoveryScanProgressAsync(_binding.Identity, ct).ConfigureAwait(false);
        var invalidated = false;
        string? invalidationCode = null;
        RecoveryScanProgress? progress = null;

        if (stored is not null)
        {
            var problem = ScanProgressProblem(stored, anchors, setFingerprint);
            if (problem is null)
            {
                progress = stored;
            }
            else
            {
                invalidated = true;
                invalidationCode = problem;
            }
        }

        if (progress is { Complete: true })
        {
            if (await SnapshotsStillCurrentAsync(progress.Snapshots, ct).ConfigureAwait(false))
            {
                LastScanState = ToScanState(progress, 0, invalidated, invalidationCode);
                return new RecoveryScanRound(progress, invalidated, invalidationCode);
            }

            // A complete round is only a snapshot: once any batch's evidence version moved on, the
            // old round can no longer be adjudicated. Drop it and safely rescan the whole set.
            invalidated = true;
            invalidationCode = "recovery_scan_evidence_version_changed";
            progress = null;
        }

        progress ??= NewScanProgress(setFingerprint, anchors.Count, now);
        var usedThisCall = 0;
        while (true)
        {
            var remaining = _maxScanQueries == int.MaxValue
                ? int.MaxValue
                : Math.Max(0, _maxScanQueries - usedThisCall);
            var cursor = new RecoveryScanCursor
            {
                NextIndex = progress.NextIndex,
                Complete = false,
                QueriesUsed = progress.QueriesUsed,
                BatchCount = anchors.Count,
                Snapshots = progress.Snapshots
            };

            var pass = await new RecoveryBatchScanner(_committer!)
                .ScanAsync(anchors, cursor, RecoveryScanBudget.Of(remaining), ct).ConfigureAwait(false);

            usedThisCall += pass.QueriesThisPass;
            progress = progress with
            {
                NextIndex = pass.Cursor.NextIndex,
                Complete = pass.Cursor.Complete,
                QueriesUsed = pass.Cursor.QueriesUsed,
                Passes = progress.Passes + 1,
                Snapshots = pass.Cursor.Snapshots,
                UpdatedAtUtc = _clock.GetUtcNow()
            };

            if (!pass.Cursor.Complete)
            {
                await _scanProgress.SaveRecoveryScanProgressAsync(_binding.Identity, progress, ct)
                    .ConfigureAwait(false);
                LastScanState = ToScanState(progress, pass.QueriesThisPass, invalidated, invalidationCode);
                return new RecoveryScanRound(progress, invalidated, invalidationCode);
            }

            // The whole open set was probed. Only now may the round become final: every snapshot's
            // evidence version must still equal the current state version, otherwise snapshots from
            // different evidence versions would be stitched into an unaudited "complete" round.
            if (await SnapshotsStillCurrentAsync(progress.Snapshots, ct).ConfigureAwait(false))
            {
                progress = progress with
                {
                    ScanSetFingerprint = RecoveryScanFingerprint.ForRound(progress.Snapshots),
                    UpdatedAtUtc = _clock.GetUtcNow()
                };
                await _scanProgress.SaveRecoveryScanProgressAsync(_binding.Identity, progress, ct)
                    .ConfigureAwait(false);
                LastScanState = ToScanState(progress, pass.QueriesThisPass, invalidated, invalidationCode);
                return new RecoveryScanRound(progress, invalidated, invalidationCode);
            }

            // Evidence changed while the round was being probed: discard the whole round (never keep
            // a mix) and restart from the first label, bounded by the same per-call query budget.
            invalidated = true;
            invalidationCode = "recovery_scan_evidence_version_changed";
            await DropScanRoundAsync(ct).ConfigureAwait(false);
            var restartNow = _clock.GetUtcNow();
            progress = NewScanProgress(setFingerprint, anchors.Count, restartNow);
            if (usedThisCall >= _maxScanQueries)
            {
                LastScanState = ToScanState(progress, pass.QueriesThisPass, invalidated, invalidationCode);
                return new RecoveryScanRound(progress, invalidated, invalidationCode);
            }
        }
    }

    private async Task MergeScanIssuesAsync(IReadOnlyList<RecoveryScanIssue> issues, CancellationToken ct)
    {
        if (issues.Count == 0) return;

        var state = LastScanState;
        if (state is null) return;

        var merged = state.Issues.Concat(issues).ToArray();
        LastScanState = state with { Issues = merged };

        var progress = await _scanProgress.GetRecoveryScanProgressAsync(_binding.Identity, ct).ConfigureAwait(false);
        if (progress is null) return;
        await _scanProgress.SaveRecoveryScanProgressAsync(_binding.Identity,
            progress with { Issues = merged, UpdatedAtUtc = _clock.GetUtcNow() }, ct).ConfigureAwait(false);
    }
}
