namespace LetheWake.Contracts;

// ---------------------------------------------------------------------------------------------------------
// W1-01 / W1-03-B optional contracts (append-only; existing CompressionKind values and signatures unchanged)
// ---------------------------------------------------------------------------------------------------------

/// <summary>
/// How a compression choice is made. This is deliberately separate from <see cref="CompressionKind"/>: the
/// frozen values (<c>None=0, Gzip=1, Zstd=2</c>) and existing configuration behavior are untouched. Only the
/// new optional negotiation seam understands <see cref="Auto"/>; an unverified Auto must never reach a compressor.
/// </summary>
public enum CompressionSelectionMode
{
    /// <summary>Use the explicitly configured <see cref="CompressionKind"/> exactly as before (legacy path).</summary>
    Explicit = 0,
    /// <summary>Let a negotiator choose only a positively verified compatible compression. Unknown means blocked.</summary>
    Auto = 1
}

/// <summary>A request for a compression selection for one target. Sanitised identifiers only, never credentials.</summary>
public sealed record CompressionNegotiationRequest
{
    public required CompressionSelectionMode Mode { get; init; }
    /// <summary>The configured value. Used as-is for <see cref="CompressionSelectionMode.Explicit"/>.</summary>
    public CompressionKind ExplicitCompression { get; init; } = CompressionKind.None;
    /// <summary>Optional physical target identity (hash), used for caching/evidence only.</summary>
    public string? TargetKey { get; init; }
    public string? ProviderId { get; init; }
    public int FormatVersion { get; init; } = 1;
}

/// <summary>
/// Result of compression negotiation. <see cref="Effective"/> is always a frozen <see cref="CompressionKind"/>
/// value: there is no "Auto" member to leak downstream. A result is usable for compression only when
/// <see cref="CompressionNegotiationRules.CanCompress"/> is true (<see cref="IsVerified"/> and not
/// <see cref="Blocked"/>). Auto with unknown/mixed/permission-limited capability must return
/// <see cref="Blocked"/>=true and <see cref="IsVerified"/>=false.
/// </summary>
public sealed record CompressionNegotiationResult
{
    public CompressionSelectionMode Mode { get; init; } = CompressionSelectionMode.Explicit;
    public required CompressionKind Effective { get; init; }
    public required bool IsVerified { get; init; }
    public required bool Blocked { get; init; }
    /// <summary>Machine reason code (e.g. <see cref="CompressionNegotiationCodes.Explicit"/>).</summary>
    public required string ReasonCode { get; init; }
    /// <summary>Redacted, length-bounded evidence summary; never a raw response body, credential or URL with token.</summary>
    public string? EvidenceSummary { get; init; }
    public int FormatVersion { get; init; } = 1;
}

/// <summary>Machine reason codes for compression negotiation (stable, language-neutral).</summary>
public static class CompressionNegotiationCodes
{
    public const string Explicit = "compression_explicit";
    public const string AutoVerified = "compression_auto_verified";
    public const string AutoUnsupported = "compression_auto_unsupported";
    public const string AutoUnverified = "compression_auto_unverified";
    public const string AutoPermissionDenied = "compression_auto_permission_denied";
    public const string AutoMixedCapability = "compression_auto_mixed_capability";
    public const string Invalid = "compression_result_invalid";
}

/// <summary>Pure rules for expressing explicit legacy compression and conservative Auto negotiation.</summary>
public static class CompressionNegotiationRules
{
    /// <summary>Legacy explicit path: the configured kind is used unchanged (no capability claim is made).</summary>
    public static CompressionNegotiationResult ForExplicit(CompressionKind kind) => new()
    {
        Mode = CompressionSelectionMode.Explicit,
        Effective = kind,
        IsVerified = true,
        Blocked = false,
        ReasonCode = CompressionNegotiationCodes.Explicit
    };

