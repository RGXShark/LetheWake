using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;

namespace LetheWake.Core.Plugins;

/// <summary>
/// The single run-level compression resolution entry used by the sync engine before
/// <see cref="IBatchTarget.Open"/>. It bridges the configured compression mode
/// (<see cref="DorisSinkConfig.CompressionMode"/> + frozen <see cref="DorisSinkConfig.Compression"/>)
/// to the negotiation evidence so the encoder, the HTTP <c>compress_type</c> header, redirects and
/// state rechecks of one run all use the same effective <see cref="CompressionKind"/>.
///
/// <list type="bullet">
/// <item><c>CompressionMode == Auto</c>: probe once, select the best verified common algorithm
/// (Zstd, else Gzip); when capability cannot be proven (unknown version, mixed without a common
/// algorithm, permission denied, empty backend list) conservatively fall back to None with a
/// reason. A blocked Auto result is never passed through unchanged.</item>
/// <item><c>CompressionMode == Explicit</c> or legacy <c>null</c>: the user's explicit value is
/// preserved unchanged. When a probe positively proves that an alive backend cannot accept the
/// explicit algorithm the run fails before any data is sent.</item>
/// <item>No probe capability (older plugins, test doubles): legacy explicit behavior, no probe.</item>
/// </list>
/// </summary>
public static class RunCompressionResolver
{
    /// <summary>ReasonCode prefix of an Auto run that conservatively fell back to no compression.</summary>
    public const string AutoFallbackNoneCode = "compression_auto_fallback_none";

    /// <summary>ReasonCode prefix of an explicit algorithm that is proven unsupported.</summary>
    public const string ExplicitUnsupportedCode = "compression_explicit_unsupported";

    /// <summary>
    /// Resolve the effective compression for one write run. Call once before the first batch is
    /// encoded / sent, then pass the returned value to
    /// <c>IBatchTarget.Open(config, output, provider, negotiated)</c> unchanged.
    /// </summary>
    public static async Task<CompressionNegotiationResult> ResolveAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        IProvider provider,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(provider);
        ct.ThrowIfCancellationRequested();

        var sink = config.Doris;
        var configured = sink.Compression;
        var mode = sink.CompressionMode ?? CompressionSelectionMode.Explicit;
        if (!Enum.IsDefined(mode))
        {
            throw new InvalidOperationException("compression_mode_invalid");
        }

        var probe = FindProbe(provider);

        if (mode == CompressionSelectionMode.Auto)
        {
            if (probe is null)
            {
                // Old plugin / test double without a capability probe: preserve the legacy explicit
                // behavior (no probe, no silent switch).
                return CompressionNegotiationRules.ForExplicit(configured);
            }

            var evidence = await ProbeAsync(probe, sink, ct);
            var request = new CompressionNegotiationRequest
            {
                Mode = CompressionSelectionMode.Auto,
                ExplicitCompression = configured,
                ProviderId = provider.Descriptor.Id,
                TargetKey = table.TargetTable
            };
            var decided = DorisCompressionNegotiation.Decide(request, evidence, DateTimeOffset.UtcNow);
            return CompressionNegotiationRules.CanCompress(decided) ? decided : FallbackToNone(decided);
        }

        // Explicit mode (including the historical null / omitted field): never silently change the
        // user's value. Validate against the probe only when it can prove incompatibility.
        var explicitResult = CompressionNegotiationRules.ForExplicit(configured);
        _ = DorisCompressionGate.ResolveExplicit(configured);
        if (configured == CompressionKind.None || probe is null)
        {
            return explicitResult;
        }

        var explicitEvidence = await ProbeAsync(probe, sink, ct);
        EnsureExplicitSupported(configured, explicitEvidence);
        return explicitResult;
    }

    /// <summary>
    /// Verification-only / recovery-only paths must not block on an unrelated capability probe and
    /// must not issue SHOW BACKENDS. This returns the legacy explicit result without any probe;
    /// callers can pass it to <c>IBatchTarget.Open</c> or keep passing <c>null</c> (same legacy
    /// fallback for non-Auto configurations).
    /// </summary>
    public static CompressionNegotiationResult RecoveryOnly(LetheWakeConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return CompressionNegotiationRules.ForExplicit(config.Doris.Compression);
    }

    /// <summary>True when <paramref name="result"/> is a conservative Auto fallback to None.</summary>
    public static bool IsAutoFallbackNone(CompressionNegotiationResult? result) =>
        result is { Mode: CompressionSelectionMode.Explicit, Effective: CompressionKind.None } &&
        result.ReasonCode.StartsWith(AutoFallbackNoneCode + ":", StringComparison.Ordinal);

    private static IRunCompressionCapabilityProbe? FindProbe(IProvider provider) =>
        provider as IRunCompressionCapabilityProbe
        ?? (provider as BuiltInTarget)?.Adapter as IRunCompressionCapabilityProbe;

    private static async Task<DorisCompressionEvidence?> ProbeAsync(
        IRunCompressionCapabilityProbe probe, DorisSinkConfig sink, CancellationToken ct)
    {
        try
        {
            return await probe.ProbeAsync(sink, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // A failed capability probe is never evidence of compatibility: treat it as unknown
            // evidence (Auto falls back to None; an explicit legacy value is preserved).
            return null;
        }
    }

    /// <summary>
    /// Convert a blocked Auto result into a usable, explicitly-None decision. Mode becomes
    /// Explicit because the frozen gate (<see cref="CompressionNegotiationRules.CanCompress"/>)
    /// only accepts Auto with ReasonCode AutoVerified; Effective=None is always safe because no
    /// compression header or compressed payload is produced. The original blocked reason is kept
    /// in the ReasonCode suffix and EvidenceSummary so the downgrade stays diagnosable.
    /// </summary>
    public static CompressionNegotiationResult FallbackToNone(CompressionNegotiationResult blocked)
    {
        ArgumentNullException.ThrowIfNull(blocked);
        return new CompressionNegotiationResult
        {
            Mode = CompressionSelectionMode.Explicit,
            Effective = CompressionKind.None,
            IsVerified = true,
            Blocked = false,
            ReasonCode = AutoFallbackNoneCode + ":" + blocked.ReasonCode,
            EvidenceSummary = blocked.EvidenceSummary,
            FormatVersion = 1
        };
    }

    private static void EnsureExplicitSupported(CompressionKind configured, DorisCompressionEvidence? evidence)
    {
        if (configured is not (CompressionKind.Gzip or CompressionKind.Zstd) || evidence is null ||
            !evidence.ProbePermitted || evidence.Nodes.Count == 0)
        {
            return; // no proof -> keep the user's explicit value (legacy compatibility)
        }

        var alive = evidence.Nodes.Where(node => node.Alive).ToList();
        if (alive.Count == 0 || alive.Any(node => !node.Verified))
        {
            return; // unknown evidence is not proof of incompatibility
        }

        var supported = configured switch
        {
            CompressionKind.Gzip => alive.All(node => node.SupportsGzip),
            CompressionKind.Zstd => alive.All(node => node.SupportsZstd),
            _ => true
        };
        if (supported)
        {
            return;
        }

        throw new InvalidOperationException(
            $"{ExplicitUnsupportedCode}: configured={configured}; source=show_backends;alive={alive.Count};" +
            "classification=unsupported; hint=switch to None/Gzip or CompressionMode=Auto");
    }
}