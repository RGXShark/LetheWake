using System.Security.Cryptography;
using System.Text;

namespace LetheWake.Host.Web;

/// <summary>A server-verified local operator session (the display name is an audit label only).</summary>
public sealed record LocalOperatorSession(
    string SessionId,
    string DisplayName,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc);

/// <summary>
/// One issuance result. The secret is only returned to the response writer for the Set-Cookie
/// header; <see cref="ToString"/> deliberately omits it so a diagnostic log can never echo it.
/// </summary>
public sealed class LocalOperatorSessionIssue
{
    public required string SessionId { get; init; }
    public required string Secret { get; init; }
    public required string DisplayName { get; init; }
    public required DateTimeOffset IssuedAtUtc { get; init; }
    public required DateTimeOffset ExpiresAtUtc { get; init; }

    public override string ToString() =>
        $"LocalOperatorSessionIssue {{ SessionId = {SessionId}, DisplayName = {DisplayName}, " +
        $"IssuedAtUtc = {IssuedAtUtc:O}, ExpiresAtUtc = {ExpiresAtUtc:O} }}";
}

/// <summary>Validation result: valid, or the language-neutral rejection code and known session id.</summary>
public sealed record LocalOperatorSessionCheck(string Code, string? SessionId, LocalOperatorSession? Session)
{
    public bool IsValid => Code.Length == 0;

    public static LocalOperatorSessionCheck Valid(LocalOperatorSession session) =>
        new("", session.SessionId, session);

    public static LocalOperatorSessionCheck Failed(string code, string? sessionId = null) =>
        new(code, sessionId, null);
}

/// <summary>
/// Process-local, server-verifiable local operator sessions. The cookie carries 32 cryptographically
/// random bytes rendered as lowercase hex; only SHA-256(secret) is kept in memory and compared with
/// <see cref="CryptographicOperations.FixedTimeEquals"/>. The non-sensitive <c>sess_&lt;16hex&gt;</c>
/// session id is bound into approvals and may be written to audit; the secret is never persisted.
/// </summary>
public sealed class LocalOperatorSessionStore
{
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(30);
    public const int DefaultCapacity = 4096;
    public const string CookieName = "lw_recovery_session";
    public const string DefaultDisplayName = "local-console";
    public const string RequiredCode = "recovery_session_required";
    public const string ExpiredCode = "recovery_session_expired";
    public const string InvalidCode = "recovery_session_invalid";

    private readonly TimeProvider _time;
    private readonly TimeSpan _lifetime;
    private readonly int _capacity;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SessionRecord> _records = new(StringComparer.Ordinal);

