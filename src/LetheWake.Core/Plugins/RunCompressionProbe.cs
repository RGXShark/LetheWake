using LetheWake.Contracts;

namespace LetheWake.Core.Plugins;

/// <summary>
/// Optional Core-facing capability probe used by <see cref="RunCompressionResolver"/>.
/// The frozen <see cref="ICompressionCapabilityNegotiator"/> has no place for the per-run
/// <see cref="DorisSinkConfig"/>, so a sink that can prove backend compression capability exposes
/// this optional seam instead. A sink (or older plugin, fake, test double) without it keeps the
/// legacy explicit-compression path; nothing is required of plugins that cannot negotiate.
/// </summary>
public interface IRunCompressionCapabilityProbe
{
    /// <summary>
    /// Read-only capability probe (Doris <c>SHOW BACKENDS</c>). Returns <c>null</c> when no evidence
    /// could be collected (timeout / unavailable) and evidence with <c>ProbePermitted=false</c>
    /// when the account may not query backend capability. It never writes business data.
    /// </summary>
    Task<DorisCompressionEvidence?> ProbeAsync(DorisSinkConfig sink, CancellationToken ct);
}

/// <summary>
/// Conservative offline support matrix for Doris 4.x CSV Stream Load compression. Only the
/// versions exercised by the W1 offline plan are asserted: 4.0.8 supports Gzip only and 4.1.3
/// supports Gzip + Zstd; later patch levels in the same minor line inherit that floor. Every
/// other version is unknown (never assumed capable). This is a policy table used as probe
/// evidence, not a real-cluster compatibility claim.
/// </summary>
public static class DorisCompressionVersionSupport
{
    public static DorisCompressionNodeSupport Resolve(string? version)
    {
        if (!TryParse(version, out var parsed) || parsed.Major != 4)
        {
            return DorisCompressionProbe.UnknownSupport;
        }

        if (parsed.Minor == 0 && parsed.Build >= 8)
        {
            return new DorisCompressionNodeSupport(Gzip: true, Zstd: false, Verified: true);
        }

        if (parsed.Minor == 1 && parsed.Build >= 3)
        {
            return new DorisCompressionNodeSupport(Gzip: true, Zstd: true, Verified: true);
        }

        return DorisCompressionProbe.UnknownSupport;
    }

    /// <summary>Parse a numeric major.minor.patch prefix (e.g. "4.1.3-rc02" -> 4.1.3).</summary>
    public static bool TryParse(string? text, out Version version)
    {
        version = new Version();
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim();
        if (value.StartsWith('v') || value.StartsWith('V'))
        {
            value = value[1..];
        }

        var end = 0;
        while (end < value.Length && (char.IsAsciiDigit(value[end]) || value[end] == '.'))
        {
            end++;
        }

        var numeric = value[..end].TrimEnd('.');
        if (!Version.TryParse(numeric, out var parsed) || parsed.Major < 0 || parsed.Minor < 0 || parsed.Build < 0)
        {
            return false;
        }

        version = parsed;
        return true;
    }
}