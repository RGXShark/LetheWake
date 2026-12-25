using System.Net;
using System.Net.Sockets;

namespace LetheWake.Sink.Doris;

/// <summary>
/// W1 fix 03 redirect endpoint identity. A trusted redirect endpoint is the normalized
/// (scheme, IdnHost, effectivePort) tuple, for example <c>http://127.0.0.1:8030</c>,
/// <c>http://[::1]:8040</c> or <c>https://doris.example:443</c>. Scheme and host are lower-cased,
/// IDN hosts use Punycode, IPv6 is compressed and bracketed, and absent or explicit default ports
/// collapse to 80 for HTTP and 443 for HTTPS.
/// </summary>
public static class DorisRedirectEndpoint
{
    public static string Key(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return $"{uri.Scheme.ToLowerInvariant()}://{CanonicalHost(uri)}:{EffectivePort(uri)}";
    }

    public static string CanonicalHost(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.HostNameType != UriHostNameType.IPv6)
        {
            return uri.IdnHost.ToLowerInvariant();
        }

        var raw = uri.IdnHost;
        if (raw.Length > 1 && raw[0] == '[' && raw[^1] == ']')
        {
            raw = raw[1..^1];
        }

        return IPAddress.TryParse(raw, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{address.ToString().ToLowerInvariant()}]"
            : $"[{raw.ToLowerInvariant()}]";
    }

    public static int EffectivePort(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return uri.Scheme.ToLowerInvariant() switch
        {
            "http" => uri.IsDefaultPort ? 80 : uri.Port,
            "https" => uri.IsDefaultPort ? 443 : uri.Port,
            _ => uri.Port
        };
    }

    public static bool IsHttpScheme(string scheme) =>
        string.Equals(scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
}
