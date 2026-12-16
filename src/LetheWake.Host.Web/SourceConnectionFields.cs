using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using LetheWake.Contracts;

namespace LetheWake.Host.Web;

internal sealed record SourceConnectionDetails(
    string? Host,
    int? Port,
    string? Database,
    string? ServiceName,
    bool Sid,
    string? Username,
    string? Tls,
    string? Charset,
    string? Password)
{
    public static readonly SourceConnectionDetails Empty = new(null, null, null, null, false, null, null, null, null);
}

/// <summary>
/// Tolerant parser for the non-sensitive parts of built-in Oracle and MySQL connection strings.
/// It never throws for arbitrary input and keeps the password only for server-side credential rotation.
/// </summary>
internal static class SourceConnectionStringParser
{
    private static readonly Regex s_tnsHost = new(@"\(\s*HOST\s*=\s*([^)\s]+)\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex s_tnsPort = new(@"\(\s*PORT\s*=\s*(\d+)\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex s_tnsService = new(@"\(\s*SERVICE_NAME\s*=\s*([^)\s]+)\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex s_tnsSid = new(@"\(\s*SID\s*=\s*([^)\s]+)\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> s_oracleKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Data Source", "DataSource", "Server", "Host", "Address", "Addr", "Network Address",
        "User Id", "UserID", "UserId", "User", "Username", "UID",
        "Password", "Pwd", "Tns", "Connection Timeout", "ConnectionTimeout", "Pooling", "DBA Privilege"
    };

    public static SourceConnectionDetails Parse(SourceKind kind, string? raw)
    {
        try
        {
            return kind switch
            {
                SourceKind.Oracle => ParseOracle(raw),
                SourceKind.MySql => ParseMySql(raw),
                _ => SourceConnectionDetails.Empty
            };
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException
            or RegexMatchTimeoutException or NotSupportedException)
        {
            return SourceConnectionDetails.Empty;
        }
    }

    private static SourceConnectionDetails ParseOracle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return SourceConnectionDetails.Empty;
        var text = raw.Trim();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? dataSource;
        if (text.StartsWith('('))
        {
            dataSource = text;
        }
        else if (!text.Contains('=') || (!text.Contains(';') && !StartsWithOracleKey(text)))
        {
            // Bare TNS descriptor, Easy Connect string, or Easy Connect Plus with query parameters.
            dataSource = text;
        }
        else
        {
            map = ParsePairs(text);
            dataSource = First(map, "Data Source", "DataSource", "Server", "Host", "Address", "Addr", "Network Address");
            if (string.IsNullOrWhiteSpace(dataSource) && text.Contains("(DESCRIPTION", StringComparison.OrdinalIgnoreCase))
                dataSource = text;
        }

        var username = First(map, "User Id", "UserID", "UserId", "User", "Username", "UID");
        var password = First(map, "Password", "Pwd");
        var tls = First(map, "Tls", "SSL", "SslMode", "Ssl Mode");
        var charset = First(map, "Charset", "CharSet", "Character Set", "CharacterSet", "NLS_LANG");
        var location = ParseOracleDataSource(dataSource);
        return new SourceConnectionDetails(location.Host, location.Port, location.Database, location.ServiceName,
            location.Sid, Clean(username), Clean(tls), Clean(charset), password);
    }

    private static SourceConnectionDetails ParseMySql(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return SourceConnectionDetails.Empty;
        var text = raw.Trim();
        var map = ParsePairs(text);
        var server = First(map, "Server", "Host", "Data Source", "DataSource", "Address", "Addr", "Network Address");
        var portText = First(map, "Port");
        var database = First(map, "Database", "Initial Catalog");
        var username = First(map, "User ID", "UserID", "UserId", "User", "Username", "UID");
        var password = First(map, "Password", "Pwd");
        var tls = First(map, "SslMode", "Ssl Mode", "SSL Mode", "TLS", "Ssl");
        var charset = First(map, "CharacterSet", "Character Set", "CharSet", "Charset");

        int? explicitPort = null;
        if (!string.IsNullOrWhiteSpace(portText) && int.TryParse(portText.Trim(), out var parsedPort) && parsedPort > 0)
            explicitPort = parsedPort;
        string? host = null;
        int? hostPort = null;
        if (!string.IsNullOrWhiteSpace(server))
        {
            var first = server.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(first))
            {
                if (first.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) first = first[4..];
                var parts = SplitAuthority(first);
                host = CleanHost(parts.Host);
                hostPort = parts.Port;
            }
        }

        var port = explicitPort ?? hostPort ?? (host is not null ? 3306 : null);
        return new SourceConnectionDetails(host, port, Clean(database), null, false, Clean(username),
            Clean(tls), Clean(charset), password);
    }

