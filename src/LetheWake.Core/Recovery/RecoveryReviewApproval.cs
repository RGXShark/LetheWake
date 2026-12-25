using System.Globalization;
using System.Security.Cryptography;

namespace LetheWake.Core.Recovery;

/// <summary>Language-neutral codes returned by the server-side recovery approval store.</summary>
public static class RecoveryApprovalCodes
{
    public const string Invalid = "recovery_token_invalid";
    public const string Replayed = "recovery_token_replayed";
    public const string Expired = "recovery_token_expired";
    public const string OperatorMismatch = "recovery_operator_mismatch";
    public const string SessionMismatch = "recovery_session_mismatch";
    public const string TargetMismatch = "recovery_target_mismatch";
    public const string VersionMismatch = "recovery_evidence_or_config_version_conflict";
}

/// <summary>The immutable context a one-shot recovery approval is bound to.</summary>
public sealed record RecoveryApprovalContext(
    string ProjectName,
    string PipelineId,
    string MappingHash,
    string TargetKey,
    string Label,
    string Action,
    string ConfigVersion,
    string EvidenceVersion,
    string OperatorId,
    string? SessionId = null);

public sealed record RecoveryApprovalIssue(
    string Token,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    RecoveryApprovalContext Context);

/// <summary>In-memory server-side record. The token itself is never persisted or written to audit logs.</summary>
public sealed record RecoveryApprovalRecord
{
    public required string Token { get; init; }
    public required RecoveryApprovalContext Context { get; init; }
    public required DateTimeOffset IssuedAtUtc { get; init; }
    public required DateTimeOffset ExpiresAtUtc { get; init; }
    public bool Consumed { get; set; }
}

/// <summary>
/// Server-side, single-use recovery approvals. Tokens are 32 cryptographically random bytes rendered
/// as lowercase hex, expire against the injected clock and are consumed atomically under one lock.
/// The record is deliberately process-local: after a restart an operator must preview again, so a
/// stale client-side token can never be replayed against a new process.
/// </summary>
public sealed class RecoveryApprovalStore
{
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(5);
    public const int DefaultCapacity = 4096;

    private readonly TimeProvider _time;
    private readonly TimeSpan _lifetime;
    private readonly int _capacity;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, RecoveryApprovalRecord> _records = new(StringComparer.Ordinal);

