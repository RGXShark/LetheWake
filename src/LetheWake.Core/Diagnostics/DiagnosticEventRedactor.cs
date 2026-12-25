using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LetheWake.Contracts;

namespace LetheWake.Core.Diagnostics;

/// <summary>
/// Whitelist-first sanitizer for <see cref="DiagnosticEvent"/>. It never tries to "clean" arbitrary text by
/// masking known patterns: <see cref="DiagnosticEvent.Summary"/> is kept only when it is built from safe
/// machine-code tokens and integer/node fields. Free-form text, Authorization headers, credentials,
/// connection strings, raw response bodies, data rows and URLs carrying tokens therefore cannot survive;
/// they are dropped (Summary becomes null) instead of being passed through.
/// </summary>
public static class DiagnosticEventRedactor
{
    // A summary is either a bare machine code or a ';'-separated list of 'key=value' pairs where both the
    // key and the value are whitelisted. No '/', ':', '@', '"', '{', '}', '?' or '&' is accepted in a segment.
    private static readonly Regex s_code = new(@"\A[a-z][a-z0-9_.\-]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex s_state = new(@"\A[A-Z][A-Z0-9 _\-]{0,31}\z", RegexOptions.CultureInvariant);
    private static readonly Regex s_node = new(@"\A[a-z0-9][a-z0-9\-]{0,31}\z", RegexOptions.CultureInvariant);
    private static readonly Regex s_digits = new(@"\A[0-9]{1,20}\z", RegexOptions.CultureInvariant);
    private static readonly Regex s_exceptionType = new(@"\A[A-Za-z_][A-Za-z0-9_`]{0,127}\z", RegexOptions.CultureInvariant);

    private static readonly string[] s_sensitiveMarkers =
    [
        "authorization", "bearer", "password", "passwd", "secret", "token", "credential",
        "cookie", "apikey", "api_key", "connectionstring", "connection_string", "connection string"
    ];

    // Deep-redaction patterns for free text that can reach an export tree (engine error messages,
    // sanitized rule reasons and other recovery/first-error summaries). They are deliberately
    // destructive: a match replaces the value with a marker instead of trying to reconstruct it.
    private static readonly Regex s_html = new(
        @"(?is)<\s*(?:!doctype|html|head|body|div|span|script|table|tr|td|th|p|a|form|pre|h[1-6])\b[^>]*>",
        RegexOptions.CultureInvariant);

    private static readonly Regex s_jsonBody = new(
        @"\A\s*[\[{][\s\S]*[\]}]\s*\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex s_redactedMarker = new(
        @"\A\[redacted(?:-[a-z][a-z-]*)?\]\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex s_rowPairs = new(
        @"\b[A-Z][A-Z0-9_]{1,}\s*[=:]\s*\S",
        RegexOptions.CultureInvariant);

    private static readonly Regex s_rowAssign = new(
        @"\b[A-Z][A-Z0-9_]{2,}\s*=\s*\S",
        RegexOptions.CultureInvariant);

    private static readonly Regex s_sql = new(
        @"\b(?:select\b[\s\S]{0,500}?\bfrom\b|insert\s+into\b|replace\s+into\b|update\s+\S+\s+set\b|delete\s+from\b|merge\s+into\b|(?:create|alter|drop|truncate)\s+(?:temporary\s+|unique\s+|materialized\s+)?(?:table|view|index|database|trigger)\b|show\s+(?:tables|databases|partitions|stream\s+load|materialized\s+views)\b|refresh\s+materialized\s+view\b|pragma\s+\w+)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex s_authScheme = new(
        @"\b(?<scheme>bearer|basic)\s+(?<value>[A-Za-z0-9\-._~+/=]{4,})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex s_windowsPath = new(
        @"\b[A-Za-z]:[\\/][^\r\n""'<>|*?]+",
        RegexOptions.CultureInvariant);

    private static readonly Regex s_uncPath = new(
        """[\\]{2}[A-Za-z0-9._$-]+[\\][^\r\n"'<>|]+""",
        RegexOptions.CultureInvariant);

    private static readonly Regex s_unixPath = new(
        @"(?<![\w])/(?:home|var|tmp|Users|root|opt|etc|mnt|srv|usr|proc|dev|run|app|private)/[^\s""'<>|;,)]+",
        RegexOptions.CultureInvariant);

    private static readonly Regex s_stackFrame = new(
        @"(?m)^\s*at\s+[^\r\n]+",
        RegexOptions.CultureInvariant);

    private static readonly Regex s_arrow = new(
        @"\s*-+->\s*",
        RegexOptions.CultureInvariant);

    // Keys are normalised by dropping separators/spacing and lower-casing. Exact names cover the
    // connection-string fields; suffixes cover common variants such as db_password or auth_token.
    private static readonly HashSet<string> s_sensitiveKeyNames = new(StringComparer.Ordinal)
    {
        "password", "passwd", "pwd", "secret", "token",
        "accesstoken", "refreshtoken", "idtoken", "authtoken",
        "apikey", "accesskey", "secretkey", "appkey", "appsecret", "authkey",
        "privatekey", "clientsecret", "credential", "credentials",
        "cookie", "cookies", "authorization", "proxyauthorization",
        "sessionid", "connectionstring", "dsn",
        "user", "userid", "username", "uid",
        "datasource", "initialcatalog", "server", "host", "database",
        "hostname", "servername", "dbhost", "dbname", "databasename"
    };

    private static readonly string[] s_sensitiveKeySuffixes =
    [
        "password", "passwd", "pwd", "secret", "token", "apikey", "accesskey", "secretkey", "appkey",
        "appsecret", "authkey", "privatekey", "credential", "credentials", "cookie", "authorization",
        "sessionid", "connectionstring"
    ];

    private static readonly string[] s_sqlKeys = ["sql", "rawsql", "raw_sql", "statement", "sqltext", "sql_text"];

    private static readonly string[] s_bodyKeys =
    [
        "rawbody", "raw_body", "rawresponse", "raw_response", "responsebody", "response_body",
        "requestbody", "request_body", "responsebodytext", "body", "payload", "rowdata", "row_data",
        "rawrows", "raw_rows", "content"
    ];

    /// <summary>
    /// Whitelists a summary. Accepts a bare safe machine code, or ';'-separated segments of
    /// <c>code|retry|cancel|reason=&lt;machine-code&gt;</c>, <c>state=&lt;UPPER STATE&gt;</c>,
    /// <c>node=&lt;node-alias&gt;</c>, <c>stage=&lt;name&gt;</c> or <c>http|attempt|rows|bytes=&lt;digits&gt;</c>.
    /// Every other segment is dropped; if nothing safe remains the result is <c>null</c>.
    /// </summary>
    public static string? RedactSummary(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        // Scan quoted/unquoted secret values before splitting, so a ';' inside an unterminated or
        // quoted value can never make a fragment look like an independent safe whitelisted segment.
        var scanned = ScanSensitiveText(raw);
        var kept = new List<string>();
        var keptLength = 0;
        var start = 0;
        for (var index = 0; index <= scanned.Length; index++)
        {
            if (index < scanned.Length && scanned[index] is not (';' or '\r' or '\n'))
            {
                continue;
            }

            var segment = scanned[start..index].Trim();
            start = index + 1;
            if (segment.Length == 0)
            {
                continue;
            }

            if (IsWhitelistedSegment(segment))
            {
                if (keptLength > 0)
                {
                    keptLength += 2;
                }

                keptLength += segment.Length;
                kept.Add(segment);
                if (keptLength >= DiagnosticEventLimits.MaxSummaryLength)
                {
                    break;
                }
            }
        }

        if (kept.Count == 0)
        {
            return null;
        }

        var joined = string.Join("; ", kept);
        return DiagnosticEventLimits.Truncate(joined, DiagnosticEventLimits.MaxSummaryLength);
    }

    private static bool IsWhitelistedSegment(string segment)
    {
        foreach (var marker in s_sensitiveMarkers)
        {
            if (segment.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        var equals = segment.IndexOf('=');
        if (equals < 0)
        {
            return s_code.IsMatch(segment);
        }

        var key = segment[..equals].Trim();
        var value = segment[(equals + 1)..].Trim();
        if (value.Length == 0)
        {
            return false;
        }

        return key switch
        {
            "code" or "retry" or "cancel" or "reason" => s_code.IsMatch(value),
            "state" => s_state.IsMatch(value),
            "node" => s_node.IsMatch(value),
            "stage" => s_code.IsMatch(value),
            "http" or "attempt" or "rows" or "bytes" => s_digits.IsMatch(value),
            _ => false
        };
    }

    /// <summary>
    /// Applies the destructive-by-default whitelist and all length caps to an event before a sink retains it.
    /// A null/blank <c>EventId</c> is rejected (the event must already carry its stable reference id).
    /// </summary>
    public static DiagnosticEvent Sanitize(DiagnosticEvent diagnosticEvent)
    {
        ArgumentNullException.ThrowIfNull(diagnosticEvent);
        var eventId = Clean(diagnosticEvent.EventId, 64);
        if (eventId is null)
        {
            throw new ArgumentException("diagnostic_event_id_required", nameof(diagnosticEvent));
        }

        return diagnosticEvent with
        {
            EventId = eventId,
            ProjectName = RedactText(diagnosticEvent.ProjectName, DiagnosticEventLimits.MaxIdentifierLength),
            PipelineId = RedactText(diagnosticEvent.PipelineId, DiagnosticEventLimits.MaxIdentifierLength),
            RunId = RedactText(diagnosticEvent.RunId, DiagnosticEventLimits.MaxIdentifierLength),
            SplitId = RedactText(diagnosticEvent.SplitId, DiagnosticEventLimits.MaxIdentifierLength),
            Label = RedactText(diagnosticEvent.Label, DiagnosticEventLimits.MaxLabelLength),
            TransactionId = RedactText(diagnosticEvent.TransactionId,
                DiagnosticEventLimits.MaxTransactionIdLength),
            ErrorCode = RedactText(diagnosticEvent.ErrorCode, DiagnosticEventLimits.MaxErrorCodeLength),
            Summary = RedactSummary(diagnosticEvent.Summary),
            RetryReason = RedactText(diagnosticEvent.RetryReason, DiagnosticEventLimits.MaxReasonCodeLength),
            CancelReason = RedactText(diagnosticEvent.CancelReason, DiagnosticEventLimits.MaxReasonCodeLength),
            NodeCode = SafeNodeCode(diagnosticEvent.NodeCode),
            RemoteState = RedactText(diagnosticEvent.RemoteState, DiagnosticEventLimits.MaxRemoteStateLength),
            ExceptionType = SafeExceptionType(diagnosticEvent.ExceptionType)
        };
    }

    /// <summary>Trims, removes control characters and caps a plain identifier. Blank becomes null.</summary>
    public static string? Clean(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var buffer = new char[Math.Min(value.Length, maxLength)];
        var length = 0;
        foreach (var c in value)
        {
            if (length == buffer.Length) break;
            if (char.IsControl(c))
            {
                if (length > 0 && buffer[length - 1] != ' ') buffer[length++] = ' ';
                continue;
            }

            buffer[length++] = c;
        }

        return DiagnosticEventLimits.Truncate(new string(buffer, 0, length), maxLength);
    }

    /// <summary>A node alias such as <c>be-node-1</c>; addresses (with dots, colons, brackets) are rejected.</summary>
    public static string? SafeNodeCode(string? value)
    {
        var cleaned = Clean(value, DiagnosticEventLimits.MaxNodeCodeLength);
        return cleaned is not null && s_node.IsMatch(cleaned) ? cleaned : null;
    }

    /// <summary>Only a simple exception type name survives; messages/stack traces/namespaces are dropped.</summary>
    public static string? SafeExceptionType(string? value)
    {
        var cleaned = Clean(value, DiagnosticEventLimits.MaxExceptionTypeLength);
        if (cleaned is null) return null;
        var dot = cleaned.LastIndexOf('.');
        if (dot >= 0) cleaned = cleaned[(dot + 1)..];
        return s_exceptionType.IsMatch(cleaned) ? cleaned : null;
    }

    /// <summary>
    /// Destructively redacts free text that may be attached to a diagnostic export (engine error
    /// summaries, rule reasons, recovery detail). Credentials, authorization headers, URL query
    /// values, connection-string fields, raw SQL, machine-like row data, raw remote response bodies
    /// and local absolute paths are removed; already-whitelisted machine summaries pass through
    /// unchanged. The complete input is redacted first and only then length-bounded by
    /// <paramref name="maxLength"/>; the character scan is linear and delimiter-aware.
    /// </summary>
    public static string? RedactText(string? raw, int maxLength = DiagnosticEventLimits.MaxExportTextLength)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        maxLength = Math.Max(16, Math.Min(maxLength, DiagnosticEventLimits.MaxExportTextLength));
        var trimmed = raw.Trim();

        // Redaction markers are idempotent; a string that merely starts with one is still inspected.
        if (s_redactedMarker.IsMatch(trimmed))
        {
            return trimmed;
        }

        // A summary that is already a pure whitelisted machine token list is safe and idempotent.
        var whitelisted = RedactSummary(trimmed);
        if (whitelisted is not null && string.Equals(whitelisted, trimmed, StringComparison.Ordinal))
        {
            return DiagnosticEventLimits.Truncate(whitelisted, maxLength);
        }

        // IMPORTANT: never slice the input before this pass. A slice through an open quoted value or
        // a comma/semicolon-delimited value would hide the real delimiter from the scanner and
        // could leave the tail of the secret behind after truncation.
        var text = ScanSensitiveText(trimmed);

        text = s_stackFrame.Replace(text, "at [redacted-frame]");
        text = s_arrow.Replace(text, " -> ");
        text = s_windowsPath.Replace(text, "[redacted-path]");
        text = s_uncPath.Replace(text, "[redacted-path]");
        text = s_unixPath.Replace(text, "[redacted-path]");
        text = s_authScheme.Replace(text, match =>
            match.Groups["scheme"].Value + " [redacted]");

        text = RedactWholeTextKinds(text);

        return Clean(text, maxLength);
    }

    /// <summary>
    /// Delimiter-aware, single-pass scan of free text. It recognises quoted and unquoted keys
    /// (including JSON-style quoted keys), quoted values with backslash and doubled-quote escapes,
    /// nested {}/()/[] values, unterminated values (shielded to the current line end) and
    /// the special value shapes used by Authorization headers, URL userinfo and URL queries.
    /// </summary>
    private static string ScanSensitiveText(string text)
    {
        var output = new StringBuilder(text.Length);
        var index = 0;
        while (index < text.Length)
        {
            if (TryRedactUrlCredential(text, index, output, out var credentialEnd))
            {
                index = credentialEnd;
                continue;
            }

            if (TryMatchSensitiveKey(text, index, out var keyEnd, out var normalizedKey))
            {
                var separatorIndex = SkipHorizontalWhitespace(text, keyEnd);
                if (separatorIndex < text.Length && (text[separatorIndex] == ':' || text[separatorIndex] == '='))
                {
                    var valueStart = SkipWhitespace(text, separatorIndex + 1);
                    if (valueStart < text.Length)
                    {
                        var valueFirst = text[valueStart];
                        if (valueFirst is '"' or '\'')
                        {
                            var afterQuote = FindClosingQuote(text, valueStart);
                            if (afterQuote >= 0)
                            {
                                // Closed quoted value: keep the matching pair around the marker.
                                output.Append(text, index, valueStart - index + 1);
                                output.Append("[redacted]");
                                output.Append(valueFirst);
                                index = afterQuote;
                            }
                            else
                            {
                                // Unterminated quote: never emit a dangling opening quote. The
                                // boundary is unknown, so shield to the end of this line; a
                                // semicolon inside the unterminated value is still part of the
                                // unknown value and must never stop the shield.
                                output.Append(text, index, valueStart - index);
                                output.Append("[redacted]");
                                index = SkipToLineEnd(text, valueStart + 1);
                            }

                            continue;
                        }

                        if (valueFirst is '{' or '(' or '[')
                        {
                            var afterBracket = FindMatchingBracket(text, valueStart);
                            output.Append(text, index, valueStart - index);
                            output.Append("[redacted]");
                            index = afterBracket >= 0
                                ? afterBracket
                                : SkipToLineEnd(text, valueStart + 1);
                            continue;
                        }

                        if (IsAuthorizationKey(normalizedKey))
                        {
                            var valueEnd = ScanAuthorizationValue(text, valueStart);
                            output.Append(text, index, valueStart - index);
                            output.Append("[redacted]");
                            index = valueEnd;
                            continue;
                        }

                        var end = ScanUnquotedValue(text, valueStart);
                        if (end == valueStart)
                        {
                            output.Append(text, index, valueStart - index);
                            index = valueStart;
                            continue;
                        }

                        output.Append(text, index, valueStart - index);
                        output.Append("[redacted]");
                        index = end;
                        continue;
                    }
                }
                else if (IsPhraseKey(normalizedKey) && TryScanPhraseValue(text, keyEnd, out var phraseEnd))
                {
                    output.Append(text, index, keyEnd - index);
                    output.Append(" [redacted]");
                    index = phraseEnd;
                    continue;
                }
            }

            if (text[index] == '?' && TryRedactUrlQuery(text, index, out var queryEnd))
            {
                output.Append("?[redacted]");
                index = queryEnd;
                continue;
            }

            output.Append(text[index]);
            index++;
        }

        return output.ToString();
    }

    private static bool TryMatchSensitiveKey(string text, int start, out int keyEnd, out string normalized)
    {
        keyEnd = start;
        normalized = string.Empty;
        if (start > 0 && IsKeyWordChar(text[start - 1]))
        {
            return false;
        }

        var first = text[start];
        if (first is '"' or '\'' or '`')
        {
            var quote = first;
            var close = start + 1;
            while (close < text.Length)
            {
                var c = text[close];
                if (c == '\\' && close + 1 < text.Length)
                {
                    close += 2;
                    continue;
                }

                if (c is '\r' or '\n')
                {
                    return false;
                }

                if (c == quote)
                {
                    break;
                }

                close++;
            }

            if (close >= text.Length || text[close] != quote)
            {
                return false;
            }

            var candidate = NormalizeKeyName(text.AsSpan(start + 1, close - start - 1));
            if (candidate.Length == 0 || !IsSensitiveKeyName(candidate))
            {
                return false;
            }

            normalized = candidate;
            keyEnd = close + 1;
            return true;
        }

        if (!char.IsAsciiLetter(first))
        {
            return false;
        }

        Span<int> wordEnds = stackalloc int[3];
        var wordCount = 0;
        var cursor = start;
        while (cursor < text.Length && IsKeyWordChar(text[cursor]))
        {
            cursor++;
        }

        wordEnds[wordCount++] = cursor;

        // Connection-string keys such as "user id", "data source" and "initial catalog" contain
        // spaces; try the longest adjacent-word combination first and fall back to shorter keys.
        for (var extra = 1; extra < 3; extra++)
        {
            var probe = cursor;
            while (probe < text.Length && (text[probe] == ' ' || text[probe] == '\t'))
            {
                probe++;
            }

            if (probe == cursor || probe >= text.Length || !char.IsAsciiLetter(text[probe]))
            {
                break;
            }

            while (probe < text.Length && IsKeyWordChar(text[probe]))
            {
                probe++;
            }

            wordEnds[wordCount++] = probe;
            cursor = probe;
        }

        for (var count = wordCount; count >= 1; count--)
        {
            var candidate = NormalizeKeyName(text.AsSpan(start, wordEnds[count - 1] - start));
            if (candidate.Length > 0 && IsSensitiveKeyName(candidate))
            {
                normalized = candidate;
                keyEnd = wordEnds[count - 1];
                return true;
            }
        }

        return false;
    }

    private static bool IsSensitiveKeyName(string normalized)
    {
        if (s_sensitiveKeyNames.Contains(normalized))
        {
            return true;
        }

        foreach (var suffix in s_sensitiveKeySuffixes)
        {
            if (normalized.EndsWith(suffix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPhraseKey(string normalized)
    {
        if (normalized is "authorization" or "proxyauthorization" or "user" or "userid" or "username" or "uid"
            or "datasource" or "initialcatalog" or "server" or "host" or "database"
            or "hostname" or "servername" or "dbhost" or "dbname" or "databasename")
        {
            return false;
        }

        return IsSensitiveKeyName(normalized);
    }

    private static bool IsAuthorizationKey(string normalized) =>
        normalized.EndsWith("authorization", StringComparison.Ordinal);

    private static bool TryScanPhraseValue(string text, int keyEnd, out int valueEnd)
    {
        valueEnd = keyEnd;
        var afterKey = SkipHorizontalWhitespace(text, keyEnd);
        if (afterKey == keyEnd || afterKey >= text.Length)
        {
            return false;
        }

        var wordEnd = afterKey;
        while (wordEnd < text.Length && char.IsAsciiLetter(text[wordEnd]))
        {
            wordEnd++;
        }

        if (wordEnd == afterKey)
        {
            return false;
        }

        var verb = text.AsSpan(afterKey, wordEnd - afterKey);
        if (!(verb.Equals("is", StringComparison.OrdinalIgnoreCase) ||
              verb.Equals("was", StringComparison.OrdinalIgnoreCase) ||
              verb.Equals("are", StringComparison.OrdinalIgnoreCase) ||
              verb.Equals("were", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (wordEnd >= text.Length || (text[wordEnd] != ' ' && text[wordEnd] != '\t'))
        {
            return false;
        }

        var valueStart = SkipWhitespace(text, wordEnd + 1);
        if (valueStart >= text.Length)
        {
            return false;
        }

        valueEnd = ScanUnquotedValue(text, valueStart);
        return valueEnd > valueStart;
    }

    private static int ScanUnquotedValue(string text, int valueStart)
    {
        var index = valueStart;
        while (index < text.Length)
        {
            var c = text[index];
            if (c is '\r' or '\n' or ';')
            {
                return index;
            }

            if (c is '"' or '\'')
            {
                var afterQuote = FindClosingQuote(text, index);
                if (afterQuote < 0)
                {
                    // Unmatched quote inside an unquoted value: the boundary is unknown.
                    return SkipToLineEnd(text, index);
                }

                index = afterQuote;
                continue;
            }

            if (c == '\\')
            {
                index = Math.Min(text.Length, index + 2);
                continue;
            }

            if (c is ',' or '&')
            {
                var next = SkipHorizontalWhitespace(text, index + 1);
                if (LooksLikeFieldAssignment(text, next))
                {
                    return index;
                }

                index++;
                continue;
            }

            if (c is ' ' or '\t')
            {
                var next = SkipHorizontalWhitespace(text, index + 1);
                if (LooksLikeFieldAssignment(text, next))
                {
                    return index;
                }

                index++;
                continue;
            }

            index++;
        }

        return index;
    }

    private static int ScanAuthorizationValue(string text, int valueStart)
    {
        var wordEnd = valueStart;
        while (wordEnd < text.Length && char.IsAsciiLetter(text[wordEnd]))
        {
            wordEnd++;
        }

        var scheme = text.AsSpan(valueStart, wordEnd - valueStart);
        var singleTokenScheme = scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
                                scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase);
        var index = valueStart;
        while (index < text.Length)
        {
            var c = text[index];
            if (c is '\r' or '\n' or ';')
            {
                return index;
            }

            if (singleTokenScheme && (c is ',' or ' ' or '\t'))
            {
                var next = SkipHorizontalWhitespace(text, index + 1);
                if (LooksLikeFieldAssignment(text, next))
                {
                    return index;
                }
            }

            index++;
        }

        return index;
    }

    private static int FindClosingQuote(string text, int openIndex)
    {
        var quote = text[openIndex];
        var index = openIndex + 1;
        while (index < text.Length)
        {
            var c = text[index];
            if (c == '\\')
            {
                index += 2;
                continue;
            }

            if (c == quote)
            {
                if (index + 1 < text.Length && text[index + 1] == quote)
                {
                    // Doubled quote escape (e.g. SQL '' or "..." with "" inside).
                    index += 2;
                    continue;
                }

                return index + 1;
            }

            index++;
        }

        return -1;
    }

    private static int FindMatchingBracket(string text, int start)
    {
        var expected = new List<char>();
        var index = start;
        while (index < text.Length)
        {
            var c = text[index];
            if (c is '"' or '\'')
            {
                var afterQuote = FindClosingQuote(text, index);
                if (afterQuote < 0)
                {
                    return -1;
                }

                index = afterQuote;
                continue;
            }

            if (c == '\\')
            {
                index += 2;
                continue;
            }

            if (c is '{' or '(' or '[')
            {
                expected.Add(c switch
                {
                    '{' => '}',
                    '(' => ')',
                    _ => ']'
                });
                index++;
                continue;
            }

            if (c is '}' or ')' or ']')
            {
                if (expected.Count == 0 || expected[^1] != c)
                {
                    return -1;
                }

                expected.RemoveAt(expected.Count - 1);
                index++;
                if (expected.Count == 0)
                {
                    return index;
                }

                continue;
            }

            index++;
        }

        return -1;
    }

    private static int SkipToLineEnd(string text, int index)
    {
        while (index < text.Length)
        {
            // Never stop at ';': an unterminated quoted/bracketed value may itself contain a
            // semicolon, and stopping there would leave the remainder of the secret visible.
            if (text[index] is '\r' or '\n')
            {
                return index;
            }

            index++;
        }

        return index;
    }

    private static bool LooksLikeFieldAssignment(string text, int index)
    {
        if (index < 0 || index >= text.Length)
        {
            return false;
        }

        var first = text[index];
        if (first is '"' or '\'' or '`')
        {
            var close = index + 1;
            while (close < text.Length && text[close] != first)
            {
                if (text[close] is '\r' or '\n')
                {
                    return false;
                }

                if (text[close] == '\\' && close + 1 < text.Length)
                {
                    close += 2;
                    continue;
                }

                close++;
            }

            if (close >= text.Length || text[close] != first)
            {
                return false;
            }

            var afterKey = SkipHorizontalWhitespace(text, close + 1);
            return afterKey < text.Length && (text[afterKey] == ':' || text[afterKey] == '=');
        }

        if (!char.IsAsciiLetter(first) && first != '_')
        {
            return false;
        }

        var cursor = index + 1;
        while (cursor < text.Length && (IsKeyWordChar(text[cursor]) || text[cursor] == '.'))
        {
            cursor++;
        }

        var separator = SkipHorizontalWhitespace(text, cursor);
        return separator < text.Length && (text[separator] == ':' || text[separator] == '=');
    }

    private static bool TryRedactUrlQuery(string text, int questionIndex, out int queryEnd)
    {
        queryEnd = questionIndex;
        var hasEquals = false;
        var index = questionIndex + 1;
        while (index < text.Length)
        {
            var c = text[index];
            if (char.IsWhiteSpace(c) || c is ';' or '"' or '\'' or '<' or '>' or '#')
            {
                break;
            }

            if (c == '=')
            {
                hasEquals = true;
            }

            index++;
        }

        if (!hasEquals)
        {
            return false;
        }

        queryEnd = index;
        return true;
    }

    private static bool TryRedactUrlCredential(string text, int start, StringBuilder output, out int end)
    {
        end = start;
        if (!char.IsAsciiLetter(text[start]))
        {
            return false;
        }

        if (start > 0 && IsUrlSchemeChar(text[start - 1]))
        {
            return false;
        }

        var schemeEnd = start;
        var limit = Math.Min(text.Length, start + 33);
        while (schemeEnd < limit && IsUrlSchemeChar(text[schemeEnd]))
        {
            schemeEnd++;
        }

        if (schemeEnd == start || schemeEnd + 2 >= text.Length ||
            text[schemeEnd] != ':' || text[schemeEnd + 1] != '/' || text[schemeEnd + 2] != '/')
        {
            return false;
        }

        var authorityStart = schemeEnd + 3;
        var cursor = authorityStart;
        var at = -1;
        while (cursor < text.Length)
        {
            var c = text[cursor];
            if (char.IsWhiteSpace(c) ||
                c is '/' or '?' or '#' or '"' or '\'' or '<' or '>' or ')' or ']' or ',' or ';')
            {
                break;
            }

            if (c == '@')
            {
                at = cursor;
            }

            cursor++;
        }

        if (at < 0)
        {
            return false;
        }

        output.Append(text, start, authorityStart - start);
        output.Append("[redacted]@");
        end = at + 1;
        return true;
    }

    private static bool IsUrlSchemeChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.';

    private static bool IsKeyWordChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '_' or '-';

    private static int SkipHorizontalWhitespace(string text, int index)
    {
        while (index < text.Length && (text[index] == ' ' || text[index] == '\t'))
        {
            index++;
        }

        return index;
    }

    private static int SkipWhitespace(string text, int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }

        return index;
    }

    private static string NormalizeKeyName(ReadOnlySpan<char> value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Applies the destructive whole-text classifiers (HTML/JSON bodies, SQL, row-like data) after
    /// the delimiter-aware scan. When a classifier starts after a safe prefix (for example
    /// <c>sync_failed: </c>), only the matched body is replaced and the prefix is preserved.
    /// </summary>
    private static string RedactWholeTextKinds(string text)
    {
        if (s_jsonBody.IsMatch(text))
        {
            return "[redacted-body]";
        }

        var bestIndex = int.MaxValue;
        var bestMarker = string.Empty;

        void Consider(int index, string marker)
        {
            if (index >= 0 && index < bestIndex)
            {
                bestIndex = index;
                bestMarker = marker;
            }
        }

        var html = s_html.Match(text);
        if (html.Success)
        {
            Consider(html.Index, "[redacted-body]");
        }

        Consider(FindEmbeddedJsonBodyStart(text), "[redacted-body]");

        var sql = s_sql.Match(text);
        if (sql.Success)
        {
            Consider(sql.Index, "[redacted-sql]");
        }

        var rowStart = FindRowDataStart(text);
        if (rowStart != int.MaxValue)
        {
            Consider(rowStart, "[redacted-rows]");
        }

        return bestIndex == int.MaxValue ? text : text[..bestIndex] + bestMarker;
    }

    private static int FindEmbeddedJsonBodyStart(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            var c = text[index];
            if (c is not ('{' or '['))
            {
                continue;
            }

            if (index > 0 && IsKeyWordChar(text[index - 1]))
            {
                continue;
            }

            var after = FindMatchingBracket(text, index);
            if (after < 0)
            {
                continue;
            }

            if (LooksLikeJsonBody(text, index, after))
            {
                return index;
            }
        }

        return -1;
    }

    private static bool LooksLikeJsonBody(string text, int openIndex, int afterIndex)
    {
        var innerStart = openIndex + 1;
        var innerEnd = afterIndex - 1;
        while (innerStart < innerEnd && char.IsWhiteSpace(text[innerStart]))
        {
            innerStart++;
        }

        while (innerEnd > innerStart && char.IsWhiteSpace(text[innerEnd - 1]))
        {
            innerEnd--;
        }

        if (text[openIndex] == '{')
        {
            var hasQuote = false;
            var hasColon = false;
            for (var index = innerStart; index < innerEnd; index++)
            {
                if (text[index] == '"')
                {
                    hasQuote = true;
                }
                else if (text[index] == ':')
                {
                    hasColon = true;
                }

                if (hasQuote && hasColon)
                {
                    return true;
                }
            }

            return false;
        }

        if (innerStart >= innerEnd)
        {
            return false;
        }

        var first = text[innerStart];
        if (first is not ('"' or '{' or '[' or '-' or 't' or 'f' or 'n') && !char.IsAsciiDigit(first))
        {
            return false;
        }

        for (var index = innerStart; index < innerEnd; index++)
        {
            if (text[index] is '"' or '{' or '[')
            {
                return true;
            }
        }

        return false;
    }

    private static int FindRowDataStart(string text)
    {
        var firstPair = -1;
        var pairCount = 0;
        foreach (Match match in s_rowPairs.Matches(text))
        {
            if (pairCount == 0)
            {
                firstPair = match.Index;
            }

            pairCount++;
            if (pairCount >= 2)
            {
                break;
            }
        }

        var start = pairCount >= 2 ? firstPair : int.MaxValue;
        var assign = s_rowAssign.Match(text);
        if (assign.Success && assign.Index < start)
        {
            start = assign.Index;
        }

        return start;
    }

    /// <summary>
    /// Walks a possibly multi-level <see cref="Exception"/> chain (bounded depth and node count) and
    /// returns one flattened, redacted text where every inner message passes through
    /// <see cref="RedactText"/> before concatenation and final truncation.
    /// </summary>
    public static string? RedactExceptionChain(Exception? exception,
        int maxLength = DiagnosticEventLimits.MaxExceptionChainLength)
    {
        if (exception is null)
        {
            return null;
        }

        maxLength = Math.Max(32, Math.Min(maxLength, DiagnosticEventLimits.MaxExportTextLength));
        var parts = new List<string>();
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var truncated = false;

        void Visit(Exception current, int depth)
        {
            if (parts.Count >= 32 || depth >= 16)
            {
                truncated = true;
                return;
            }

            if (!visited.Add(current))
            {
                return;
            }

            var type = SafeExceptionType(current.GetType().FullName ?? current.GetType().Name) ?? "Exception";
            var message = RedactText(current.Message, maxLength);
            parts.Add(message is null ? type : type + ": " + message);
            if (parts.Count >= 32)
            {
                truncated = true;
                return;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    Visit(inner, depth + 1);
                }

                return;
            }

            if (current.InnerException is { } next)
            {
                Visit(next, depth + 1);
            }
        }

        Visit(exception, 0);
        if (truncated)
        {
            parts.Add("...");
        }

        return DiagnosticEventLimits.Truncate(string.Join(" -> ", parts), maxLength);
    }

    /// <summary>
    /// Recursively redacts a JSON tree produced for diagnostics display/export. Sensitive property
    /// names are replaced wholesale (never inspected), raw SQL/body-like property names are
    /// replaced by a marker, and every string leaf passes through <see cref="RedactText"/>.
    /// The input tree is not mutated; a new sanitized node is returned.
    /// </summary>
    public static JsonNode? RedactTree(JsonNode? node, int depth = 0)
    {
        if (node is null)
        {
            return null;
        }

        if (depth > 32)
        {
            return JsonValue.Create("[redacted-depth]");
        }

        switch (node)
        {
            case JsonObject obj:
            {
                var result = new JsonObject();
                foreach (var pair in obj)
                {
                    if (pair.Value is null)
                    {
                        result[pair.Key] = null;
                    }
                    else if (IsSensitiveKey(pair.Key))
                    {
                        result[pair.Key] = "[redacted]";
                    }
                    else if (IsSqlKey(pair.Key))
                    {
                        result[pair.Key] = "[redacted-sql]";
                    }
                    else if (IsBodyKey(pair.Key))
                    {
                        result[pair.Key] = "[redacted-body]";
                    }
                    else
                    {
                        result[pair.Key] = RedactTree(pair.Value, depth + 1);
                    }
                }

                return result;
            }
            case JsonArray array:
            {
                var result = new JsonArray();
                foreach (var item in array)
                {
                    result.Add(RedactTree(item, depth + 1));
                }

                return result;
            }
            case JsonValue value:
                if (value.TryGetValue<string>(out var text))
                {
                    return JsonValue.Create(RedactText(text));
                }

                return value.DeepClone();
            default:
                return node.DeepClone();
        }
    }

    private static bool IsSensitiveKey(string key) => IsSensitiveKeyName(NormalizeKey(key));

    private static bool IsSqlKey(string key)
    {
        var normalized = NormalizeKey(key);
        return s_sqlKeys.Any(marker => normalized.Equals(marker, StringComparison.Ordinal));
    }

    private static bool IsBodyKey(string key)
    {
        var normalized = NormalizeKey(key);
        return s_bodyKeys.Any(marker => normalized.Equals(marker, StringComparison.Ordinal));
    }

    private static string NormalizeKey(string key) => NormalizeKeyName(key);
}
