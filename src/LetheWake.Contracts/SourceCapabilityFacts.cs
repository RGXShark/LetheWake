namespace LetheWake.Contracts;

// ---------------------------------------------------------------------------------------------------------
// W1-01 / W1-06-E → W1-05-C2 source facts (append-only, pure immutable DTOs; no database drivers)
// ---------------------------------------------------------------------------------------------------------

/// <summary>Role of the source database instance as observed offline/through metadata (never guessed).</summary>
public enum SourceDatabaseRole
{
    Unknown = 0,
    Primary = 1,
    PhysicalStandby = 2
}

/// <summary>
/// Oracle Data Guard / time-boundary facts produced by the source side (06-E) and consumed by the recovery
/// adjudicator (05-C2). <see cref="SafeVisibleCommitBoundaryUtc"/> is the verified upper bound of committed,
/// visible data — never a raw SYSDATE. Lag values are seconds and null when not observed.
/// </summary>
public sealed record SourceTimeBoundaryFacts
{
    public SourceDatabaseRole DatabaseRole { get; init; } = SourceDatabaseRole.Unknown;
    /// <summary>Null when read-only state could not be observed.</summary>
    public bool? IsReadOnly { get; init; }
    public double? ReplicationLagSeconds { get; init; }
    public double? VisibilityLagSeconds { get; init; }
    /// <summary>Verified safe upper bound of visible committed data; null when no safe bound could be proven.</summary>
    public DateTimeOffset? SafeVisibleCommitBoundaryUtc { get; init; }
    public bool FutureTimestampObserved { get; init; }
    public bool PermissionDenied { get; init; }
    /// <summary>Machine blocker code, e.g. source_role_unknown / replication_lag_unverified / permission_denied.</summary>
    public string? BlockerCode { get; init; }
    public int FormatVersion { get; init; } = 1;
}

/// <summary>One persisted, still-open sequence gap. Inclusive bounds; never skip over a gap by taking max sequence.</summary>
public sealed record SourceSequenceGap(long FromInclusive, long ToInclusive);

/// <summary>
/// Oracle MLOG sequence facts produced by 06-E. <see cref="HasSequenceColumn"/> means the MLOG actually has
/// <c>SEQUENCE$$</c>; a shared log or a missing sequence column forbids treating it as an ordered CDC stream.
/// <see cref="UnclosedSequenceGaps"/> must stay persisted across runs: a hole is never closed by reading a
/// larger <see cref="MaxObservedSequence"/>. <see cref="SourceLogCleanupAllowed"/> is true only when every
/// safety precondition is proven; otherwise <see cref="BlockerCode"/> explains the conservative block.
/// </summary>
public sealed record SourceMlogSequenceFacts
{
    public bool HasSequenceColumn { get; init; }
    public bool DedicatedMlog { get; init; }
    /// <summary>First provably safe non-zero sequence start; null when not proven.</summary>
    public long? SafeNonZeroStartSequence { get; init; }
    public long? MaxObservedSequence { get; init; }
    public IReadOnlyList<SourceSequenceGap> UnclosedSequenceGaps { get; init; } = [];
    public bool SourceLogCleanupAllowed { get; init; }
    public string? BlockerCode { get; init; }
    public int FormatVersion { get; init; } = 1;
    /// <summary>Lowest visible SEQUENCE$$ observed by the probe; observation only, never a proven safe start.</summary>
    public long? MinObservedSequence { get; init; }
    /// <summary>Observed visible row count in MLOG (0 = observed empty, &gt;0 = non-empty, null = unobserved).</summary>
    public long? ObservedRowCount { get; init; }
    /// <summary>True when the probe attempted to observe the MLOG sequence range but could not read it.</summary>
    public bool ObservedRangeUnavailable { get; init; }
}

/// <summary>
/// Minimal source-capability facts for a table. Missing/unproven facts stay at their conservative defaults
/// (Unknown role, no safe boundary, no cleanup, blocker code present) — absence is never "allowed".
/// </summary>
public sealed record SourceCapabilityFacts
{
    public SourceTimeBoundaryFacts TimeBoundary { get; init; } = new();
    public SourceMlogSequenceFacts Mlog { get; init; } = new();
    public string? BlockerCode { get; init; }
    public int FormatVersion { get; init; } = 1;

    public static SourceCapabilityFacts Unknown { get; } = new()
    {
        BlockerCode = "source_capability_unobserved"
    };
}

/// <summary>
/// Optional source-side capability probe (06-E implements on the built-in Oracle/MySQL adapters). 05-C2
/// probes with <c>is</c>; when absent, <see cref="SourceCapabilityFacts.Unknown"/> is used and all dangerous
/// source clean-up / sequence decisions stay blocked. It never performs a write.
/// </summary>
public interface ISourceCapabilityProbe
{
    Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(SourceConnectionConfig connection, TableSyncConfig table,
        CancellationToken ct);
}