using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Core.Pipeline;

namespace LetheWake.Core.Recovery;

/// <summary>
/// W3-03 read/controlled-recovery service. Read methods use the project-scoped store snapshot only:
/// they never initialize SQLite, write, approve or dispatch a PUT. Recheck is an explicit POST that
/// appends read-only remote evidence; execute is an explicit POST guarded by a server token, the
/// original target lock, fresh evidence/config/mapping checks and a one-shot consumption.
/// </summary>
public sealed class RecoveryReviewService
{
    private static readonly int s_allRecoveryProhibitions = (int)(
        RecoveryReplacementPlanner.PreviewProhibitions | RecoveryProhibition.DeleteEvidence);

    private static readonly string[] s_safePrerequisites =
    [
        "review_store_available",
        "audit_store_available",
        "local_reconciliation_store_available",
        "trusted_binding",
        "current_plan_binding",
        "verified_evidence",
        "engine_commit_progress_decision",
        "local_stage_requires_reconciliation",
        "project_ledger_clear",
        "no_pending_operations",
        "no_incompatible_work",
        "no_conflicting_prohibitions",
        "editing_enabled",
        "reliable_operator"
    ];

    private readonly IStateStore _state;
    private readonly IConnectorRegistry _registry;
    private readonly TimeProvider _time;

    public RecoveryReviewService(IStateStore state, IConnectorRegistry registry, TimeProvider? timeProvider = null)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>A non-blank, bounded, control-character-free local operator/session identifier.</summary>
    public static bool IsReliableOperator(string? operatorId) =>
        !string.IsNullOrWhiteSpace(operatorId) && operatorId.Length <= 96 &&
        string.Equals(operatorId, operatorId.Trim(), StringComparison.Ordinal) &&
        operatorId.All(c => c >= 32 && c is not '\u007f');