    private static bool StartsWithOracleKey(string text)
    {
        var eq = text.IndexOf('=');
        if (eq <= 0) return false;
        return s_oracleKeys.Contains(text[..eq].Trim());
    }

    private static (string? Host, int? Port, string? Database, string? ServiceName, bool Sid) ParseOracleDataSource(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (null, null, null, null, false);
        var text = raw.Trim().Trim('"', '\'');
        if (text.StartsWith('(') || text.Contains("(DESCRIPTION", StringComparison.OrdinalIgnoreCase))
        {
            var host = CleanHost(MatchGroup(s_tnsHost, text));
            int? port = int.TryParse(MatchGroup(s_tnsPort, text), out var tnsPort) && tnsPort > 0 ? tnsPort : null;
            var service = CleanName(MatchGroup(s_tnsService, text));
            var sidName = CleanName(MatchGroup(s_tnsSid, text));
            var sid = service is null && sidName is not null;
            return (host, port ?? (host is not null ? 1521 : null), service ?? sidName, service, sid);
        }

        var s = text;
        if (s.StartsWith("ldap://", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("ldaps://", StringComparison.OrdinalIgnoreCase))
        {
            return (null, null, null, null, false);
        }
        while (s.StartsWith('@')) s = s[1..];
        if (s.StartsWith("//", StringComparison.Ordinal)) s = s[2..];
        var query = s.IndexOf('?');
        if (query >= 0) s = s[..query];
        var slash = s.IndexOf('/');
        var authority = slash >= 0 ? s[..slash] : s;
        var servicePart = slash >= 0 ? s[(slash + 1)..] : "";
        var serviceCut = servicePart.IndexOfAny([':', '/']);
        if (serviceCut >= 0) servicePart = servicePart[..serviceCut];

        var parts = SplitAuthority(authority);
        var hostPart = CleanHost(parts.Host);
        var portValue = parts.Port ?? (hostPart is not null ? 1521 : null);
        var suffix = CleanName(parts.Suffix);
        var serviceName = CleanName(servicePart);
        if (serviceName is not null)
            return (hostPart, portValue, serviceName, serviceName, false);
        if (suffix is not null)
            return (hostPart, portValue, suffix, null, true);
        return (hostPart, portValue, null, null, false);
    }

    private static (string? Host, int? Port, string? Suffix) SplitAuthority(string authority)
    {
        var value = authority.Trim();
        if (value.Length == 0) return (null, null, null);
        if (value[0] == '[')
        {
            var close = value.IndexOf(']');
            if (close > 0)
            {
                var host = value[1..close];
                var rest = value[(close + 1)..];
                if (rest.StartsWith(':'))
                {
                    var p = rest[1..];
                    var colon = p.IndexOf(':');
                    var portText = colon >= 0 ? p[..colon] : p;
                    var suffix = colon >= 0 ? p[(colon + 1)..] : null;
                    if (int.TryParse(portText, out var port)) return (host, port, suffix);
                    return (host, null, p);
                }
                return (host, null, null);
            }
            return (value.Trim('[', ']'), null, null);
        }

        var pieces = value.Split(':');
        if (pieces.Length == 1) return (pieces[0], null, null);
        if (pieces.Length == 2)
        {
            if (int.TryParse(pieces[1], out var port)) return (pieces[0], port, null);
            return (pieces[0], null, pieces[1]);
        }
        if (int.TryParse(pieces[1], out var parsedPort)) return (pieces[0], parsedPort, pieces[2]);
        return (pieces[0], null, pieces[2]);
    }

    private static Dictionary<string, string> ParsePairs(string raw)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var builder = new DbConnectionStringBuilder { ConnectionString = raw };
            foreach (object keyObject in builder.Keys)
            {
                var key = keyObject?.ToString()?.Trim();
                if (string.IsNullOrEmpty(key)) continue;
                if (builder.TryGetValue(key, out var value))
                    map[key] = value?.ToString() ?? "";
            }
            var fallback = ParsePairsFallback(raw, out bool continued);
            return continued ? fallback : map;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException
            or NotSupportedException)
        {
            return ParsePairsFallback(raw, out _);
        }
    }

    private static Dictionary<string, string> ParsePairsFallback(string raw, out bool continued)
    {
        continued = false;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? lastKey = null;
        int i = 0;
        while (i < raw.Length)
        {
            int start = i;
            int eq = -1;
            int semi = -1;
            for (int k = i; k < raw.Length; k++)
            {
                if (raw[k] == '=') { eq = k; break; }
                if (raw[k] == ';') { semi = k; break; }
            }

            if (semi >= 0 || eq < 0)
            {
                string segment = semi >= 0 ? raw[start..semi] : raw[start..];
                i = semi >= 0 ? semi + 1 : raw.Length;
                if (lastKey is not null)
                {
                    map[lastKey] = map[lastKey] + ";" + segment;
                    continued = true;
                }

                continue;
            }

            var key = raw[start..eq].Trim();
            i = eq + 1;
            if (key.Length == 0)
            {
                continue;
            }

            while (i < raw.Length && char.IsWhiteSpace(raw[i])) i++;
            string value;
            if (i < raw.Length && (raw[i] == '"' || raw[i] == '\''))
            {
                char quote = raw[i++];
                var builder = new StringBuilder();
                while (i < raw.Length)
                {
                    char c = raw[i++];
                    if (c == quote)
                    {
                        if (i < raw.Length && raw[i] == quote)
                        {
                            builder.Append(quote);
                            i++;
                            continue;
                        }

                        break;
                    }

                    builder.Append(c);
                }

                int close = raw.IndexOf(';', i);
                i = close < 0 ? raw.Length : close + 1;
                value = builder.ToString();
            }
            else
            {
                int end = raw.IndexOf(';', i);
                if (end < 0) end = raw.Length;
                value = raw[i..end].Trim();
                i = end < raw.Length ? end + 1 : end;
            }

            map[key] = value;
            lastKey = key;
        }

        return map;
    }

    private static string? MatchGroup(Regex regex, string input)
    {
        var match = regex.Match(input);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string? First(Dictionary<string, string> map, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (map.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return value;
        }
        return null;
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var cleaned = value.Trim();
        if (cleaned.Length >= 2 && ((cleaned[0] == '"' && cleaned[^1] == '"') ||
            (cleaned[0] == '\'' && cleaned[^1] == '\'')))
            cleaned = cleaned[1..^1].Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    private static string? CleanHost(string? value)
    {
        var cleaned = Clean(value);
        if (cleaned is null) return null;
        cleaned = cleaned.Trim('[', ']');
        if (cleaned.Length == 0 || cleaned.Contains('/') || cleaned.Contains('@') ||
            cleaned.Any(char.IsWhiteSpace))
            return null;
        return cleaned;
    }

    private static string? CleanName(string? value)
    {
        var cleaned = Clean(value);
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }
}