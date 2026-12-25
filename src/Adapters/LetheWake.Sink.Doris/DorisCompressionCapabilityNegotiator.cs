using LetheWake.Contracts;
using LetheWake.Core.Plugins;
using LetheWake.Core.Translation;

namespace LetheWake.Sink.Doris;

/// <summary>
/// Doris implementation of the frozen <see cref="ICompressionCapabilityNegotiator"/>.
/// Explicit requests use CompressionNegotiationRules.ForExplicit unchanged. Auto requests run
/// SHOW BACKENDS (read-only), evaluate every alive backend and only return a verified common
/// algorithm when all of them positively support it. Unknown/mixed/permission-limited/stale
/// evidence returns BlockedAuto -> Effective=None, IsVerified=false, Blocked=true.
/// When no explicit support resolver is supplied the conservative
/// <see cref="DorisCompressionVersionSupport"/> table is used (4.0.8 -> Gzip; 4.1.3 -> Gzip+Zstd;
/// every other version stays unknown).
/// </summary>
public sealed class DorisCompressionCapabilityNegotiator : ICompressionCapabilityNegotiator
{
    private readonly DorisSinkConfig _sink;
    private readonly IDorisSqlQueryExecutor _sqlQuery;
    private readonly Func<string?, DorisCompressionNodeSupport>? _resolveSupport;
    private readonly DateTimeOffset? _observedAtUtc;
    private readonly DateTimeOffset? _now;
    private readonly TimeSpan _maxEvidenceAge;
    private readonly string? _expectedTopologyFingerprint;

    public DorisCompressionCapabilityNegotiator(
        DorisSinkConfig sink,
        IDorisSqlQueryExecutor? sqlQuery = null,
        Func<string?, DorisCompressionNodeSupport>? resolveSupport = null,
        DateTimeOffset? observedAtUtc = null,
        DateTimeOffset? now = null,
        TimeSpan? maxEvidenceAge = null,
        string? expectedTopologyFingerprint = null)
    {
        _sink = sink;
        _sqlQuery = sqlQuery ?? new DorisMySqlQueryExecutor();
        _resolveSupport = resolveSupport ?? DorisCompressionVersionSupport.Resolve;
        _observedAtUtc = observedAtUtc;
        _now = now;
        _maxEvidenceAge = maxEvidenceAge ?? DorisCompressionNegotiation.DefaultMaxEvidenceAge;
        _expectedTopologyFingerprint = expectedTopologyFingerprint;
    }

    public async Task<CompressionNegotiationResult> NegotiateAsync(
        CompressionNegotiationRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Mode == CompressionSelectionMode.Explicit)
        {
            return CompressionNegotiationRules.ForExplicit(request.ExplicitCompression);
        }

        if (request.Mode != CompressionSelectionMode.Auto || request.FormatVersion != 1)
        {
            return CompressionNegotiationRules.BlockedAuto(CompressionNegotiationCodes.AutoUnverified,
                "request_not_supported");
        }

        DorisSqlQueryResult query;
        try
        {
            query = await _sqlQuery.QueryAsync(_sink, DorisLoadSqlWriter.WriteShowBackends(), ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return CompressionNegotiationRules.BlockedAuto(CompressionNegotiationCodes.AutoUnverified,
                "show_backends_timeout");
        }

        var observed = _observedAtUtc ?? DateTimeOffset.UtcNow;
        var now = _now ?? DateTimeOffset.UtcNow;
        DorisCompressionEvidence? evidence;
        if (!query.IsSuccess)
        {
            evidence = query.Failure is DorisSqlFailureKind.PermissionDenied
                or DorisSqlFailureKind.AuthenticationFailed
                ? new DorisCompressionEvidence(_sink.ClusterId ?? string.Empty, string.Empty,
                    ProbePermitted: false, Nodes: [], observed)
                : null;
        }
        else
        {
            evidence = DorisCompressionProbe.FromBackendRows(_sink.ClusterId ?? string.Empty, probePermitted: true,
                observed, query.Rows, _resolveSupport);
        }

        return DorisCompressionNegotiation.Decide(request, evidence, now, _maxEvidenceAge,
            expectedClusterKey: _sink.ClusterId, expectedTopologyFingerprint: _expectedTopologyFingerprint);
    }
}