    public RecoveryApprovalStore(TimeProvider? timeProvider = null, TimeSpan? lifetime = null,
        int capacity = DefaultCapacity)
    {
        _time = timeProvider ?? TimeProvider.System;
        _lifetime = lifetime ?? DefaultLifetime;
        if (_lifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), "recovery approval lifetime must be positive");
        }

        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "recovery approval capacity must be positive");
        }

        _capacity = capacity;
    }

    public TimeSpan Lifetime => _lifetime;

    public RecoveryApprovalIssue Issue(RecoveryApprovalContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ValidateContext(context);
        var issuedAt = _time.GetUtcNow();
        var expiresAt = issuedAt + _lifetime;
        lock (_gate)
        {
            PruneExpiredLocked(issuedAt);
            string token;
            do
            {
                token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            } while (_records.ContainsKey(token));

            if (_records.Count >= _capacity)
            {
                EvictOneLocked();
            }

            _records.Add(token, new RecoveryApprovalRecord
            {
                Token = token,
                Context = context,
                IssuedAtUtc = issuedAt,
                ExpiresAtUtc = expiresAt
            });
            return new RecoveryApprovalIssue(token, issuedAt, expiresAt, context);
        }
    }

    /// <summary>Pure read-only validation; never marks a token consumed.</summary>
    public string? Validate(string? token, RecoveryApprovalContext context)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return RecoveryApprovalCodes.Invalid;
        }

        ArgumentNullException.ThrowIfNull(context);
        lock (_gate)
        {
            if (!_records.TryGetValue(token, out var record))
            {
                return RecoveryApprovalCodes.Invalid;
            }

            if (record.Consumed)
            {
                return RecoveryApprovalCodes.Replayed;
            }

            if (_time.GetUtcNow() >= record.ExpiresAtUtc)
            {
                return RecoveryApprovalCodes.Expired;
            }

            return Compare(record.Context, context);
        }
    }

    /// <summary>
    /// Atomic single-use transition. Callers hold the target lock and have already re-read and
    /// verified configuration, mapping, target, label and evidence. A null return means the record
    /// is consumed exactly once; otherwise the reason code explains why nothing was consumed.
    /// </summary>
    public string? TryConsume(string? token, RecoveryApprovalContext context)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return RecoveryApprovalCodes.Invalid;
        }

        ArgumentNullException.ThrowIfNull(context);
        lock (_gate)
        {
            if (!_records.TryGetValue(token, out var record))
            {
                return RecoveryApprovalCodes.Invalid;
            }

            if (record.Consumed)
            {
                return RecoveryApprovalCodes.Replayed;
            }

            if (_time.GetUtcNow() >= record.ExpiresAtUtc)
            {
                return RecoveryApprovalCodes.Expired;
            }

            var mismatch = Compare(record.Context, context);
            if (mismatch is not null)
            {
                return mismatch;
            }

            record.Consumed = true;
            return null;
        }
    }

    private static string? Compare(RecoveryApprovalContext bound, RecoveryApprovalContext actual)
    {
        if (bound.SessionId is not null || actual.SessionId is not null)
        {
            if (!string.Equals(bound.SessionId, actual.SessionId, StringComparison.Ordinal))
            {
                return RecoveryApprovalCodes.SessionMismatch;
            }
        }

        if (!string.Equals(bound.OperatorId, actual.OperatorId, StringComparison.Ordinal))
        {
            return RecoveryApprovalCodes.OperatorMismatch;
        }

        if (!string.Equals(bound.ProjectName, actual.ProjectName, StringComparison.Ordinal) ||
            !string.Equals(bound.PipelineId, actual.PipelineId, StringComparison.Ordinal) ||
            !string.Equals(bound.MappingHash, actual.MappingHash, StringComparison.Ordinal) ||
            !string.Equals(bound.TargetKey, actual.TargetKey, StringComparison.Ordinal) ||
            !string.Equals(bound.Label, actual.Label, StringComparison.Ordinal) ||
            !string.Equals(bound.Action, actual.Action, StringComparison.Ordinal))
        {
            return RecoveryApprovalCodes.TargetMismatch;
        }

        if (!string.Equals(bound.ConfigVersion, actual.ConfigVersion, StringComparison.Ordinal) ||
            !string.Equals(bound.EvidenceVersion, actual.EvidenceVersion, StringComparison.Ordinal))
        {
            return RecoveryApprovalCodes.VersionMismatch;
        }

        return null;
    }

    private static void ValidateContext(RecoveryApprovalContext context)
    {
        static void Required(string value, string name)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException("recovery approval context field is required", name);
            }
        }

        Required(context.ProjectName, nameof(context.ProjectName));
        Required(context.PipelineId, nameof(context.PipelineId));
        Required(context.MappingHash, nameof(context.MappingHash));
        Required(context.TargetKey, nameof(context.TargetKey));
        Required(context.Label, nameof(context.Label));
        Required(context.Action, nameof(context.Action));
        Required(context.ConfigVersion, nameof(context.ConfigVersion));
        Required(context.EvidenceVersion, nameof(context.EvidenceVersion));
        Required(context.OperatorId, nameof(context.OperatorId));
        if (context.SessionId is not null)
        {
            Required(context.SessionId, nameof(context.SessionId));
        }
    }

    private void PruneExpiredLocked(DateTimeOffset now)
    {
        if (_records.Count == 0)
        {
            return;
        }

        // Keep one grace lifetime so a late request still receives the precise expired code.
        var forgetAt = now - _lifetime * 2;
        List<string>? expired = null;
        foreach (var (token, record) in _records)
        {
            if (record.ExpiresAtUtc <= forgetAt)
            {
                expired ??= [];
                expired.Add(token);
            }
        }

        if (expired is not null)
        {
            foreach (var token in expired)
            {
                _records.Remove(token);
            }
        }
    }

    private void EvictOneLocked()
    {
        string? victim = null;
        DateTimeOffset victimIssuedAt = DateTimeOffset.MaxValue;
        var victimWasConsumed = false;
        foreach (var (token, record) in _records)
        {
            if (victim is null ||
                (record.Consumed && !victimWasConsumed) ||
                (record.Consumed == victimWasConsumed && record.IssuedAtUtc < victimIssuedAt))
            {
                victim = token;
                victimWasConsumed = record.Consumed;
                victimIssuedAt = record.IssuedAtUtc;
            }
        }

        if (victim is not null)
        {
            _records.Remove(victim);
        }
    }
}
