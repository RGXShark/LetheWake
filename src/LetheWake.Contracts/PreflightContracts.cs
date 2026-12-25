namespace LetheWake.Contracts;

/// <summary>
/// The operation for which a read-only preflight report was produced. Values are part of the
/// append-only W2 contract and must not be renumbered.
/// </summary>
public enum PreflightOperation
{
    SyncFull = 1,
    SyncIncremental = 2,
    ScheduledSync = 3,
    InspectReadOnly = 4,
    InspectAutoHeal = 5,
    RebuildPartition = 6,
    RecoveryVerify = 7,
    CreateTarget = 8
}

/// <summary>Outcome of one independent preflight check.</summary>
public enum PreflightCheckStatus
{
    Satisfied = 1,
    Unsatisfied = 2,
    Unknown = 3,
    NotChecked = 4
}

/// <summary>Aggregate verdict. A definite blocker always wins over warnings or unknowns.</summary>
public enum PreflightVerdict
{
    Ready = 1,
    Blocked = 2,
    NeedsVerification = 3,
    AllowedWithWarnings = 4
}

/// <summary>
/// One machine-readable and language-neutral preflight finding. Independent causes are kept as
/// separate items. <see cref="Detail"/> is optional, free-form and must be redacted by the report
/// aggregator before it is exposed.
/// </summary>
public sealed record PreflightCheckItem
{
    public required string Code { get; init; }
    public required string Category { get; init; }
    public required PreflightCheckStatus Status { get; init; }
    public bool BlocksOperation { get; init; }
    public string EvidenceSource { get; init; } = string.Empty;
    public IReadOnlyList<string> AffectedColumns { get; init; } = [];
    public string? NextStepCode { get; init; }
    public string? Detail { get; init; }
}

/// <summary>
/// Operation-scoped preflight report. The report is read-only evidence, not a permanent write
/// authorisation: a write executor must recheck the trusted binding, target state and version at
/// the execution point. <see cref="IsBlocked"/> reports definite blockers only; callers must use
/// the verdict and action lists to distinguish a safe operation from one that still needs
/// verification or has non-blocking warnings.
/// </summary>
public sealed record PreflightReport
{
    public required PreflightOperation Operation { get; init; }
    public required PreflightVerdict Verdict { get; init; }
    public string ProjectName { get; init; } = string.Empty;
    public string TableName { get; init; } = string.Empty;
    public string TargetTable { get; init; } = string.Empty;
    public string? PipelineId { get; init; }
    public string? ConfigVersion { get; init; }
    public string? MappingHash { get; init; }
    public string? SourceProviderId { get; init; }
    public string? TargetProviderId { get; init; }
    public DateTimeOffset CheckedAtUtc { get; init; }
    public IReadOnlyList<PreflightCheckItem> Checks { get; init; } = [];
    public IReadOnlyList<string> BlockedActions { get; init; } = [];
    public IReadOnlyList<string> AllowedActions { get; init; } = [];
    public int FormatVersion { get; init; } = 1;

    public bool IsBlocked => Verdict == PreflightVerdict.Blocked || Checks.Any(c => c.BlocksOperation);

    public string? PrimaryBlockerCode => Checks.FirstOrDefault(c => c.BlocksOperation)?.Code;
}
