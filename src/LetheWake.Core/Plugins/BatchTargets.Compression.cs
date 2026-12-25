using System.Security.Cryptography;
using System.Text;
using LetheWake.Contracts;

namespace LetheWake.Core.Plugins;

/// <summary>One backend's compression capability evidence. NodeCode is an alias, never an address.</summary>
public sealed record DorisCompressionNodeEvidence(
    string NodeCode,
    bool Alive,
    string? Version,
    bool SupportsGzip,
    bool SupportsZstd,
    bool Verified);

/// <summary>Evidence for the complete set of backends that may receive an attempt.</summary>
public sealed record DorisCompressionEvidence(
    string ClusterKey,
    string TopologyFingerprint,
    bool ProbePermitted,
    IReadOnlyList<DorisCompressionNodeEvidence> Nodes,
    DateTimeOffset ObservedAtUtc);

/// <summary>Per-node support fact, always carrying whether it was actually verified.</summary>
public sealed record DorisCompressionNodeSupport(bool Gzip, bool Zstd, bool Verified);

/// <summary>
/// W1 03-B negotiation over the 01-I frozen <see cref="CompressionNegotiationRequest"/> /
/// <see cref="CompressionNegotiationResult"/>. Explicit values are passed through unchanged via
/// <see cref="CompressionNegotiationRules.ForExplicit"/>; Auto only yields a verified result when
/// every alive backend positively proves a common algorithm. Anything unknown, partial, mixed,
/// stale, cross-cluster or permission-limited is a blocked Auto result with Effective=None.
/// </summary>
public static class DorisCompressionNegotiation
{
    public static readonly TimeSpan DefaultMaxEvidenceAge = TimeSpan.FromMinutes(30);

    public static CompressionNegotiationResult Decide(
        CompressionNegotiationRequest request,
        DorisCompressionEvidence? evidence,
        DateTimeOffset now,
        TimeSpan? maxEvidenceAge = null,
        string? expectedClusterKey = null,
        string? expectedTopologyFingerprint = null)
    {
        if (request.Mode == CompressionSelectionMode.Explicit)
        {
            return CompressionNegotiationRules.ForExplicit(request.ExplicitCompression);
        }

        if (request.Mode != CompressionSelectionMode.Auto || request.FormatVersion != 1)
        {
            return CompressionNegotiationRules.BlockedAuto(CompressionNegotiationCodes.AutoUnverified,
                "request_not_supported");
        }

        return DecideAuto(evidence, now, maxEvidenceAge ?? DefaultMaxEvidenceAge,
            expectedClusterKey, expectedTopologyFingerprint);
    }

    private static CompressionNegotiationResult DecideAuto(
        DorisCompressionEvidence? evidence,
        DateTimeOffset now,
        TimeSpan maxEvidenceAge,
        string? expectedClusterKey,
        string? expectedTopologyFingerprint)
    {
        if (evidence is null)
        {
            return CompressionNegotiationRules.BlockedAuto(CompressionNegotiationCodes.AutoUnverified,
                "capability_evidence_absent");
        }

        if (!evidence.ProbePermitted)
        {
            return CompressionNegotiationRules.BlockedAuto(CompressionNegotiationCodes.AutoPermissionDenied,
                "show_backends_permission_denied");
        }

        if (expectedClusterKey is not null &&
            !string.Equals(evidence.ClusterKey, expectedClusterKey, StringComparison.Ordinal))
        {
            return CompressionNegotiationRules.BlockedAuto(CompressionNegotiationCodes.AutoUnverified,
                "capability_cluster_mismatch");
        }

        if (expectedTopologyFingerprint is not null &&
            !string.Equals(evidence.TopologyFingerprint, expectedTopologyFingerprint, StringComparison.Ordinal))
        {
            return CompressionNegotiationRules.BlockedAuto(CompressionNegotiationCodes.AutoUnverified,
                "capability_topology_mismatch");
        }

        if (IsStale(evidence.ObservedAtUtc, now, maxEvidenceAge))
        {
            return CompressionNegotiationRules.BlockedAuto(CompressionNegotiationCodes.AutoUnverified,
                "capability_evidence_stale");
        }

        var alive = evidence.Nodes.Where(node => node.Alive).ToList();
        if (alive.Count == 0)
        {
            return CompressionNegotiationRules.BlockedAuto(CompressionNegotiationCodes.AutoUnverified,
                "no_alive_backend_evidence");
        }

        if (alive.Any(node => !node.Verified))
        {
            return CompressionNegotiationRules.BlockedAuto(CompressionNegotiationCodes.AutoUnverified,
                Summary(alive, "unverified"));
        }

        if (alive.All(node => node.SupportsZstd))
        {
            return Verified(CompressionKind.Zstd, Summary(alive, "common_zstd"));
        }

        if (alive.All(node => node.SupportsGzip))
        {
            return Verified(CompressionKind.Gzip, Summary(alive, "common_gzip"));
        }

        if (alive.All(node => !node.SupportsGzip && !node.SupportsZstd))
        {
            return CompressionNegotiationRules.BlockedAuto(CompressionNegotiationCodes.AutoUnsupported,
                Summary(alive, "no_compression"));
        }

        return CompressionNegotiationRules.BlockedAuto(CompressionNegotiationCodes.AutoMixedCapability,
            Summary(alive, "mixed"));
    }

