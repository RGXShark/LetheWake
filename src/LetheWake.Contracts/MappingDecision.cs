namespace LetheWake.Contracts;

/// <summary>Which rule produced a <see cref="MappingDecision"/>. Append-only.</summary>
public enum MappingRuleSource
{
    Unspecified = 0,
    /// <summary>Derived from the source's native type/precision/scale metadata.</summary>
    NativeMetadata = 1,
    /// <summary>Explicit operator/provider configuration for the column.</summary>
    ExplicitConfig = 2,
    /// <summary>Provided by the source connector's own declared mapping rule.</summary>
    ProviderRule = 3,
    /// <summary>A non-lossless proposal confirmed by the operator (for example an exact text plan).</summary>
    Confirmed = 4
}

/// <summary>
/// The one numeric/projection mapping decision shared by DDL generation, source projection,
/// DorisRowEncoder and FingerprintSqlWriter. <see cref="Fingerprint"/> is a producer-owned opaque
/// identity for this decision; it must be stable for the same canonical inputs. Null precision/scale
/// means "not stated by the source" and differs from zero. <see cref="IsLossy"/> is mandatory and
/// is never inferred from a sample. <see cref="ConfirmationReason"/> is non-null iff operator
/// confirmation is required before the decision may be used.
/// </summary>
public sealed record MappingDecision
{
    public required string SourceColumn { get; init; }
    /// <summary>Raw source native type text, e.g. NUMBER(38,20) or NUMBER (unconstrained).</summary>
    public required string NativeType { get; init; }
    public int? Precision { get; init; }
    public int? Scale { get; init; }
    /// <summary>Exact target type to emit, e.g. DECIMAL(38,20) or STRING.</summary>
    public required string TargetType { get; init; }
    public MappingRuleSource RuleSource { get; init; }
    public required bool IsLossy { get; init; }
    public string? ConfirmationReason { get; init; }
    public required string Fingerprint { get; init; }
    /// <summary>Optional target canonical classification carried alongside TargetType.</summary>
    public CanonicalType? TargetCanonicalType { get; init; }
    public int FormatVersion { get; init; } = 1;
}