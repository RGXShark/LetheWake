using LetheWake.Contracts;

namespace LetheWake.Core.Recovery;

/// <summary>The ONLY safe action implemented by the W3 recovery review surface.</summary>
public static class RecoverySafeActionCodes
{
    /// <summary>
    /// Reconcile the local row of a batch whose remote observation is already fully verified.
    /// This action never sends a PUT, advances a watermark, acknowledges source logs, refreshes a
    /// downstream view or replaces a target partition.
    /// </summary>
    public const string AcknowledgeVerifiedBatch = "acknowledge_verified_batch";
}

/// <summary>Query options for the read-only, project-scoped batch page.</summary>
public sealed record RecoveryReviewQuery
{
    public string? Table { get; init; }
    public string? PipelineId { get; init; }
    /// <summary>all | verified | pending | unknown | conflict | failed. Pending also includes unknown.</summary>
    public string? Status { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 20;
    public string? Q { get; init; }
}

/// <summary>
/// A request carrying optional expectations derived from the UI or CLI. Every supplied value is
/// compared with the server's current snapshot and exact batch; none is trusted as a capability.
/// </summary>
public sealed record RecoveryReviewExpectation
{
    public string? ProjectName { get; init; }
    public string? PipelineId { get; init; }
    public string? MappingHash { get; init; }
    public string? TargetKey { get; init; }
    public string? ConfigVersion { get; init; }
    public string? EvidenceVersion { get; init; }
}

public sealed record RecoveryReviewRecheckRequest
{
    public RecoveryReviewExpectation? Expectation { get; init; }
    public string? ProjectName { get; init; }
    public string? PipelineId { get; init; }
    public string? MappingHash { get; init; }
    public string? TargetKey { get; init; }
    public string? ConfigVersion { get; init; }
    public string? EvidenceVersion { get; init; }

    public RecoveryReviewExpectation ToExpectation() => Expectation ?? new RecoveryReviewExpectation
    {
        ProjectName = ProjectName,
        PipelineId = PipelineId,
        MappingHash = MappingHash,
        TargetKey = TargetKey,
        ConfigVersion = ConfigVersion,
        EvidenceVersion = EvidenceVersion
    };
}

public sealed record RecoveryReviewExecuteRequest
{
    public string? Token { get; init; }
    public RecoveryReviewExpectation? Expectation { get; init; }
    public string? ProjectName { get; init; }
    public string? PipelineId { get; init; }
    public string? MappingHash { get; init; }
    public string? TargetKey { get; init; }
    public string? ConfigVersion { get; init; }
    public string? EvidenceVersion { get; init; }

