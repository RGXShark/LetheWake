using System.Net;

namespace LetheWake.Sink.Doris;

public sealed record DorisRedirectDecision(bool Allowed, string? ErrorCode, Uri? Target)
{
    public static DorisRedirectDecision Deny(string code) => new(false, code, null);
    public static DorisRedirectDecision Allow(Uri target) => new(true, null, target);
}

/// <summary>
/// T22/W1-03 redirect authorization. A Location value is never an authorization: only the exact
/// configured (scheme, normalized host, effective port) endpoints are trusted, HTTPS may not
/// downgrade to HTTP, the path/query must stay on the same stream-load resource and loops/hop
/// limits fail closed BEFORE any credential or body is sent to the target. A bare host name from a
/// pre-fix caller is accepted only on the scheme's default port; it never authorizes every port.
/// </summary>
public static class DorisRedirectPolicy
{
    public const int DefaultMaxRedirects = 3;

    /// <summary>The target host is in the trusted endpoint set but its exact endpoint is not.</summary>
    public const string UntrustedEndpointErrorCode = "redirect_untrusted_endpoint";

    /// <summary>
    /// The target shares a host with a trusted endpoint but its port is not configured and no BE
    /// endpoint is configured. The actionable fix is to list the trusted BE endpoint in
    /// <see cref="LetheWake.Contracts.DorisSinkConfig.BeHttpEndpoints"/>.
    /// </summary>
    public const string ConfigureBeHttpEndpointsErrorCode =
        "redirect_untrusted_endpoint_configure_be_http_endpoints";

    public static DorisRedirectDecision Evaluate(
        Uri requestUri,
        Uri? location,
        IReadOnlySet<string> trustedHosts,
        IReadOnlySet<string> visitedUris,
        int redirectsAlreadyFollowed,
        int maxRedirects = DefaultMaxRedirects,
        bool beEndpointsConfigured = false)
    {
        if (location is null)
        {
            return DorisRedirectDecision.Deny("redirect_missing_location");
        }

        if (!location.IsAbsoluteUri)
        {
            return DorisRedirectDecision.Deny("redirect_invalid_location");
        }

        if (!DorisRedirectEndpoint.IsHttpScheme(location.Scheme))
        {
            return DorisRedirectDecision.Deny("redirect_scheme_unsupported");
        }

        if (!string.IsNullOrEmpty(location.UserInfo))
        {
            return DorisRedirectDecision.Deny("redirect_userinfo_rejected");
        }

        if (string.Equals(requestUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(location.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return DorisRedirectDecision.Deny("redirect_downgrade_rejected");
        }

        if (!string.IsNullOrEmpty(location.Fragment))
        {
            return DorisRedirectDecision.Deny("redirect_fragment_rejected");
        }

        if (string.IsNullOrEmpty(location.Host))
        {
            return DorisRedirectDecision.Deny("redirect_untrusted_host");
        }

        var trust = ClassifyTrust(location, trustedHosts);
        if (trust == RedirectTrust.None)
        {
            return DorisRedirectDecision.Deny("redirect_untrusted_host");
        }

        if (trust == RedirectTrust.HostOnly)
        {
            return DorisRedirectDecision.Deny(beEndpointsConfigured
                ? UntrustedEndpointErrorCode
                : ConfigureBeHttpEndpointsErrorCode);
        }

        if (!string.Equals(location.AbsolutePath, requestUri.AbsolutePath, StringComparison.Ordinal) ||
            !string.Equals(location.Query, requestUri.Query, StringComparison.Ordinal))
        {
            return DorisRedirectDecision.Deny("redirect_target_mismatch");
        }

        if (visitedUris.Contains(Normalize(location)))
        {
            return DorisRedirectDecision.Deny("redirect_loop_rejected");
        }

        if (redirectsAlreadyFollowed >= maxRedirects)
        {
            return DorisRedirectDecision.Deny("redirect_limit_exceeded");
        }

        return DorisRedirectDecision.Allow(location);
    }

    public static string Normalize(Uri uri) => $"{DorisRedirectEndpoint.Key(uri)}{uri.PathAndQuery}";

    /// <summary>
    /// Builds the trusted authorization set. Every entry is the canonical
    /// (scheme, IdnHost, effectivePort) endpoint key, never a bare host name, so configuring one
    /// port on a host cannot authorize another port on the same host.
    /// </summary>
    public static HashSet<string> TrustedHosts(IEnumerable<string> endpoints)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var endpoint in endpoints)
        {
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                continue;
            }

            if (Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) &&
                DorisRedirectEndpoint.IsHttpScheme(uri.Scheme) &&
                !string.IsNullOrEmpty(uri.Host))
            {
                hosts.Add(DorisRedirectEndpoint.Key(uri));
            }
        }

        return hosts;
    }

    private enum RedirectTrust
    {
        None,
        HostOnly,
        Endpoint
    }

    private static RedirectTrust ClassifyTrust(Uri location, IReadOnlySet<string> trustedHosts)
    {
        var key = DorisRedirectEndpoint.Key(location);
        if (trustedHosts.Contains(key))
        {
            return RedirectTrust.Endpoint;
        }

        var hostKnown = false;
        foreach (var candidate in trustedHosts)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var entry = candidate.Trim();
            if (entry.Contains("://", StringComparison.Ordinal))
            {
                if (!Uri.TryCreate(entry, UriKind.Absolute, out var trustedUri) ||
                    !DorisRedirectEndpoint.IsHttpScheme(trustedUri.Scheme) ||
                    string.IsNullOrEmpty(trustedUri.Host))
                {
                    continue;
                }

                if (!string.Equals(DorisRedirectEndpoint.CanonicalHost(location),
                        DorisRedirectEndpoint.CanonicalHost(trustedUri), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(DorisRedirectEndpoint.Key(trustedUri), key, StringComparison.OrdinalIgnoreCase))
                {
                    return RedirectTrust.Endpoint;
                }

                hostKnown = true;
            }
            else if (LegacyHostMatches(location, entry))
            {
                hostKnown = true;
                // Backwards compatibility for legacy callers that passed only a bare host name:
                // only the protocol's default port is authorized, never every port on that host.
                if (location.IsDefaultPort)
                {
                    return RedirectTrust.Endpoint;
                }
            }
        }

        return hostKnown ? RedirectTrust.HostOnly : RedirectTrust.None;
    }

    private static bool LegacyHostMatches(Uri location, string candidate)
    {
        var host = candidate;
        if (host.Length > 1 && host[0] == '[' && host[^1] == ']')
        {
            host = host[1..^1];
        }

        if (location.HostNameType == UriHostNameType.IPv6)
        {
            return IPAddress.TryParse(host, out var candidateAddress) &&
                   IPAddress.TryParse(location.IdnHost, out var locationAddress) &&
                   candidateAddress.Equals(locationAddress);
        }

        return string.Equals(host, location.IdnHost, StringComparison.OrdinalIgnoreCase);
    }
}