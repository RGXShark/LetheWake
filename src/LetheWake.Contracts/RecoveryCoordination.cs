namespace LetheWake.Contracts;

// ---------------------------------------------------------------------------------------------------------
// W1-01 / W1-05-C2 → W1-04-C1 recovery adjudication seam (append-only; 04-C1 only calls, never re-decides)
// ---------------------------------------------------------------------------------------------------------

/// <summary>
/// A request from the transport executor (04-C1, <c>TransferPipeline</c>) to the recovery coordinator
/// (05-C2). <see cref="Identity"/> and <see cref="ExpectedTarget"/> must come from one
/// <c>ExecutionPlanBinding</c>; the transport never builds an expected target from an outcome or evidence.
/// </summary>
public sealed record RecoveryCoordinationRequest
{
    public required PipelineIdentity Identity { get; init; }
    public required BatchEvidenceTarget ExpectedTarget { get; init; }
    public required SyncMode Mode { get; init; }
    public required string RunId { get; init; }
    /// <summary>PlanCompiler binding hash (layout/transform binding), when the run has one.</summary>
    public string? Binding { get; init; }
    public string? LayoutHash { get; init; }
    public string? Through { get; init; }
    public string? TemporaryPartition { get; init; }
    public SyncWatermark? Boundary { get; init; }
    /// <summary>The persisted or attempted batch this adjudication is about, when one exists.</summary>
    public TransferBatch? Batch { get; init; }
    /// <summary>The transport outcome just received; only present for <c>DecideAsync</c>.</summary>
    public BatchTransportOutcome? Outcome { get; init; }
    /// <summary>Stable logical observation id for idempotent evidence replay of <see cref="Outcome"/>.</summary>
    public string? ObservationId { get; init; }
    /// <summary>Attempt number carried by the decision; 0/legacy is never a retry.</summary>
    public int? Attempt { get; init; }
    /// <summary>Opaque reference to the first diagnostic event; later observations never overwrite it.</summary>
    public string? FirstErrorRef { get; init; }
    public int FormatVersion { get; init; } = 1;
}

/// <summary>
/// The coordinator's answer to 04-C1. <see cref="Action"/> is the ONLY recovery action the caller may execute
/// at this point; <see cref="RecoveryNextAction.None"/> means there is no recovery action (continue the normal
/// transport flow). C1 must never turn an ambiguous outcome into a resend: only a result whose
/// <see cref="Action"/> is <see cref="RecoveryNextAction.SendOriginal"/> authorises re-sending, and only for
/// the exact <see cref="RecoveryCoordinationRequest.Batch"/>.
/// </summary>
public sealed record RecoveryCoordinationResult
{
    public required RecoveryNextAction Action { get; init; }
    public required string ReasonCode { get; init; }
    public RecoveryProhibition Prohibitions { get; init; }
    public bool ManualReviewRequired { get; init; }
    public string? ManualReviewCode { get; init; }
    public DateTimeOffset? RecheckAfterUtc { get; init; }
    public long? EvidenceVersion { get; init; }
    /// <summary>Producer-frozen decision (only when the coordinator produced one); never re-bound by C1.</summary>
    public BoundRecoveryDecision? BoundDecision { get; init; }
    /// <summary>
    /// Labels of persisted batches that are already verified and must be skipped (never re-sent). C1 uses this
    /// only as a read-only replay list for its own run; it never derives a decision from it.
    /// </summary>
    public IReadOnlyList<string> VerifiedLabels { get; init; } = [];
    public int FormatVersion { get; init; } = 1;
}

/// <summary>
/// Recovery adjudicator implemented by 05-C2 and called by 04-C1 <c>TransferPipeline</c>.
/// <list type="bullet">
/// <item><c>BeginRunAsync</c>: called once before any dispatch. Reconciles outstanding local work (including
/// work of other mappings for the same pipeline), returns <see cref="RecoveryCoordinationResult.VerifiedLabels"/>
/// that the run may skip and the next action. It must never read an empty new-mapping stream as a clean first write.</item>
/// <item><c>DecideAsync</c>: called with a freshly observed transport outcome (or a batch the executor is about
/// to retry). Only the coordinator can authorise <see cref="RecoveryNextAction.SendOriginal"/>.</item>
/// </list>
/// </summary>
public interface IRecoveryCoordinator
{
    Task<RecoveryCoordinationResult> BeginRunAsync(RecoveryCoordinationRequest request, CancellationToken ct);

    Task<RecoveryCoordinationResult> DecideAsync(RecoveryCoordinationRequest request, CancellationToken ct);
}