    public RecoveryReviewExpectation ToExpectation() => Expectation ?? new RecoveryReviewExpectation
    {
        ProjectName = ProjectName,
        PipelineId = PipelineId,
        MappingHash = MappingHash,
        TargetKey = TargetKey,
        ConfigVersion = ConfigVersion,
        EvidenceVersion = EvidenceVersion
    };
}

/// <summary>Counts that never infer one batch's outcome from a table total.</summary>
public sealed record RecoveryReviewCounts
{
    public int TotalBatches { get; init; }
    public int VerifiedCount { get; init; }
    /// <summary>All unresolved batches that are not conflict or failed (pending + unknown).</summary>
    public int PendingCount { get; init; }
    /// <summary>Subset of pending with no decisive remote observation.</summary>
    public int UnknownCount { get; init; }
    public int ConflictCount { get; init; }
    public int FailedCount { get; init; }
    public long VerifiedRows { get; init; }
    public long ExpectedRows { get; init; }
}

/// <summary>
/// One table's recovery evidence summary, projected once per request from the same
/// <see cref="RecoveryReviewBatch"/> classification the recovery ledger pages over. The
/// evidence outcome and the local ledger stage are deliberately separate counters. The
/// browser uses this as the single source for overview, list, header and record summaries.
/// </summary>
public sealed record RecoveryTableSummary
{
    public required string ProjectName { get; init; }
    public required string TableName { get; init; }
    public required string PipelineId { get; init; }
    public required string EvidenceStateVersion { get; init; }
    public int TotalBatches { get; init; }
    public int VerifiedCount { get; init; }
    public int ArchivedCount { get; init; }
    public long? VerifiedRows { get; init; }
    public long VerifiedRowsKnown { get; init; }
    public int VerifiedRowsUnknownCount { get; init; }
    public long ExpectedRows { get; init; }
    public int PendingReviewCount { get; init; }
    public int UnknownCount { get; init; }
    public int ConflictCount { get; init; }
    public int FailedCount { get; init; }
    public int UnresolvedBatchCount => PendingReviewCount + ConflictCount + FailedCount;
    public int PendingOperationCount { get; init; }
}

/// <summary>Machine flags plus their names; flags are never treated as permission.</summary>
public sealed record RecoveryReviewProhibitions
{
    public int Mask { get; init; }
    public IReadOnlyList<string> Names { get; init; } = [];
}

public sealed record RecoveryReviewAvailability
{
    public required bool CanRecheck { get; init; }
    public string? RecheckBlockedReason { get; init; }
    public required bool CanPreviewReplacement { get; init; }
    public string? PreviewBlockedReason { get; init; }
    public required bool CanExecuteSafeAction { get; init; }
    public string? ExecuteBlockedReason { get; init; }
    public bool CanIssueApproval => CanExecuteSafeAction;
}

/// <summary>One append-only observation in the detail timeline (versioned first, then legacy).</summary>
public sealed record RecoveryReviewEvidence
{
    public int Index { get; init; }
    public bool Versioned { get; init; }
    public required string ProjectName { get; init; }
    public required string PipelineId { get; init; }
    public required string MappingHash { get; init; }
    public required string TargetKey { get; init; }
    public required string TargetInstance { get; init; }
    public required string TargetDatabase { get; init; }
    public required string TargetTable { get; init; }
    public required string Label { get; init; }
    public required string Digest { get; init; }
    public required BatchRange Range { get; init; }
    public int Attempt { get; init; }
    public BatchEvidenceStage Stage { get; init; }
    public BatchEvidenceSource Source { get; init; }
    public DateTimeOffset ObservedAtUtc { get; init; }
    public string? RemoteState { get; init; }
    public string? TransactionId { get; init; }
    public BatchRowCounts? Rows { get; init; }
    public string? FirstErrorRef { get; init; }
    public bool IsFirstError { get; init; }
    public bool IsConflict { get; init; }
    public int FormatVersion { get; init; }
}

/// <summary>A project-scoped batch with its complete anchor, outcome, decision and operation availability.</summary>
public sealed record RecoveryReviewBatch
{
    public required string Label { get; init; }
    public required string TableName { get; init; }
    public required bool TrustedBinding { get; init; }
    public string? BindingWarning { get; init; }
    public required RecoveryBatchAnchor Anchor { get; init; }
    public required BatchStage LocalStage { get; init; }
    public required RecoveryBatchOutcome Outcome { get; init; }
    /// <summary>verified | pending | unknown | conflict | failed</summary>
    public required string Status { get; init; }
    public required string ReasonCode { get; init; }
    public string? Detail { get; init; }
    public string? FirstErrorRef { get; init; }
    public bool HasConflict { get; init; }
    public int Attempt { get; init; }
    public int NextAttempt { get; init; }
    public long ConfirmedRows { get; init; }
    public long ExpectedRows { get; init; }
    public required RecoveryDecision Decision { get; init; }
    /// <summary>Deterministic SHA-256 over the exact evidence stream and local stage, lowercase hex.</summary>
    public required string EvidenceVersion { get; init; }
    public long EvidenceStateVersion { get; init; }
    public required string ConfigVersion { get; init; }
    public IReadOnlyList<RecoveryReviewEvidence> Timeline { get; init; } = [];
    public IReadOnlyList<string> AllowedSafeActions { get; init; } = [];
    public required RecoveryReviewAvailability Availability { get; init; }
    public required RecoveryReviewProhibitions Prohibitions { get; init; }
    // Flat operation-level aliases keep detail consumers independent of the nested presentation shape.
    public bool CanRecheck => Availability.CanRecheck;
    public bool CanPreviewReplacement => Availability.CanPreviewReplacement;
    public bool CanExecuteSafeAction => Availability.CanExecuteSafeAction;
    public int EvidenceCount { get; init; }
    public int LegacyCount { get; init; }
}

public sealed record RecoveryReviewPage
{
    public required string ProjectName { get; init; }
    public required string ConfigVersion { get; init; }
    public DateTimeOffset EvaluatedAtUtc { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
    /// <summary>Number of items after filters; consistent with <see cref="Items"/>.</summary>
    public int Total { get; init; }
    public int TotalBatches { get; init; }
    public int TotalPages { get; init; }
    public int VerifiedCount { get; init; }
    public int PendingCount { get; init; }
    public int UnknownCount { get; init; }
    public int ConflictCount { get; init; }
    public int FailedCount { get; init; }
    public long VerifiedRows { get; init; }
    public long ExpectedRows { get; init; }
    public required RecoveryReviewCounts Counts { get; init; }
    public required RecoveryReviewCounts FilteredCounts { get; init; }
    public string? Table { get; init; }
    public string? PipelineId { get; init; }
    public string Status { get; init; } = "all";
    public string? Q { get; init; }
    public IReadOnlyList<RecoveryReviewBatch> Items { get; init; } = [];
}

public sealed record RecoveryReviewSafeActionPlan
{
    public string Action { get; init; } = RecoverySafeActionCodes.AcknowledgeVerifiedBatch;
    public bool Allowed { get; init; }
    public required string ReasonCode { get; init; }
    public IReadOnlyList<string> Prerequisites { get; init; } = [];
    public IReadOnlyList<string> MissingPrerequisites { get; init; } = [];
    public bool Executed { get; init; }
}

public sealed record RecoveryReviewPlanResult
{
    public required string ProjectName { get; init; }
    public required string ConfigVersion { get; init; }
    public required string Label { get; init; }
    public required string EvidenceVersion { get; init; }
    public long EvidenceStateVersion { get; init; }
    public required RecoveryReviewBatch Batch { get; init; }
    public required RecoveryReviewSafeActionPlan SafeAction { get; init; }
    public required RecoveryReplacementPreview ReplacementPreview { get; init; }
    public bool ExecutedAnySwitch => false;
    public bool IssuedApproval { get; init; }
    public string? ApprovalBlockedReason { get; init; }
    public string? Action { get; init; }
    public string? OperatorId { get; init; }
    public string? Token { get; init; }
    public DateTimeOffset? IssuedAtUtc { get; init; }
    public DateTimeOffset? ExpiresAtUtc { get; init; }
    public IReadOnlyList<string> Prohibitions { get; init; } = [];
}

public sealed record RecoveryReviewRecheckResult
{
    public required string ProjectName { get; init; }
    public required string ConfigVersion { get; init; }
    public required string Label { get; init; }
    public string LocalEffect { get; init; } = "append_evidence_only";
    public bool RecheckSucceeded { get; init; }
    public bool EvidenceAppended { get; init; }
    public bool DuplicateSuppressed { get; init; }
    public required string ReasonCode { get; init; }
    public string? OperatorId { get; init; }
    public string? AuditId { get; init; }
    public string? ObservedRemoteState { get; init; }
    public BatchRowCounts? ObservedRows { get; init; }
    public string? EvidenceVersion { get; init; }
    public long EvidenceStateVersion { get; init; }
    public RecoveryReviewBatch? Batch { get; init; }
    public bool ExecutedAnySwitch => false;
    public bool RemoteWritesIssued => false;
    public bool ResendIssued => false;
    public bool WatermarkAdvanced => false;
    public bool SourceLogAcknowledged => false;
    public bool DownstreamRefreshed => false;
    public bool TargetPartitionReplaced => false;
}

public sealed record RecoveryReviewExecutionResult
{
    public required string ProjectName { get; init; }
    public required string ConfigVersion { get; init; }
    public required string Label { get; init; }
    public required string Action { get; init; }
    public bool Executed { get; init; }
    public bool Applied { get; init; }
    public required string ReasonCode { get; init; }
    public string? LocalEffect { get; init; }
    public string? AuditId { get; init; }
    public string? OperatorId { get; init; }
    public string? EvidenceVersion { get; init; }
    public long EvidenceStateVersion { get; init; }
    public bool TokenConsumed { get; init; }
    public RecoveryReviewBatch? Batch { get; init; }
    public bool ExecutedAnySwitch => false;
    public bool RemoteWritesIssued => false;
    public bool ResendIssued => false;
    public bool WatermarkAdvanced => false;
    public bool SourceLogAcknowledged => false;
    public bool DownstreamRefreshed => false;
    public bool TargetPartitionReplaced => false;
}

/// <summary>A language-neutral service rejection with the HTTP status the host should surface.</summary>
public sealed class RecoveryReviewException : Exception
{
    public RecoveryReviewException(string code, int statusCode = 409, string? auditId = null)
        : base(code)
    {
        Code = code;
        StatusCode = statusCode;
        AuditId = auditId;
    }

    public string Code { get; }
    public int StatusCode { get; }
    public string? AuditId { get; }
}