    private static CompressionNegotiationResult Verified(CompressionKind effective, string summary) => new()
    {
        Mode = CompressionSelectionMode.Auto,
        Effective = effective,
        IsVerified = true,
        Blocked = false,
        ReasonCode = CompressionNegotiationCodes.AutoVerified,
        EvidenceSummary = summary
    };

    /// <summary>Redacted, length-bounded summary: counts and a classification, never addresses.</summary>
    private static string Summary(IReadOnlyCollection<DorisCompressionNodeEvidence> alive, string classification) =>
        $"source=show_backends;alive={alive.Count};classification={classification}";

    private static bool IsStale(DateTimeOffset observedAtUtc, DateTimeOffset now, TimeSpan maxEvidenceAge)
    {
        var age = now - observedAtUtc;
        return age > maxEvidenceAge || age < -TimeSpan.FromMinutes(5);
    }
}

/// <summary>
/// The only compression gate used before the encoder/compressor. An explicit legacy value uses
/// ForExplicit unchanged; an Auto result is usable only when CompressionNegotiationRules.CanCompress
/// accepts it (verified + not blocked + Auto reason AutoVerified). Anything else throws so an
/// unverified Auto can never reach DorisRowEncoder.
/// </summary>
public static class DorisCompressionGate
{
    public static CompressionKind ResolveExplicit(CompressionKind configured) =>
        RequireUsable(CompressionNegotiationRules.ForExplicit(configured));

    public static CompressionKind RequireUsable(CompressionNegotiationResult? result)
    {
        if (!CompressionNegotiationRules.CanCompress(result))
        {
            throw new InvalidOperationException("compression_not_negotiated");
        }

        return result!.Effective;
    }

    public static bool TryResolve(CompressionNegotiationResult? result, out CompressionKind effective)
    {
        if (CompressionNegotiationRules.CanCompress(result))
        {
            effective = result!.Effective;
            return true;
        }

        effective = CompressionKind.None;
        return false;
    }
}

/// <summary>Pure helpers that turn raw SHOW BACKENDS rows into capability evidence.</summary>
public static class DorisCompressionProbe
{
    /// <summary>
    /// Offline-safe default: no version is assumed capable until the caller supplies verified
    /// support evidence. In particular, an FE version or a MySQL compatibility string is never used.
    /// </summary>
    public static DorisCompressionNodeSupport UnknownSupport => new(false, false, Verified: false);

    public static DorisCompressionEvidence FromBackendRows(
        string clusterKey,
        bool probePermitted,
        DateTimeOffset observedAtUtc,
        IReadOnlyList<IReadOnlyDictionary<string, string?>> backendRows,
        Func<string?, DorisCompressionNodeSupport>? resolveSupport = null)
    {
        resolveSupport ??= _ => UnknownSupport;
        var nodes = new List<DorisCompressionNodeEvidence>(backendRows.Count);
        for (var index = 0; index < backendRows.Count; index++)
        {
            var row = backendRows[index];
            var id = Read(row, "BackendId");
            var code = string.IsNullOrWhiteSpace(id) ? $"be-{index + 1}" : $"be-{id}";
            var alive = IsTrue(Read(row, "Alive"));
            var version = Read(row, "Version");
            var support = resolveSupport(version);
            nodes.Add(new DorisCompressionNodeEvidence(code, alive, version, support.Gzip, support.Zstd,
                support.Verified));
        }

        return new DorisCompressionEvidence(clusterKey, TopologyFingerprint(nodes), probePermitted, nodes,
            observedAtUtc);
    }

    public static string TopologyFingerprint(IEnumerable<DorisCompressionNodeEvidence> nodes)
    {
        var canonical = string.Join('\n', nodes
            .OrderBy(node => node.NodeCode, StringComparer.Ordinal)
            .Select(node => $"{node.NodeCode}|{node.Version ?? string.Empty}|{(node.Alive ? 1 : 0)}|{(node.SupportsGzip ? 1 : 0)}|{(node.SupportsZstd ? 1 : 0)}|{(node.Verified ? 1 : 0)}"));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..16];
    }

    private static bool IsTrue(string? text) =>
        string.Equals(text, "true", StringComparison.OrdinalIgnoreCase) || text == "1";

    private static string? Read(IReadOnlyDictionary<string, string?> row, string name)
    {
        foreach (var pair in row)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }
}