    public async Task<RecoveryReviewPage> ListAsync(
        LetheWakeConfig config, string configVersion, RecoveryReviewQuery query,
        bool enableEditing, string? operatorId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(config.ProjectName);
        var normalizedStatus = NormalizeStatus(query.Status);
        if (query.Page < 1)
        {
            throw new RecoveryReviewException("recovery_page_invalid", 400);
        }

        if (query.PageSize is < 1 or > 100)
        {
            throw new RecoveryReviewException("recovery_page_size_invalid", 400);
        }

        var data = await LoadAsync(config, configVersion, enableEditing, operatorId, ct).ConfigureAwait(false);
        var table = string.IsNullOrWhiteSpace(query.Table) ? null : query.Table.Trim();
        var pipelineId = string.IsNullOrWhiteSpace(query.PipelineId) ? null : query.PipelineId.Trim();
        var text = string.IsNullOrWhiteSpace(query.Q) ? null : query.Q.Trim();

        var filtered = data.Items
            .Where(item => table is null || string.Equals(item.TableName, table, StringComparison.OrdinalIgnoreCase))
            .Where(item => pipelineId is null ||
                string.Equals(item.Anchor.Identity.PipelineId, pipelineId, StringComparison.Ordinal))
            .Where(item => StatusMatches(item.Status, normalizedStatus))
            .Where(item => text is null ||
                item.Label.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                item.TableName.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                item.Anchor.Identity.PipelineId.Contains(text, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.Label, StringComparer.Ordinal)
            .ThenBy(item => item.Anchor.Identity.PipelineId, StringComparer.Ordinal)
            .ThenBy(item => item.Anchor.Identity.MappingHash, StringComparer.Ordinal)
            .ThenBy(item => item.Anchor.Identity.TargetKey, StringComparer.Ordinal)
            .ThenBy(item => item.TableName, StringComparer.Ordinal)
            .ToArray();

        var total = filtered.Length;
        var totalPages = total == 0 ? 0 : (total + query.PageSize - 1) / query.PageSize;
        var pageItems = filtered
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToArray();
        var filteredCounts = BuildCounts(filtered);

        return new RecoveryReviewPage
        {
            ProjectName = config.ProjectName,
            ConfigVersion = configVersion,
            EvaluatedAtUtc = _time.GetUtcNow(),
            Page = query.Page,
            PageSize = query.PageSize,
            Total = total,
            TotalBatches = data.Items.Count,
            TotalPages = totalPages,
            VerifiedCount = data.Counts.VerifiedCount,
            PendingCount = data.Counts.PendingCount,
            UnknownCount = data.Counts.UnknownCount,
            ConflictCount = data.Counts.ConflictCount,
            FailedCount = data.Counts.FailedCount,
            VerifiedRows = data.Counts.VerifiedRows,
            ExpectedRows = data.Counts.ExpectedRows,
            Counts = data.Counts,
            FilteredCounts = filteredCounts,
            Table = table,
            PipelineId = pipelineId,
            Status = normalizedStatus,
            Q = text,
            Items = pageItems
        };
    }

    public async Task<RecoveryReviewBatch?> GetAsync(
        LetheWakeConfig config, string configVersion, string label,
        bool enableEditing, string? operatorId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var data = await LoadAsync(config, configVersion, enableEditing, operatorId, ct).ConfigureAwait(false);
        return FindExact(data, label);
    }

    /// <summary>
    /// Read-only project classification for the console summary: one SQLite snapshot, zero remote
    /// calls and zero writes. It is equivalent to LoadAsync(enableEditing: false, operatorId: null).
    /// </summary>
    public async Task<IReadOnlyList<RecoveryReviewBatch>> ClassifyProjectBatchesReadOnlyAsync(
        LetheWakeConfig config, string configVersion, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(config.ProjectName);
        var data = await LoadAsync(config, configVersion, enableEditing: false, operatorId: null, ct)
            .ConfigureAwait(false);
        return data.Items;
    }

    public async Task<RecoveryReviewPlanResult> PlanAsync(
        LetheWakeConfig config, string configVersion, string label, RecoveryReviewExpectation? expectation,
        RecoveryApprovalStore approvals, bool enableEditing, string? operatorId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(approvals);
        return await PlanCoreAsync(config, configVersion, label, expectation, approvals, enableEditing, operatorId,
            issueApproval: true, sessionId: null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Read-only preview of the replacement and safe-action eligibility. It never issues a token,
    /// so a plan response can never be replayed as an approval.
    /// </summary>
    public async Task<RecoveryReviewPlanResult> PreviewPlanAsync(
        LetheWakeConfig config, string configVersion, string label, RecoveryReviewExpectation? expectation,
        bool enableEditing, string? operatorId, CancellationToken ct) =>
        await PlanCoreAsync(config, configVersion, label, expectation, approvals: null, enableEditing, operatorId,
            issueApproval: false, sessionId: null, ct).ConfigureAwait(false);

    /// <summary>
    /// Explicitly issue a one-shot approval bound to a server-verified local operator session.
    /// The session id is a non-sensitive binding value; the token itself is only returned once.
    /// </summary>
    public async Task<RecoveryReviewPlanResult> IssueApprovalAsync(
        LetheWakeConfig config, string configVersion, string label, RecoveryReviewExpectation? expectation,
        RecoveryApprovalStore approvals, bool enableEditing, string? operatorId, string sessionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(approvals);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return await PlanCoreAsync(config, configVersion, label, expectation, approvals, enableEditing, operatorId,
            issueApproval: true, sessionId, ct).ConfigureAwait(false);
    }

    private async Task<RecoveryReviewPlanResult> PlanCoreAsync(
        LetheWakeConfig config, string configVersion, string label, RecoveryReviewExpectation? expectation,
        RecoveryApprovalStore? approvals, bool enableEditing, string? operatorId, bool issueApproval,
        string? sessionId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var data = await LoadAsync(config, configVersion, enableEditing, operatorId, ct).ConfigureAwait(false);
        var batch = FindExact(data, label) ?? throw new RecoveryReviewException("recovery_batch_not_found", 404);
        ValidateExpectation(expectation, config.ProjectName, batch);
        var safe = EvaluateSafeAction(batch, data, enableEditing, operatorId);
        var scope = new RecoveryReplacementScope();
        var preview = RecoveryReplacementPlanner.Preview(data.Ledger, scope);
        if (!batch.TrustedBinding || data.Drafts.Any(d => !d.Trusted))
        {
            var stops = preview.StopReasons.ToList();
            stops.Add("trusted_binding_unavailable");
            preview = preview with
            {
                PreviewReady = false,
                ReasonCode = "controlled_recovery_blocked",
                StopReasons = stops,
                StopPoint = "stopped_uncertain_work_no_switch",
                PreviewSteps = []
            };
        }

        var reliableOperator = IsReliableOperator(operatorId);
        RecoveryApprovalIssue? issue = null;
        string? approvalBlocked = null;
        if (!safe.Allowed)
        {
            approvalBlocked = safe.ReasonCode;
        }
        else if (!enableEditing)
        {
            approvalBlocked = "editing_disabled";
        }
        else if (!reliableOperator)
        {
            approvalBlocked = "operator_required";
        }
        else if (!issueApproval)
        {
            approvalBlocked = null;
        }
        else
        {
            var context = new RecoveryApprovalContext(
                batch.Anchor.Identity.ProjectName,
                batch.Anchor.Identity.PipelineId,
                batch.Anchor.Identity.MappingHash,
                batch.Anchor.Identity.TargetKey,
                batch.Label,
                RecoverySafeActionCodes.AcknowledgeVerifiedBatch,
                configVersion,
                batch.EvidenceVersion,
                operatorId!,
                sessionId);
            issue = approvals!.Issue(context);
        }

        return new RecoveryReviewPlanResult
        {
            ProjectName = config.ProjectName,
            ConfigVersion = configVersion,
            Label = batch.Label,
            EvidenceVersion = batch.EvidenceVersion,
            EvidenceStateVersion = batch.EvidenceStateVersion,
            Batch = batch,
            SafeAction = new RecoveryReviewSafeActionPlan
            {
                Action = RecoverySafeActionCodes.AcknowledgeVerifiedBatch,
                Allowed = safe.Allowed,
                ReasonCode = safe.ReasonCode,
                Prerequisites = s_safePrerequisites,
                MissingPrerequisites = safe.MissingPrerequisites,
                Executed = false
            },
            ReplacementPreview = preview,
            IssuedApproval = issue is not null,
            ApprovalBlockedReason = approvalBlocked,
            Action = safe.Allowed ? RecoverySafeActionCodes.AcknowledgeVerifiedBatch : null,
            OperatorId = reliableOperator ? operatorId : null,
            Token = issue?.Token,
            IssuedAtUtc = issue?.IssuedAtUtc,
            ExpiresAtUtc = issue?.ExpiresAtUtc,
            Prohibitions = ProhibitionNames(s_allRecoveryProhibitions)
        };
    }

    public async Task<RecoveryReviewRecheckResult> RecheckAsync(
        LetheWakeConfig config, string configVersion, string label, RecoveryReviewExpectation? expectation,
        bool enableEditing, string? operatorId, Func<string?>? currentConfigVersion, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);

        if (_state is not IRecoveryReviewStore readStore ||
            _state is not IBatchEvidenceCommitter committer ||
            _state is not IRecoveryReviewAuditStore auditStore)
        {
            throw new RecoveryReviewException("durable_state_required", 503);
        }

        var initial = await LoadAsync(config, configVersion, enableEditing, operatorId, ct).ConfigureAwait(false);
        var initialBatch = FindExact(initial, label) ?? throw new RecoveryReviewException("recovery_batch_not_found", 404);
        var initialDraft = FindDraft(initial, initialBatch);
        if (!IsReliableOperator(operatorId))
        {
            var auditId = await AppendAuditAsync(auditStore, initialBatch.Anchor.Identity, initialBatch.Label,
                "recovery.recheck", "denied", operatorId, configVersion, initialBatch.EvidenceVersion,
                "operator_required", "reliable_operator_required", ct).ConfigureAwait(false);
            throw new RecoveryReviewException("operator_required", 403, auditId);
        }

        if (config.Tables.FirstOrDefault(t => string.Equals(t.Name, initialBatch.TableName, StringComparison.Ordinal))
            is { } initialTable)
        {
            // Freeze the selected table/config before taking the target lock.
            config = ExecutionBindingFactory.CreateContext(config, initialTable).GetFrozenConfig();
        }

        try
        {
            ValidateExpectation(expectation, config.ProjectName, initialBatch);
            if (!initialBatch.TrustedBinding)
            {
                throw new RecoveryReviewException(
                    initialBatch.Availability.RecheckBlockedReason ?? "recovery_binding_mismatch");
            }

            if (!initialBatch.Availability.CanRecheck)
            {
                throw new RecoveryReviewException(
                    initialBatch.Availability.RecheckBlockedReason ?? "recovery_recheck_not_available");
            }
        }
        catch (RecoveryReviewException ex)
        {
            var auditId = await AppendAuditAsync(auditStore, initialBatch.Anchor.Identity, initialBatch.Label,
                "recovery.recheck", "denied", operatorId, configVersion, initialBatch.EvidenceVersion, ex.Code,
                "request_validation_failed", ct).ConfigureAwait(false);
            throw new RecoveryReviewException(ex.Code, ex.StatusCode, auditId);
        }

        var lease = await _state.TryAcquireTableLockAsync("target", initialBatch.Anchor.Identity.TargetKey, ct)
            .ConfigureAwait(false);
        if (lease is null)
        {
            var auditId = await AppendAuditAsync(auditStore, initialBatch.Anchor.Identity, initialBatch.Label,
                "recovery.recheck", "denied", operatorId, configVersion, initialBatch.EvidenceVersion, "target_busy",
                "target_lock_unavailable", ct).ConfigureAwait(false);
            throw new RecoveryReviewException("target_busy", 409, auditId);
        }

        await using (lease.ConfigureAwait(false))
        {
            if (currentConfigVersion is not null)
            {
                var nowVersion = currentConfigVersion();
                if (!string.Equals(nowVersion, configVersion, StringComparison.Ordinal))
                {
                    var auditId = await AppendAuditAsync(auditStore, initialBatch.Anchor.Identity, initialBatch.Label,
                        "recovery.recheck", "denied", operatorId, configVersion, initialBatch.EvidenceVersion,
                        "config_version_conflict", "locked_config_version_changed", ct).ConfigureAwait(false);
                    throw new RecoveryReviewException("config_version_conflict", 409, auditId);
                }
            }

            var data = await LoadAsync(config, configVersion, enableEditing, operatorId, ct).ConfigureAwait(false);
            var batch = FindExact(data, label);
            if (batch is null)
            {
                var auditId = await AppendAuditAsync(auditStore, initialDraft.Anchor.Identity, label,
                    "recovery.recheck", "denied", operatorId, configVersion, initialBatch.EvidenceVersion,
                    "recovery_batch_missing", "locked_batch_missing", ct).ConfigureAwait(false);
                throw new RecoveryReviewException("recovery_batch_missing", 409, auditId);
            }

            try
            {
                ValidateExpectation(expectation, config.ProjectName, batch);
                if (!batch.TrustedBinding || !batch.Availability.CanRecheck)
                {
                    throw new RecoveryReviewException(
                        batch.Availability.RecheckBlockedReason ?? "recovery_recheck_not_available");
                }
            }
            catch (RecoveryReviewException ex)
            {
                var auditId = await AppendAuditAsync(auditStore, batch.Anchor.Identity, batch.Label,
                    "recovery.recheck", "denied", operatorId, configVersion, batch.EvidenceVersion, ex.Code,
                    "locked_request_validation_failed", ct).ConfigureAwait(false);
                throw new RecoveryReviewException(ex.Code, ex.StatusCode, auditId);
            }

            var draft = FindDraft(data, batch);
            BatchTransportOutcome outcome;
            try
            {
                var context = ExecutionBindingFactory.CreateContext(config, draft.Table);
                var frozenConfig = context.GetFrozenConfig();
                var frozenTable = context.GetFrozenTable();
                var provider = _registry.Resolve("sink", PlanCompiler.TargetId(frozenConfig, frozenTable));
                await using var target = IBatchTarget.Open(frozenConfig, frozenTable, provider,
                    CompressionNegotiationRules.ForExplicit(CompressionKind.None));
                outcome = await RecoveryRunOptionsBuilder.QueryEvidenceAsync(target, label, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var code = SafeFailureCode(ex, "recovery_readonly_query_failed");
                var auditId = await AppendAuditAsync(auditStore, batch.Anchor.Identity, batch.Label,
                    "recovery.recheck", "unavailable", operatorId, configVersion, batch.EvidenceVersion, code,
                    "readonly_target_query_failed_no_evidence_appended", ct).ConfigureAwait(false);
                var refreshed = await GetAsync(config, configVersion, label, enableEditing, operatorId, ct)
                    .ConfigureAwait(false) ?? batch;
                return new RecoveryReviewRecheckResult
                {
                    ProjectName = config.ProjectName,
                    ConfigVersion = configVersion,
                    Label = label,
                    LocalEffect = "append_audit_only",
                    RecheckSucceeded = false,
                    EvidenceAppended = false,
                    DuplicateSuppressed = false,
                    ReasonCode = code,
                    OperatorId = operatorId,
                    AuditId = auditId,
                    Batch = refreshed,
                    EvidenceVersion = refreshed.EvidenceVersion,
                    EvidenceStateVersion = refreshed.EvidenceStateVersion
                };
            }

            var receipt = outcome.Receipt;
            if (outcome.Source is BatchEvidenceSource.Unknown or BatchEvidenceSource.LocalJournal or
                    BatchEvidenceSource.ManualAttestation or BatchEvidenceSource.PutResponse ||
                (!string.IsNullOrWhiteSpace(receipt.Label) &&
                    !string.Equals(receipt.Label, batch.Label, StringComparison.Ordinal)) ||
                (receipt.TargetTable is not null &&
                    !string.Equals(receipt.TargetTable, batch.Anchor.Target.TargetTable, StringComparison.Ordinal)))
            {
                var code = receipt.Label is not null &&
                           !string.Equals(receipt.Label, batch.Label, StringComparison.Ordinal)
                    ? "recovery_target_receipt_mismatch"
                    : receipt.TargetTable is not null &&
                      !string.Equals(receipt.TargetTable, batch.Anchor.Target.TargetTable, StringComparison.Ordinal)
                        ? "recovery_target_receipt_mismatch"
                        : "recovery_query_source_untrusted";
                var auditId = await AppendAuditAsync(auditStore, batch.Anchor.Identity, batch.Label,
                    "recovery.recheck", "denied", operatorId, configVersion, batch.EvidenceVersion, code,
                    "readonly_query_result_not_identity_trusted", ct).ConfigureAwait(false);
                var refreshed = await GetAsync(config, configVersion, label, enableEditing, operatorId, ct)
                    .ConfigureAwait(false) ?? batch;
                return new RecoveryReviewRecheckResult
                {
                    ProjectName = config.ProjectName,
                    ConfigVersion = configVersion,
                    Label = label,
                    LocalEffect = "append_audit_only",
                    RecheckSucceeded = false,
                    EvidenceAppended = false,
                    DuplicateSuppressed = false,
                    ReasonCode = code,
                    OperatorId = operatorId,
                    AuditId = auditId,
                    Batch = refreshed,
                    EvidenceVersion = refreshed.EvidenceVersion,
                    EvidenceStateVersion = refreshed.EvidenceStateVersion
                };
            }

            var attempt = batch.Attempt > 0 ? batch.Attempt : 1;
            var rows = outcome.Rows ?? RowsFromReceipt(receipt);
            var candidate = new BatchEvidence
            {
                ProjectName = batch.Anchor.Identity.ProjectName,
                PipelineId = batch.Anchor.Identity.PipelineId,
                MappingHash = batch.Anchor.Identity.MappingHash,
                TargetKey = batch.Anchor.Identity.TargetKey,
                TargetInstance = batch.Anchor.Target.TargetInstance,
                TargetDatabase = batch.Anchor.Target.TargetDatabase,
                TargetTable = batch.Anchor.Target.TargetTable,
                Label = batch.Anchor.Label,
                Digest = batch.Anchor.Digest,
                Range = batch.Anchor.Range,
                Attempt = attempt,
                Stage = BatchEvidenceStage.Observed,
                Source = outcome.Source,
                ObservedAtUtc = _time.GetUtcNow(),
                RemoteState = outcome.RemoteStateRaw ?? receipt.Status,
                TransactionId = outcome.TransactionId,
                Rows = rows,
                // The earliest failure reference is preserved; a later success never overwrites it.
                FirstErrorRef = batch.FirstErrorRef ?? outcome.FirstErrorRef
            };

            var snapshot = await readStore.ReadReviewStreamAsync(batch.Anchor.Stream, ct).ConfigureAwait(false);
            if (snapshot.Evidence.Any(existing => SameLogicalObservation(existing, candidate)))
            {
                var refreshed = await GetAsync(config, configVersion, label, enableEditing, operatorId, ct)
                    .ConfigureAwait(false) ?? batch;
                var auditId = await AppendAuditAsync(auditStore, refreshed.Anchor.Identity, label,
                    "recovery.recheck", "duplicate", operatorId, configVersion, refreshed.EvidenceVersion,
                    "recheck_duplicate_suppressed", "same_logical_observation_already_present", ct)
                    .ConfigureAwait(false);
                return new RecoveryReviewRecheckResult
                {
                    ProjectName = config.ProjectName,
                    ConfigVersion = configVersion,
                    Label = label,
                    LocalEffect = "append_evidence_only",
                    RecheckSucceeded = true,
                    EvidenceAppended = false,
                    DuplicateSuppressed = true,
                    ReasonCode = "recheck_duplicate_suppressed",
                    OperatorId = operatorId,
                    AuditId = auditId,
                    ObservedRemoteState = candidate.RemoteState,
                    ObservedRows = rows,
                    Batch = refreshed,
                    EvidenceVersion = refreshed.EvidenceVersion,
                    EvidenceStateVersion = refreshed.EvidenceStateVersion
                };
            }

            var planBinding = new RecoveryPlanBinding
            {
                Identity = batch.Anchor.Identity,
                Target = batch.Anchor.Target,
                Binding = batch.Anchor.Binding
            };
            var coordinator = new RecoveryCoordinator(committer, _time);
            var observationId = "w3r-" + Guid.NewGuid().ToString("N");
            var currentState = await committer.ReadStateAsync(batch.Anchor.Stream, ct).ConfigureAwait(false);
            RecoveryRegistrationResult registration;
            if (currentState is null)
            {
                registration = await coordinator.RegisterInitialAsync(planBinding, batch.Anchor, candidate,
                    draft.Batch, observationId, false, ct).ConfigureAwait(false);
            }
            else
            {
                var currentReview = RecoveryAdjudicator.Evaluate(batch.Anchor, currentState, snapshot.Evidence,
                    snapshot.Legacy, new RecoveryAdjudicationContext
                    {
                        NowUtc = _time.GetUtcNow(),
                        RecheckBudgetRemaining = 3
                    });
                var required = currentReview.Decision.NextAction;
                if (required is not (RecoveryNextAction.Recheck or RecoveryNextAction.Wait))
                {
                    var code = "recovery_recheck_decision_unavailable";
                    var auditId = await AppendAuditAsync(auditStore, batch.Anchor.Identity, label,
                        "recovery.recheck", "denied", operatorId, configVersion, batch.EvidenceVersion, code,
                        "current_decision_does_not_authorize_recheck_evidence", ct).ConfigureAwait(false);
                    throw new RecoveryReviewException(code, 409, auditId);
                }

                registration = await coordinator.CommitWithDecisionAsync(planBinding, batch.Anchor, candidate,
                    currentState.Batch, currentReview.BoundDecision, required, observationId, ct)
                    .ConfigureAwait(false);
            }

            if (!registration.Accepted)
            {
                var status = registration.Outcome == BatchEvidenceCommitOutcome.Unavailable ? 503 : 409;
                if (registration.Outcome == BatchEvidenceCommitOutcome.Duplicate)
                {
                    // Idempotent duplicate is not a failure. Return the authoritative fresh state.
                    var refreshed = await GetAsync(config, configVersion, label, enableEditing, operatorId, ct)
                        .ConfigureAwait(false) ?? batch;
                    var duplicateAuditId = await AppendAuditAsync(auditStore, refreshed.Anchor.Identity, label,
                        "recovery.recheck", "duplicate", operatorId, configVersion, refreshed.EvidenceVersion,
                        "recheck_duplicate_suppressed", "idempotency_duplicate_no_new_evidence", ct)
                        .ConfigureAwait(false);
                    return new RecoveryReviewRecheckResult
                    {
                        ProjectName = config.ProjectName,
                        ConfigVersion = configVersion,
                        Label = label,
                        LocalEffect = "append_evidence_only",
                        RecheckSucceeded = true,
                        EvidenceAppended = false,
                        DuplicateSuppressed = true,
                        ReasonCode = "recheck_duplicate_suppressed",
                        OperatorId = operatorId,
                        AuditId = duplicateAuditId,
                        ObservedRemoteState = candidate.RemoteState,
                        ObservedRows = rows,
                        Batch = refreshed,
                        EvidenceVersion = refreshed.EvidenceVersion,
                        EvidenceStateVersion = refreshed.EvidenceStateVersion
                    };
                }

                var auditId = await AppendAuditAsync(auditStore, batch.Anchor.Identity, label,
                    "recovery.recheck", "denied", operatorId, configVersion, batch.EvidenceVersion,
                    registration.ReasonCode, "evidence_commit_not_accepted", ct).ConfigureAwait(false);
                throw new RecoveryReviewException(registration.ReasonCode, status, auditId);
            }

            var after = await GetAsync(config, configVersion, label, enableEditing, operatorId, ct)
                .ConfigureAwait(false) ?? batch;
            var appendedAuditId = await AppendAuditAsync(auditStore, after.Anchor.Identity, label,
                "recovery.recheck", "applied", operatorId, configVersion, after.EvidenceVersion,
                "recheck_evidence_appended", "local_evidence_only_no_remote_write", ct).ConfigureAwait(false);
            return new RecoveryReviewRecheckResult
            {
                ProjectName = config.ProjectName,
                ConfigVersion = configVersion,
                Label = label,
                LocalEffect = "append_evidence_only",
                RecheckSucceeded = true,
                EvidenceAppended = registration.Outcome == BatchEvidenceCommitOutcome.Applied,
                DuplicateSuppressed = false,
                ReasonCode = registration.Outcome == BatchEvidenceCommitOutcome.Applied
                    ? "recheck_evidence_appended" : "recheck_duplicate_suppressed",
                OperatorId = operatorId,
                AuditId = appendedAuditId,
                ObservedRemoteState = candidate.RemoteState,
                ObservedRows = rows,
                Batch = after,
                EvidenceVersion = after.EvidenceVersion,
                EvidenceStateVersion = after.EvidenceStateVersion
            };
        }
    }

    public Task<RecoveryReviewExecutionResult> ExecuteAsync(
        LetheWakeConfig config, string configVersion, string label, RecoveryReviewExecuteRequest request,
        RecoveryApprovalStore approvals, bool enableEditing, string? operatorId,
        Func<string?>? currentConfigVersion, CancellationToken ct) =>
        ExecuteCoreAsync(config, configVersion, label, request, approvals, enableEditing, operatorId,
            sessionId: null, currentConfigVersion, ct);

    /// <summary>
    /// Session-bound execute overload used by the Web host: the caller's server-verified session
    /// id joins the ten-field approval context and a mismatch is a 403 without token consumption.
    /// </summary>
    public Task<RecoveryReviewExecutionResult> ExecuteAsync(
        LetheWakeConfig config, string configVersion, string label, RecoveryReviewExecuteRequest request,
        RecoveryApprovalStore approvals, bool enableEditing, string? operatorId, string? sessionId,
        Func<string?>? currentConfigVersion, CancellationToken ct) =>
        ExecuteCoreAsync(config, configVersion, label, request, approvals, enableEditing, operatorId, sessionId,
            currentConfigVersion, ct);

    private async Task<RecoveryReviewExecutionResult> ExecuteCoreAsync(
        LetheWakeConfig config, string configVersion, string label, RecoveryReviewExecuteRequest request,
        RecoveryApprovalStore approvals, bool enableEditing, string? operatorId, string? sessionId,
        Func<string?>? currentConfigVersion, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(approvals);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        if (_state is not IRecoveryReviewStore readStore ||
            _state is not IRecoveryReviewAuditStore auditStore ||
            _state is not IRecoveryReviewApplyStore applyStore)
        {
            throw new RecoveryReviewException("durable_state_required", 503);
        }

        var currentData = await LoadAsync(config, configVersion, enableEditing, operatorId, ct).ConfigureAwait(false);
        var currentBatch = FindExact(currentData, label);
        if (currentBatch is null)
        {
            throw new RecoveryReviewException("recovery_batch_not_found", 404);
        }

        if (config.Tables.FirstOrDefault(t => string.Equals(t.Name, currentBatch.TableName, StringComparison.Ordinal))
            is { } selectedTable)
        {
            // The single trusted context is frozen before the target lock is acquired.
            config = ExecutionBindingFactory.CreateContext(config, selectedTable).GetFrozenConfig();
            currentData = await LoadAsync(config, configVersion, enableEditing, operatorId, ct).ConfigureAwait(false);
            currentBatch = FindExact(currentData, label) ?? currentBatch;
        }

        async Task<RecoveryReviewException> RejectAsync(string code, int status, string? evidenceVersion = null,
            string? detail = null)
        {
            var auditId = await AppendAuditAsync(auditStore, currentBatch.Anchor.Identity, label,
                "recovery.acknowledge_verified_batch", "denied", operatorId, configVersion,
                evidenceVersion ?? currentBatch.EvidenceVersion, code, detail ?? "execute_validation_failed", ct,
                sessionId)
                .ConfigureAwait(false);
            return new RecoveryReviewException(code, status, auditId);
        }

        if (!enableEditing)
        {
            throw await RejectAsync("editing_disabled", 403).ConfigureAwait(false);
        }

        if (!IsReliableOperator(operatorId))
        {
            throw await RejectAsync("operator_required", 403).ConfigureAwait(false);
        }

        try
        {
            ValidateExpectation(request.ToExpectation(), config.ProjectName, currentBatch);
        }
        catch (RecoveryReviewException ex)
        {
            throw await RejectAsync(ex.Code, 409).ConfigureAwait(false);
        }

        var context = new RecoveryApprovalContext(
            currentBatch.Anchor.Identity.ProjectName,
            currentBatch.Anchor.Identity.PipelineId,
            currentBatch.Anchor.Identity.MappingHash,
            currentBatch.Anchor.Identity.TargetKey,
            currentBatch.Label,
            RecoverySafeActionCodes.AcknowledgeVerifiedBatch,
            configVersion,
            currentBatch.EvidenceVersion,
            operatorId!,
            sessionId);
        var tokenProblem = approvals.Validate(request.Token, context);
        if (tokenProblem is not null)
        {
            var status = DenialStatus(tokenProblem);
            throw await RejectAsync(tokenProblem, status, currentBatch.EvidenceVersion, "approval_validation_failed")
                .ConfigureAwait(false);
        }

        var lease = await _state.TryAcquireTableLockAsync("target", currentBatch.Anchor.Identity.TargetKey, ct)
            .ConfigureAwait(false);
        if (lease is null)
        {
            throw await RejectAsync("target_busy", 409, currentBatch.EvidenceVersion, "target_lock_unavailable")
                .ConfigureAwait(false);
        }

        await using (lease.ConfigureAwait(false))
        {
            if (currentConfigVersion is not null &&
                !string.Equals(currentConfigVersion(), configVersion, StringComparison.Ordinal))
            {
                throw await RejectAsync("config_version_conflict", 409, currentBatch.EvidenceVersion,
                    "locked_config_version_changed").ConfigureAwait(false);
            }

            var data = await LoadAsync(config, configVersion, enableEditing, operatorId, ct).ConfigureAwait(false);
            var batch = FindExact(data, label);
            if (batch is null)
            {
                throw await RejectAsync("recovery_batch_missing", 409, currentBatch.EvidenceVersion,
                    "locked_batch_missing").ConfigureAwait(false);
            }

            try
            {
                ValidateExpectation(request.ToExpectation(), config.ProjectName, batch);
            }
            catch (RecoveryReviewException ex)
            {
                throw await RejectAsync(ex.Code, 409, batch.EvidenceVersion, "locked_expectation_changed")
                    .ConfigureAwait(false);
            }

            var freshContext = context with
            {
                ProjectName = batch.Anchor.Identity.ProjectName,
                PipelineId = batch.Anchor.Identity.PipelineId,
                MappingHash = batch.Anchor.Identity.MappingHash,
                TargetKey = batch.Anchor.Identity.TargetKey,
                Label = batch.Label,
                ConfigVersion = configVersion,
                EvidenceVersion = batch.EvidenceVersion
            };
            var freshProblem = approvals.Validate(request.Token, freshContext);
            if (freshProblem is not null)
            {
                var status = DenialStatus(freshProblem);
                throw await RejectAsync(freshProblem, status, batch.EvidenceVersion,
                    "locked_approval_context_changed").ConfigureAwait(false);
            }

            var safe = EvaluateSafeAction(batch, data, enableEditing, operatorId);
            if (!safe.Allowed)
            {
                var status = safe.ReasonCode is "editing_disabled" or "operator_required" ? 403 : 409;
                throw await RejectAsync(safe.ReasonCode, status, batch.EvidenceVersion,
                    "locked_safe_action_not_allowed").ConfigureAwait(false);
            }

            var draft = FindDraft(data, batch);
            var consumeProblem = approvals.TryConsume(request.Token, freshContext);
            if (consumeProblem is not null)
            {
                var status = DenialStatus(consumeProblem);
                throw await RejectAsync(consumeProblem, status, batch.EvidenceVersion,
                    "atomic_token_consume_failed").ConfigureAwait(false);
            }

            var nextBatch = draft.Batch with { Stage = BatchStage.Verified };
            var auditId = Guid.NewGuid().ToString("N");
            var audit = new RecoveryReviewAuditEntry
            {
                AuditId = auditId,
                OccurredAtUtc = _time.GetUtcNow(),
                ProjectName = batch.Anchor.Identity.ProjectName,
                PipelineId = batch.Anchor.Identity.PipelineId,
                MappingHash = batch.Anchor.Identity.MappingHash,
                TargetKey = batch.Anchor.Identity.TargetKey,
                Action = "recovery.acknowledge_verified_batch",
                Outcome = "applied",
                Label = batch.Label,
                OperatorId = operatorId,
                ConfigVersion = configVersion,
                EvidenceVersion = batch.EvidenceVersion,
                ReasonCode = "batch_verified",
                Detail = WithSessionDetail(
                    $"local_stage:{batch.Anchor.LocalStage}->Verified;evidence_revision:{batch.EvidenceStateVersion};no_remote_write",
                    sessionId)
            };
            var result = await applyStore.AcknowledgeVerifiedBatchAsync(new RecoveryReviewAcknowledgeRequest
            {
                Identity = batch.Anchor.Identity,
                Label = batch.Label,
                ExpectedStateVersion = batch.EvidenceStateVersion,
                ExpectedBatch = draft.Batch,
                NextBatch = nextBatch,
                Audit = audit
            }, ct).ConfigureAwait(false);

            if (!result.Applied)
            {
                var status = result.Code is "evidence_version_conflict" or "recovery_batch_state_conflict" ? 409 : 409;
                var rejectedId = await AppendAuditAsync(auditStore, batch.Anchor.Identity, label,
                    "recovery.acknowledge_verified_batch", "denied", operatorId, configVersion,
                    batch.EvidenceVersion, result.Code, "local_reconciliation_commit_not_applied", ct, sessionId)
                    .ConfigureAwait(false);
                throw new RecoveryReviewException(result.Code, status, rejectedId);
            }

            var after = await GetAsync(config, configVersion, label, enableEditing, operatorId, ct)
                .ConfigureAwait(false) ?? batch;
            return new RecoveryReviewExecutionResult
            {
                ProjectName = config.ProjectName,
                ConfigVersion = configVersion,
                Label = label,
                Action = RecoverySafeActionCodes.AcknowledgeVerifiedBatch,
                Executed = true,
                Applied = true,
                ReasonCode = "acknowledged_verified_batch",
                LocalEffect = "local_batch_stage_verified_and_audit",
                AuditId = auditId,
                OperatorId = operatorId,
                EvidenceVersion = after.EvidenceVersion,
                EvidenceStateVersion = after.EvidenceStateVersion,
                TokenConsumed = true,
                Batch = after
            };
        }
    }

    private async Task<ProjectReviewData> LoadAsync(
        LetheWakeConfig config, string configVersion, bool enableEditing, string? operatorId, CancellationToken ct)
    {
        if (_state is not IRecoveryReviewStore readStore)
        {
            throw new RecoveryReviewException("durable_state_required", 503);
        }

        var stored = await readStore.ReadProjectBatchesAsync(config.ProjectName, ct).ConfigureAwait(false);
        var pending = await readStore.ReadProjectPendingAsync(config.ProjectName, ct).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        var plans = BuildPlanIndex(config);
        var drafts = new List<BatchDraft>(stored.Count);
        var rawReviews = new List<RecoveryBatchReview>(stored.Count);

        foreach (var row in stored)
        {
            ct.ThrowIfCancellationRequested();
            TableSyncConfig? table = null;
            BatchEvidenceTarget target;
            TablePlan? plan = null;
            var trusted = false;
            string? warning = null;
            var key = (row.ProjectName, row.PipelineId, row.MappingHash, row.TargetKey);
            if (plans.TryGetValue(key, out var found))
            {
                table = found.Table;
                plan = found.Plan;
                target = found.Target;
                trusted = true;
                if (found.ExpectedBindingKnown)
                {
                    var actual = string.IsNullOrEmpty(row.Batch.Binding) ? null : row.Batch.Binding;
                    if (!string.Equals(actual, found.ExpectedBinding, StringComparison.Ordinal))
                    {
                        trusted = false;
                        warning = "recovery_binding_mismatch";
                    }
                }
                else
                {
                    warning = "recovery_plan_binding_unverified_transforms";
                }
            }
            else
            {
                target = new BatchEvidenceTarget
                {
                    TargetKey = row.TargetKey,
                    TargetInstance = string.Empty,
                    TargetDatabase = string.Empty,
                    TargetTable = string.Empty,
                    TargetScopeKind = BatchEvidenceTargetScopeKind.Database,
                    TargetScope = null
                };
                warning = "recovery_trusted_target_unavailable";
            }

            var identity = plan?.Identity ?? new PipelineIdentity(
                row.ProjectName, row.PipelineId, row.MappingHash, row.TargetKey, table?.Name ?? row.PipelineId);
            var anchor = RecoveryBatchAnchor.FromBatch(identity, target, row.Batch);
            var snapshot = await readStore.ReadReviewStreamAsync(anchor.Stream, ct).ConfigureAwait(false);
            var manualReason = warning ?? "recovery_trusted_target_unavailable";
            RecoveryBatchReview review;
            if (trusted)
            {
                review = RecoveryAdjudicator.Evaluate(anchor, snapshot.State, snapshot.Evidence, snapshot.Legacy,
                    new RecoveryAdjudicationContext { NowUtc = now, RecheckBudgetRemaining = 3 });
            }
            else
            {
                review = SyntheticManualReview(anchor, snapshot, manualReason, now);
            }

            rawReviews.Add(review);
            drafts.Add(new BatchDraft(row, table, anchor, snapshot, review, trusted, warning, manualReason));
        }

        var ledger = RecoveryAdjudicator.ToLedger(rawReviews, now);
        for (var i = 0; i < drafts.Count; i++)
        {
            drafts[i] = drafts[i] with { GatedReview = ledger.Batches[i] };
        }

        var projectClear = drafts.Count > 0 && ledger.Clear;
        var baseItems = drafts.Select(d => BuildItem(d, configVersion, projectClear, drafts, pending,
            enableEditing, operatorId)).ToArray();
        var counts = BuildCounts(baseItems);
        return new ProjectReviewData(config.ProjectName, configVersion, now, drafts, pending, ledger,
            baseItems, counts, projectClear);
    }

    private RecoveryReviewBatch BuildItem(
        BatchDraft draft, string configVersion, bool projectClear, IReadOnlyList<BatchDraft> allDrafts,
        IReadOnlyList<RecoveryReviewStoredPending> pending, bool enableEditing, string? operatorId)
    {
        var review = draft.GatedReview;
        var outcome = review.Outcome;
        var status = StatusOf(outcome);
        var timeline = BuildTimeline(draft.Snapshot);
        var firstError = timeline.FirstOrDefault(e => e.IsFirstError)?.FirstErrorRef;
        var reason = draft.Trusted
            ? review.Decision.ReasonCode
            : draft.ManualReason;
        var item = new RecoveryReviewBatch
        {
            Label = draft.Anchor.Label,
            TableName = draft.Table?.Name ?? draft.Anchor.Identity.TableName,
            TrustedBinding = draft.Trusted,
            BindingWarning = draft.Warning,
            Anchor = draft.Anchor,
            LocalStage = draft.Anchor.LocalStage,
            Outcome = outcome,
            Status = status,
            ReasonCode = reason,
            Detail = review.Detail,
            FirstErrorRef = firstError,
            HasConflict = outcome == RecoveryBatchOutcome.Conflict ||
                timeline.Any(e => e.IsConflict),
            Attempt = review.Attempt,
            NextAttempt = review.NextAttempt,
            ConfirmedRows = outcome == RecoveryBatchOutcome.Verified ? draft.Anchor.Range.ExpectedRows : 0,
            ExpectedRows = draft.Anchor.Range.ExpectedRows,
            Decision = review.Decision,
            EvidenceVersion = RecoveryReviewEvidenceVersion.Compute(draft.Anchor, draft.Snapshot.State,
                draft.Snapshot.Evidence, draft.Snapshot.Legacy),
            EvidenceStateVersion = draft.Snapshot.State?.Version ?? 0,
            ConfigVersion = configVersion,
            Timeline = timeline,
            EvidenceCount = draft.Snapshot.Evidence.Count,
            LegacyCount = draft.Snapshot.Legacy.Count,
            Availability = new RecoveryReviewAvailability
            {
                CanRecheck = false,
                CanPreviewReplacement = draft.Trusted,
                PreviewBlockedReason = draft.Trusted ? null : "recovery_binding_mismatch",
                CanExecuteSafeAction = false
            },
            Prohibitions = new RecoveryReviewProhibitions
            {
                Mask = s_allRecoveryProhibitions,
                Names = ProhibitionNames(s_allRecoveryProhibitions)
            }
        };
        var recheck = EvaluateRecheck(item,
            _state is IRecoveryReviewStore && _state is IBatchEvidenceCommitter && _state is IRecoveryReviewAuditStore);
        var safe = EvaluateSafeAction(item, allDrafts, pending, projectClear, enableEditing, operatorId,
            _state is IRecoveryReviewStore, _state is IRecoveryReviewAuditStore,
            _state is IRecoveryReviewApplyStore);
        return item with
        {
            Availability = new RecoveryReviewAvailability
            {
                CanRecheck = recheck.Allowed,
                RecheckBlockedReason = recheck.Allowed ? null : recheck.ReasonCode,
                CanPreviewReplacement = draft.Trusted,
                PreviewBlockedReason = draft.Trusted ? null : "recovery_binding_mismatch",
                CanExecuteSafeAction = safe.Allowed,
                ExecuteBlockedReason = safe.Allowed ? null : safe.ReasonCode
            },
            AllowedSafeActions = safe.Allowed ? [RecoverySafeActionCodes.AcknowledgeVerifiedBatch] : []
        };
    }

    private static SafeActionEvaluation EvaluateRecheck(RecoveryReviewBatch batch, bool infrastructureAvailable)
    {
        if (!infrastructureAvailable)
        {
            return new SafeActionEvaluation(false, "durable_state_required");
        }

        if (!batch.TrustedBinding)
        {
            return new SafeActionEvaluation(false, batch.Availability.RecheckBlockedReason ?? "recovery_binding_mismatch");
        }

        if (batch.LegacyCount > 0)
        {
            return new SafeActionEvaluation(false, "legacy_evidence_unverified");
        }

        return batch.Outcome switch
        {
            RecoveryBatchOutcome.Verified => new SafeActionEvaluation(false, "batch_already_verified"),
            RecoveryBatchOutcome.Unknown or RecoveryBatchOutcome.DispatchedUnverified or
                RecoveryBatchOutcome.VisibleCountsMissing or RecoveryBatchOutcome.Committed or
                RecoveryBatchOutcome.InPreparation => new SafeActionEvaluation(true, "recheck_available"),
            RecoveryBatchOutcome.PreparedNotSent => new SafeActionEvaluation(false,
                "prepared_not_sent_requires_readonly_evidence_review"),
            _ => new SafeActionEvaluation(false, "recovery_manual_review_required")
        };
    }

    private static SafeActionEvaluation EvaluateSafeAction(
        RecoveryReviewBatch batch, IReadOnlyList<BatchDraft> drafts,
        IReadOnlyList<RecoveryReviewStoredPending> pending, bool projectClear, bool enableEditing,
        string? operatorId, bool reviewStoreAvailable, bool auditStoreAvailable, bool applyStoreAvailable)
    {
        var missing = new List<string>();
        string? reason = null;
        var state = batch.Anchor.Identity;
        var pendingSame = pending.Any(p => string.Equals(p.ProjectName, state.ProjectName, StringComparison.Ordinal) &&
            string.Equals(p.PipelineId, state.PipelineId, StringComparison.Ordinal) &&
            string.Equals(p.MappingHash, state.MappingHash, StringComparison.Ordinal));
        var incompatible = drafts.Any(other => Incompatible(other.Row, state)) ||
            pending.Any(p => Incompatible(p, state));
        var prohibited = (batch.Decision.Prohibitions &
            (RecoveryProhibition.Resend | RecoveryProhibition.AdvanceWatermark |
             RecoveryProhibition.AcknowledgeSourceLog | RecoveryProhibition.PurgeSourceLog |
             RecoveryProhibition.RefreshDownstream | RecoveryProhibition.ReplaceTargetPartition |
             RecoveryProhibition.DeleteEvidence | RecoveryProhibition.ForceSuccess)) != 0;

        void Fail(string prerequisite, string code)
        {
            missing.Add(prerequisite);
            reason ??= code;
        }

        if (!reviewStoreAvailable)
        {
            Fail("review_store_available", "recovery_review_store_unavailable");
        }

        if (!auditStoreAvailable)
        {
            Fail("audit_store_available", "recovery_audit_unavailable");
        }

        if (!applyStoreAvailable)
        {
            Fail("local_reconciliation_store_available", "recovery_reconciliation_store_unavailable");
        }

        if (!batch.TrustedBinding)
        {
            Fail("trusted_binding", batch.BindingWarning is "recovery_binding_mismatch"
                ? "recovery_binding_mismatch" : "recovery_trusted_target_unavailable");
        }

        if (batch.BindingWarning is not null && batch.TrustedBinding)
        {
            Fail("current_plan_binding", batch.BindingWarning);
        }

        if (batch.Outcome != RecoveryBatchOutcome.Verified)
        {
            Fail("verified_evidence", "batch_not_verified");
        }
        else if (batch.Decision.NextAction != RecoveryNextAction.CommitProgress)
        {
            Fail("engine_commit_progress_decision", "recovery_commit_progress_not_authorized");
        }

        if (batch.LocalStage != BatchStage.Dispatched)
        {
            Fail("local_stage_requires_reconciliation",
                batch.LocalStage == BatchStage.Verified
                    ? "batch_already_locally_verified"
                    : "local_stage_not_reconcilable");
        }

        if (!projectClear)
        {
            Fail("project_ledger_clear", "recovery_unresolved_batches");
        }

        if (pendingSame)
        {
            Fail("no_pending_operations", "recovery_pending_operation_conflict");
        }

        if (incompatible)
        {
            Fail("no_incompatible_work", "mapping_has_unfinished_work");
        }

        if (prohibited)
        {
            Fail("no_conflicting_prohibitions", "recovery_prohibition_conflict");
        }

        if (!enableEditing)
        {
            Fail("editing_enabled", "editing_disabled");
        }

        if (!IsReliableOperator(operatorId))
        {
            Fail("reliable_operator", "operator_required");
        }

        return new SafeActionEvaluation(missing.Count == 0, reason ?? "acknowledge_verified_batch_available",
            missing);
    }

    private SafeActionEvaluation EvaluateSafeAction(
        RecoveryReviewBatch batch, ProjectReviewData data, bool enableEditing, string? operatorId) =>
        EvaluateSafeAction(batch, data.Drafts, data.Pending, data.ProjectClear, enableEditing, operatorId,
            _state is IRecoveryReviewStore, _state is IRecoveryReviewAuditStore,
            _state is IRecoveryReviewApplyStore);

    private static bool Incompatible(RecoveryReviewStoredBatch other, PipelineIdentity identity) =>
        string.Equals(other.ProjectName, identity.ProjectName, StringComparison.Ordinal) &&
        (string.Equals(other.TargetKey, identity.TargetKey, StringComparison.Ordinal) ||
         string.Equals(other.PipelineId, identity.PipelineId, StringComparison.Ordinal)) &&
        !(string.Equals(other.PipelineId, identity.PipelineId, StringComparison.Ordinal) &&
          string.Equals(other.MappingHash, identity.MappingHash, StringComparison.Ordinal));

    private static bool Incompatible(RecoveryReviewStoredPending other, PipelineIdentity identity) =>
        string.Equals(other.ProjectName, identity.ProjectName, StringComparison.Ordinal) &&
        (string.Equals(other.TargetKey, identity.TargetKey, StringComparison.Ordinal) ||
         string.Equals(other.PipelineId, identity.PipelineId, StringComparison.Ordinal)) &&
        !(string.Equals(other.PipelineId, identity.PipelineId, StringComparison.Ordinal) &&
          string.Equals(other.MappingHash, identity.MappingHash, StringComparison.Ordinal));

    private static RecoveryReviewBatch? FindExact(ProjectReviewData data, string label)
    {
        var exact = data.Items.Where(i => string.Equals(i.Label, label, StringComparison.Ordinal)).ToArray();
        if (exact.Length == 0)
        {
            return null;
        }

        if (exact.Length > 1)
        {
            throw new RecoveryReviewException("recovery_label_ambiguous", 409);
        }

        return exact[0];
    }

    private static BatchDraft FindDraft(ProjectReviewData data, RecoveryReviewBatch batch) =>
        data.Drafts.First(d => string.Equals(d.Anchor.Label, batch.Label, StringComparison.Ordinal) &&
            Equals(d.Anchor.Identity, batch.Anchor.Identity) && Equals(d.Anchor.Target, batch.Anchor.Target));

    private static void ValidateExpectation(
        RecoveryReviewExpectation? expectation, string currentProject, RecoveryReviewBatch batch)
    {
        if (expectation is null)
        {
            return;
        }

        static bool Supplied(string? value) => !string.IsNullOrWhiteSpace(value);

        if (Supplied(expectation.ProjectName) &&
            !string.Equals(expectation.ProjectName, currentProject, StringComparison.Ordinal))
        {
            throw new RecoveryReviewException("recovery_project_mismatch", 409);
        }

        if (Supplied(expectation.PipelineId) &&
            !string.Equals(expectation.PipelineId, batch.Anchor.Identity.PipelineId, StringComparison.Ordinal))
        {
            throw new RecoveryReviewException("recovery_binding_mismatch", 409);
        }

        if (Supplied(expectation.MappingHash) &&
            !string.Equals(expectation.MappingHash, batch.Anchor.Identity.MappingHash, StringComparison.Ordinal))
        {
            throw new RecoveryReviewException("recovery_binding_mismatch", 409);
        }

        if (Supplied(expectation.TargetKey) &&
            !string.Equals(expectation.TargetKey, batch.Anchor.Identity.TargetKey, StringComparison.Ordinal))
        {
            throw new RecoveryReviewException("recovery_target_mismatch", 409);
        }

        if (Supplied(expectation.ConfigVersion) &&
            !string.Equals(expectation.ConfigVersion, batch.ConfigVersion, StringComparison.Ordinal))
        {
            throw new RecoveryReviewException("config_version_conflict", 409);
        }

        if (Supplied(expectation.EvidenceVersion) &&
            !string.Equals(expectation.EvidenceVersion, batch.EvidenceVersion, StringComparison.Ordinal))
        {
            throw new RecoveryReviewException("evidence_version_conflict", 409);
        }
    }

    private Dictionary<(string, string, string, string), PlanInfo> BuildPlanIndex(
        LetheWakeConfig config)
    {
        var map = new Dictionary<(string, string, string, string), PlanInfo>();
        var ambiguous = new HashSet<(string, string, string, string)>();
        foreach (var table in config.Tables)
        {
            TablePlan plan;
            BatchEvidenceTarget target;
            bool expectedKnown;
            string? expectedBinding;
            try
            {
                plan = TablePlan.Create(config, table);
                target = BatchEvidenceTarget.FromConfig(plan.Identity, config, table);
                expectedKnown = table.Transforms.Count == 0;
                expectedBinding = expectedKnown
                    ? PlanCompiler.Binding(config, table, _registry, null)
                    : null;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                continue;
            }

            var key = (plan.Identity.ProjectName, plan.Identity.PipelineId, plan.Identity.MappingHash,
                plan.Identity.TargetKey);
            var info = new PlanInfo(table, plan, target, expectedBinding, expectedKnown);
            if (!map.TryAdd(key, info))
            {
                ambiguous.Add(key);
            }
        }

        foreach (var key in ambiguous)
        {
            map.Remove(key);
        }

        return map;
    }

    private static RecoveryBatchReview SyntheticManualReview(
        RecoveryBatchAnchor anchor, RecoveryReviewStreamSnapshot snapshot, string reason, DateTimeOffset now)
    {
        var decision = new RecoveryDecision
        {
            NextAction = RecoveryNextAction.ManualReview,
            ReasonCode = reason,
            ManualReviewRequired = true,
            ManualReviewCode = reason,
            Prohibitions = RecoveryReplacementPlanner.PreviewProhibitions
        };
        var evidence = snapshot.Evidence;
        return new RecoveryBatchReview
        {
            Anchor = anchor,
            State = snapshot.State,
            EvidenceVersion = snapshot.State?.Version ?? 0,
            Attempt = evidence.Count == 0 ? 0 : evidence.Max(e => e.Attempt),
            NextAttempt = (evidence.Count == 0 ? 0 : evidence.Max(e => e.Attempt)) + 1,
            Outcome = RecoveryBatchOutcome.Invalid,
            Decision = decision,
            Evidence = evidence,
            Legacy = snapshot.Legacy,
            ConfirmedRows = 0,
            Detail = reason
        };
    }

    private static IReadOnlyList<RecoveryReviewEvidence> BuildTimeline(RecoveryReviewStreamSnapshot snapshot)
    {
        var list = new List<RecoveryReviewEvidence>(snapshot.Evidence.Count + snapshot.Legacy.Count);
        var firstError = -1;
        void Add(IEnumerable<BatchEvidence> records, bool versioned)
        {
            foreach (var e in records)
            {
                var index = list.Count;
                if (firstError < 0 && !string.IsNullOrWhiteSpace(e.FirstErrorRef))
                {
                    firstError = index;
                }

                list.Add(new RecoveryReviewEvidence
                {
                    Index = index,
                    Versioned = versioned,
                    ProjectName = e.ProjectName,
                    PipelineId = e.PipelineId,
                    MappingHash = e.MappingHash,
                    TargetKey = e.TargetKey,
                    TargetInstance = e.TargetInstance,
                    TargetDatabase = e.TargetDatabase,
                    TargetTable = e.TargetTable,
                    Label = e.Label,
                    Digest = e.Digest,
                    Range = e.Range,
                    Attempt = e.Attempt,
                    Stage = e.Stage,
                    Source = e.Source,
                    ObservedAtUtc = e.ObservedAtUtc,
                    RemoteState = e.RemoteState,
                    TransactionId = e.TransactionId,
                    Rows = e.Rows,
                    FirstErrorRef = e.FirstErrorRef,
                    IsConflict = e.Stage == BatchEvidenceStage.Conflict ||
                        (e.RemoteState?.Contains("conflict", StringComparison.OrdinalIgnoreCase) ?? false),
                    FormatVersion = e.FormatVersion
                });
            }
        }

        Add(snapshot.Evidence, true);
        Add(snapshot.Legacy, false);
        if (firstError >= 0)
        {
            var original = list[firstError];
            list[firstError] = new RecoveryReviewEvidence
            {
                Index = original.Index,
                Versioned = original.Versioned,
                ProjectName = original.ProjectName,
                PipelineId = original.PipelineId,
                MappingHash = original.MappingHash,
                TargetKey = original.TargetKey,
                TargetInstance = original.TargetInstance,
                TargetDatabase = original.TargetDatabase,
                TargetTable = original.TargetTable,
                Label = original.Label,
                Digest = original.Digest,
                Range = original.Range,
                Attempt = original.Attempt,
                Stage = original.Stage,
                Source = original.Source,
                ObservedAtUtc = original.ObservedAtUtc,
                RemoteState = original.RemoteState,
                TransactionId = original.TransactionId,
                Rows = original.Rows,
                FirstErrorRef = original.FirstErrorRef,
                IsFirstError = true,
                IsConflict = original.IsConflict,
                FormatVersion = original.FormatVersion
            };
        }

        return list;
    }

    private static RecoveryReviewCounts BuildCounts(IReadOnlyList<RecoveryReviewBatch> items)
    {
        var verified = items.Where(i => i.Outcome == RecoveryBatchOutcome.Verified).ToArray();
        return new RecoveryReviewCounts
        {
            TotalBatches = items.Count,
            VerifiedCount = verified.Length,
            PendingCount = items.Count(i => i.Status is "pending" or "unknown"),
            UnknownCount = items.Count(i => i.Status == "unknown"),
            ConflictCount = items.Count(i => i.Status == "conflict"),
            FailedCount = items.Count(i => i.Status == "failed"),
            VerifiedRows = verified.Sum(i => i.ConfirmedRows),
            ExpectedRows = items.Sum(i => i.ExpectedRows)
        };
    }

    private static string NormalizeStatus(string? status)
    {
        var value = string.IsNullOrWhiteSpace(status) ? "all" : status.Trim().ToLowerInvariant();
        if (value is not ("all" or "verified" or "pending" or "unknown" or "conflict" or "failed"))
        {
            throw new RecoveryReviewException("recovery_status_invalid", 400);
        }

        return value;
    }

    private static bool StatusMatches(string itemStatus, string filter) => filter switch
    {
        "all" => true,
        "pending" => itemStatus is "pending" or "unknown",
        _ => string.Equals(itemStatus, filter, StringComparison.Ordinal)
    };

    private static string StatusOf(RecoveryBatchOutcome outcome) => outcome switch
    {
        RecoveryBatchOutcome.Verified => "verified",
        RecoveryBatchOutcome.Unknown or RecoveryBatchOutcome.DispatchedUnverified or
            RecoveryBatchOutcome.LegacyUnverified => "unknown",
        RecoveryBatchOutcome.Conflict or RecoveryBatchOutcome.CountMismatch or
            RecoveryBatchOutcome.Invalid or RecoveryBatchOutcome.Superseded => "conflict",
        RecoveryBatchOutcome.Failed or RecoveryBatchOutcome.Aborted => "failed",
        _ => "pending"
    };

    private static string[] ProhibitionNames(RecoveryProhibition flags) =>
        Enum.GetValues<RecoveryProhibition>()
            .Where(v => v != RecoveryProhibition.None && (flags & v) != 0)
            .Select(v => v.ToString())
            .ToArray();

    private static string[] ProhibitionNames(int mask) => ProhibitionNames((RecoveryProhibition)mask);

    private static BatchRowCounts? RowsFromReceipt(StreamLoadResult receipt) =>
        receipt.LoadedRows.HasValue || receipt.FilteredRows.HasValue ||
        receipt.TotalRows.HasValue || receipt.UnselectedRows.HasValue
            ? new BatchRowCounts
            {
                LoadedRows = receipt.LoadedRows,
                FilteredRows = receipt.FilteredRows,
                TotalRows = receipt.TotalRows,
                UnselectedRows = receipt.UnselectedRows
            }
            : null;

    private static bool SameLogicalObservation(BatchEvidence left, BatchEvidence right) =>
        left.FormatVersion == right.FormatVersion &&
        string.Equals(left.ProjectName, right.ProjectName, StringComparison.Ordinal) &&
        string.Equals(left.PipelineId, right.PipelineId, StringComparison.Ordinal) &&
        string.Equals(left.MappingHash, right.MappingHash, StringComparison.Ordinal) &&
        string.Equals(left.TargetKey, right.TargetKey, StringComparison.Ordinal) &&
        string.Equals(left.TargetInstance, right.TargetInstance, StringComparison.Ordinal) &&
        string.Equals(left.TargetDatabase, right.TargetDatabase, StringComparison.Ordinal) &&
        string.Equals(left.TargetTable, right.TargetTable, StringComparison.Ordinal) &&
        string.Equals(left.Label, right.Label, StringComparison.Ordinal) &&
        string.Equals(left.Digest, right.Digest, StringComparison.Ordinal) &&
        Equals(left.Range, right.Range) &&
        left.Attempt == right.Attempt &&
        left.Stage == right.Stage &&
        left.Source == right.Source &&
        string.Equals(left.RemoteState, right.RemoteState, StringComparison.Ordinal) &&
        string.Equals(left.TransactionId, right.TransactionId, StringComparison.Ordinal) &&
        Equals(left.Rows, right.Rows) &&
        string.Equals(left.FirstErrorRef, right.FirstErrorRef, StringComparison.Ordinal);

    private static string SafeFailureCode(Exception ex, string fallback)
    {
        if (ex is OperationCanceledException)
        {
            return fallback;
        }

        var raw = ex.Message.Split(':', 2)[0].Trim();
        return raw.Length is > 2 and <= 64 && raw.All(c => char.IsAsciiLetterLower(c) || c is '_' or '-')
            ? raw
            : fallback;
    }

    private async Task<string?> AppendAuditAsync(
        IRecoveryReviewAuditStore store, PipelineIdentity identity, string label, string action, string outcome,
        string? operatorId, string configVersion, string? evidenceVersion, string reasonCode, string? detail,
        CancellationToken ct, string? sessionId = null)
    {
        var entry = new RecoveryReviewAuditEntry
        {
            AuditId = Guid.NewGuid().ToString("N"),
            OccurredAtUtc = _time.GetUtcNow(),
            ProjectName = identity.ProjectName,
            PipelineId = identity.PipelineId,
            MappingHash = identity.MappingHash,
            TargetKey = identity.TargetKey,
            Action = action,
            Outcome = outcome,
            Label = label,
            OperatorId = operatorId,
            ConfigVersion = configVersion,
            EvidenceVersion = evidenceVersion,
            ReasonCode = reasonCode,
            Detail = sessionId is null ? detail : WithSessionDetail(detail, sessionId)
        };
        await store.AppendReviewAuditAsync(entry, ct).ConfigureAwait(false);
        return entry.AuditId;
    }

    private static int DenialStatus(string code) =>
        code is RecoveryApprovalCodes.OperatorMismatch or RecoveryApprovalCodes.SessionMismatch ? 403 : 409;

    private static string? WithSessionDetail(string? detail, string? sessionId) =>
        sessionId is null ? detail : $"SessionId={sessionId};{detail}";

    private sealed record PlanInfo(
        TableSyncConfig Table, TablePlan Plan, BatchEvidenceTarget Target, string? ExpectedBinding,
        bool ExpectedBindingKnown);

    private sealed record BatchDraft(
        RecoveryReviewStoredBatch Row, TableSyncConfig? Table, RecoveryBatchAnchor Anchor,
        RecoveryReviewStreamSnapshot Snapshot, RecoveryBatchReview OriginalReview, bool Trusted,
        string? Warning, string ManualReason)
    {
        public RecoveryBatchReview GatedReview { get; init; } = OriginalReview;
        public TransferBatch Batch => Row.Batch;
    }

    private sealed record ProjectReviewData(
        string ProjectName, string ConfigVersion, DateTimeOffset Now, IReadOnlyList<BatchDraft> Drafts,
        IReadOnlyList<RecoveryReviewStoredPending> Pending, RecoveryLedger Ledger,
        IReadOnlyList<RecoveryReviewBatch> Items, RecoveryReviewCounts Counts, bool ProjectClear);

    private sealed record SafeActionEvaluation(
        bool Allowed, string ReasonCode, IReadOnlyList<string>? Missing = null)
    {
        public IReadOnlyList<string> MissingPrerequisites => Missing ?? [];
        public bool Executed => false;
    }
}