    /// <summary>Conservative blocked result for Auto whose capability could not be proven.</summary>
    public static CompressionNegotiationResult BlockedAuto(string reasonCode, string? evidenceSummary = null) => new()
    {
        Mode = CompressionSelectionMode.Auto,
        Effective = CompressionKind.None,
        IsVerified = false,
        Blocked = true,
        ReasonCode = string.IsNullOrWhiteSpace(reasonCode)
            ? CompressionNegotiationCodes.AutoUnverified
            : reasonCode,
        EvidenceSummary = evidenceSummary
    };

    /// <summary>
    /// The single gate before any compressor is chosen: true only for an explicit result or a positively
    /// verified Auto result. Unknown values, blocked results and unverified Auto results return false.
    /// </summary>
    public static bool CanCompress(CompressionNegotiationResult? result) =>
        result is { FormatVersion: 1, Blocked: false, IsVerified: true }
        && Enum.IsDefined(result.Effective)
        && !string.IsNullOrWhiteSpace(result.ReasonCode)
        && (result.Mode != CompressionSelectionMode.Auto || result.ReasonCode == CompressionNegotiationCodes.AutoVerified);
}

/// <summary>
/// Optional compression-capability negotiator (implemented by the Doris adapter / 03-B in W1). Callers must
/// use <see cref="CompressionNegotiationRules.CanCompress"/> before passing <see cref="CompressionNegotiationResult.Effective"/>
/// to a compressor; an unverified <see cref="CompressionSelectionMode.Auto"/> never reaches the compressor.
/// </summary>
public interface ICompressionCapabilityNegotiator
{
    Task<CompressionNegotiationResult> NegotiateAsync(CompressionNegotiationRequest request, CancellationToken ct);
}

/// <summary>
/// Rich, evidence-preserving transport outcome (B → C1). It extends (does not replace) the frozen
/// <see cref="StreamLoadResult"/> return of <c>IDorisSink.WriteStreamLoadAsync</c>. Ambiguous outcomes keep
/// their raw remote state text and nullable row counts: <c>null</c> is "not observed" and never zero.
/// It never decides the next action; only 05-C2 adjudicates.
/// </summary>
public sealed record BatchTransportOutcome
{
    /// <summary>The legacy receipt shape (label/state/counts), always present.</summary>
    public required StreamLoadResult Receipt { get; init; }
    public int? HttpStatus { get; init; }
    public string? TransactionId { get; init; }
    /// <summary>Raw remote status text, exactly as received (e.g. UNKNOWN, COMMITTED, VISIBLE, ABORTED).</summary>
    public string? RemoteStateRaw { get; init; }
    public BatchRowCounts? Rows { get; init; }
    public BatchEvidenceSource Source { get; init; } = BatchEvidenceSource.Unknown;
    /// <summary>True when the transport cannot tell whether the remote write took effect (e.g. timeout after send).</summary>
    public bool IsAmbiguous { get; init; }
    /// <summary>True when the request was definitively rejected before any effect is possible.</summary>
    public bool RequestRejected { get; init; }
    /// <summary>True only when every expected/loaded/filtered count was observed and matched the expected range.</summary>
    public bool CountsVerified { get; init; }
    /// <summary>True when a redirect (or redirect target) was rejected; never auto-follow an untrusted redirect.</summary>
    public bool RedirectRejected { get; init; }
    public string? ErrorCode { get; init; }
    /// <summary>Opaque reference to the first diagnostic event (never overwritten by later observations).</summary>
    public string? FirstErrorRef { get; init; }
    public int FormatVersion { get; init; } = 1;
}

/// <summary>
/// Optional capability interface for a sink/batch target that can return <see cref="BatchTransportOutcome"/>
/// (Doris transport evidence). 04-C1 probes with <c>is</c> and falls back to the legacy path when absent.
/// Implementations must not resend by themselves and must not decide recovery actions.
/// </summary>
public interface IEvidenceAwareBatchSink
{
    Task<BatchTransportOutcome> SendWithEvidenceAsync(TransferBatch batch, ReadOnlyMemory<byte> payload,
        CancellationToken ct);

    Task<BatchTransportOutcome> QueryWithEvidenceAsync(string label, CancellationToken ct);
}