    public LocalOperatorSessionStore(TimeProvider? timeProvider = null, TimeSpan? lifetime = null,
        int capacity = DefaultCapacity)
    {
        _time = timeProvider ?? TimeProvider.System;
        _lifetime = lifetime ?? DefaultLifetime;
        if (_lifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), "local operator session lifetime must be positive");
        }

        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "local operator session capacity must be positive");
        }

        _capacity = capacity;
    }

    public TimeSpan Lifetime => _lifetime;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _records.Count;
            }
        }
    }

    public LocalOperatorSessionIssue Issue(string? displayName = null)
    {
        var name = string.IsNullOrWhiteSpace(displayName) ? DefaultDisplayName : displayName;
        var issuedAt = _time.GetUtcNow();
        lock (_gate)
        {
            PruneExpiredLocked(issuedAt);
            if (_records.Count >= _capacity)
            {
                EvictOneLocked(issuedAt);
            }

            string sessionId;
            do
            {
                sessionId = "sess_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            } while (_records.ContainsKey(sessionId));

            var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var secretHash = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
            _records.Add(sessionId, new SessionRecord
            {
                SessionId = sessionId,
                SecretHash = secretHash,
                DisplayName = name,
                IssuedAtUtc = issuedAt,
                ExpiresAtUtc = issuedAt + _lifetime
            });
            return new LocalOperatorSessionIssue
            {
                SessionId = sessionId,
                Secret = secret,
                DisplayName = name,
                IssuedAtUtc = issuedAt,
                ExpiresAtUtc = issuedAt + _lifetime
            };
        }
    }

    /// <summary>
    /// Validate a cookie secret. When the optional header session id is supplied it must equal the
    /// server-side session id bound to the cookie's secret with <see cref="StringComparer.Ordinal"/>.
    /// </summary>
    public LocalOperatorSessionCheck Validate(string? secret, string? headerSessionId = null)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            return LocalOperatorSessionCheck.Failed(RequiredCode);
        }

        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            PruneExpiredLocked(now);
            SessionRecord? match = null;
            foreach (var record in _records.Values)
            {
                if (CryptographicOperations.FixedTimeEquals(record.SecretHash, presented))
                {
                    match = record;
                    break;
                }
            }

            if (match is null)
            {
                return LocalOperatorSessionCheck.Failed(InvalidCode);
            }

            if (now >= match.ExpiresAtUtc)
            {
                return LocalOperatorSessionCheck.Failed(ExpiredCode, match.SessionId);
            }

            if (headerSessionId is not null &&
                !string.Equals(headerSessionId, match.SessionId, StringComparison.Ordinal))
            {
                return LocalOperatorSessionCheck.Failed(InvalidCode, match.SessionId);
            }

            return LocalOperatorSessionCheck.Valid(new LocalOperatorSession(match.SessionId, match.DisplayName,
                match.IssuedAtUtc, match.ExpiresAtUtc));
        }
    }

    public static string BuildSetCookie(string secret) =>
        $"{CookieName}={secret}; HttpOnly; SameSite=Strict; Path=/api/recovery";

    public static string? ReadCookieSecret(HttpContext http) => http.Request.Cookies[CookieName];

    /// <summary>
    /// Reads the optional, non-authoritative display name. Multiple header values never match and
    /// malformed bodies are ignored; the default <c>local-console</c> is used instead.
    /// </summary>
    public static string? ReadSessionHeader(HttpContext http)
    {
        var values = http.Request.Headers["X-LetheWake-Session-Id"];
        return values.Count == 0 ? null : values.Count == 1 ? values[0] : values.ToString();
    }

    private void PruneExpiredLocked(DateTimeOffset now)
    {
        if (_records.Count == 0)
        {
            return;
        }

        // Keep one grace lifetime so a later request still observes the precise "expired" code.
        var forgetBefore = now - _lifetime;
        List<string>? expired = null;
        foreach (var (sessionId, record) in _records)
        {
            if (record.ExpiresAtUtc <= forgetBefore)
            {
                expired ??= [];
                expired.Add(sessionId);
            }
        }

        if (expired is not null)
        {
            foreach (var sessionId in expired)
            {
                _records.Remove(sessionId);
            }
        }
    }

    private void EvictOneLocked(DateTimeOffset now)
    {
        string? victim = null;
        var victimWasExpired = false;
        var victimIssuedAt = DateTimeOffset.MaxValue;
        foreach (var (sessionId, record) in _records)
        {
            var isExpired = record.ExpiresAtUtc <= now;
            if (victim is null ||
                (isExpired && !victimWasExpired) ||
                (isExpired == victimWasExpired && record.IssuedAtUtc < victimIssuedAt))
            {
                victim = sessionId;
                victimWasExpired = isExpired;
                victimIssuedAt = record.IssuedAtUtc;
            }
        }

        if (victim is not null)
        {
            _records.Remove(victim);
        }
    }

    private sealed class SessionRecord
    {
        public required string SessionId { get; init; }
        public required byte[] SecretHash { get; init; }
        public required string DisplayName { get; init; }
        public required DateTimeOffset IssuedAtUtc { get; init; }
        public required DateTimeOffset ExpiresAtUtc { get; init; }
    }
}
