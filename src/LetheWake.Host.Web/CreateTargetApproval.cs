using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LetheWake.Contracts;
using LetheWake.Core.Planning;

namespace LetheWake.Host.Web;

/// <summary>Language-neutral codes returned by the create-target approval store.</summary>
internal static class CreateTargetApprovalCodes
{
    public const string Invalid = "creation_token_invalid";
    public const string Replayed = "creation_token_replayed";
    public const string Expired = "creation_token_expired";
    public const string TargetMismatch = "creation_target_mismatch";
    public const string ConfigChanged = "config_version_conflict";
}

/// <summary>
/// The complete identity, target, configuration and DDL context that one creation approval was
/// issued for. A token is bound to every field so it cannot be re-pointed at another table,
/// mapping, physical target, configuration version or generated DDL.
/// </summary>
internal sealed record CreateTargetApprovalContext(
    string ProjectName,
    string TableName,
    string PipelineId,
    string MappingHash,
    string TargetKey,
    string TargetTable,
    string ConfigVersion,
    string DdlSha256);

internal sealed record CreateTargetApprovalIssue(string Token, DateTimeOffset ExpiresAtUtc);

internal sealed record CreateTargetApprovalRecord
{
    public required string Token { get; init; }
    public required string ProjectName { get; init; }
    public required string TableName { get; init; }
    public required string PipelineId { get; init; }
    public required string MappingHash { get; init; }
    public required string TargetKey { get; init; }
    public required string TargetTable { get; init; }
    public required string ConfigVersion { get; init; }
    public required string DdlSha256 { get; init; }
    public required DateTimeOffset IssuedAtUtc { get; init; }
    public required DateTimeOffset ExpiresAtUtc { get; init; }

    /// <summary>True once the single atomic consumption happened, even if the DDL call then failed.</summary>
    public bool Consumed { get; set; }
}

internal static class CreateTargetApproval
{
    public static string DdlSha256(string ddl) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ddl)));

    public static string FormatExpiry(DateTimeOffset expiresAtUtc) =>
        expiresAtUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    public static CreateTargetApprovalContext Context(
        string projectName, TableSyncConfig table, TablePlan plan, string configVersion, string ddl)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(ddl);
        return new CreateTargetApprovalContext(
            projectName,
            table.Name,
            plan.PipelineId,
            plan.MappingHash,
            plan.TargetKey,
            table.TargetTable,
            configVersion,
            DdlSha256(ddl));
    }
}

/// <summary>
/// Server-side creation approvals. A token is unpredictable (32 cryptographic random bytes,
/// lowercase hex), expires against the injected <see cref="TimeProvider"/> and can be consumed
/// exactly once. Records are kept in memory only and are bounded by capacity and by the lifetime.
/// </summary>
internal sealed class CreateTargetApprovalStore
{
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(5);
    public const int DefaultCapacity = 4096;

    private readonly TimeProvider _time;
    private readonly TimeSpan _lifetime;
    private readonly int _capacity;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CreateTargetApprovalRecord> _records = new(StringComparer.Ordinal);

    public CreateTargetApprovalStore(TimeProvider? timeProvider = null, TimeSpan? lifetime = null,
        int capacity = DefaultCapacity)
    {
        _time = timeProvider ?? TimeProvider.System;
        _lifetime = lifetime ?? DefaultLifetime;
        if (_lifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), "creation token lifetime must be positive");
        }

        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "creation token capacity must be positive");
        }

        _capacity = capacity;
    }

    public CreateTargetApprovalIssue Issue(CreateTargetApprovalContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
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

            _records.Add(token, new CreateTargetApprovalRecord
            {
                Token = token,
                ProjectName = context.ProjectName,
                TableName = context.TableName,
                PipelineId = context.PipelineId,
                MappingHash = context.MappingHash,
                TargetKey = context.TargetKey,
                TargetTable = context.TargetTable,
                ConfigVersion = context.ConfigVersion,
                DdlSha256 = context.DdlSha256,
                IssuedAtUtc = issuedAt,
                ExpiresAtUtc = expiresAt
            });
            return new CreateTargetApprovalIssue(token, expiresAt);
        }
    }

    /// <summary>
    /// Read-only validation, called while the target lock is held and before any mutation.
    /// It never consumes the record; <see cref="TryConsume"/> is the single atomic transition.
    /// </summary>
    public string? Validate(string? token, CreateTargetApprovalContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(token))
        {
            return CreateTargetApprovalCodes.Invalid;
        }

        lock (_gate)
        {
            if (!_records.TryGetValue(token, out var record))
            {
                return CreateTargetApprovalCodes.Invalid;
            }

            if (record.Consumed)
            {
                return CreateTargetApprovalCodes.Replayed;
            }

            if (_time.GetUtcNow() >= record.ExpiresAtUtc)
            {
                return CreateTargetApprovalCodes.Expired;
            }

            if (!string.Equals(record.ProjectName, context.ProjectName, StringComparison.Ordinal) ||
                !string.Equals(record.TableName, context.TableName, StringComparison.Ordinal) ||
                !string.Equals(record.PipelineId, context.PipelineId, StringComparison.Ordinal) ||
                !string.Equals(record.MappingHash, context.MappingHash, StringComparison.Ordinal) ||
                !string.Equals(record.TargetKey, context.TargetKey, StringComparison.Ordinal) ||
                !string.Equals(record.TargetTable, context.TargetTable, StringComparison.Ordinal))
            {
                return CreateTargetApprovalCodes.TargetMismatch;
            }

            if (!string.Equals(record.ConfigVersion, context.ConfigVersion, StringComparison.Ordinal) ||
                !string.Equals(record.DdlSha256, context.DdlSha256, StringComparison.Ordinal))
            {
                return CreateTargetApprovalCodes.ConfigChanged;
            }

            return null;
        }
    }

    /// <summary>
    /// Atomically mark a validated approval as consumed. The caller must invoke this immediately
    /// before the only mutating DDL call so a concurrent double click, a replay or an ambiguous
    /// failure can never trigger a second create with the same approval.
    /// </summary>
    public bool TryConsume(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        lock (_gate)
        {
            if (!_records.TryGetValue(token, out var record) || record.Consumed)
            {
                return false;
            }

            if (_time.GetUtcNow() >= record.ExpiresAtUtc)
            {
                return false;
            }

            record.Consumed = true;
            return true;
        }
    }

    private void PruneExpiredLocked(DateTimeOffset now)
    {
        if (_records.Count == 0)
        {
            return;
        }

        // Keep an expired record for one grace lifetime so a late request still receives the
        // precise creation_token_expired code (and a consumed record still reports replay); the
        // hard capacity bound remains the guarantee against unbounded growth.
        var forgetAt = _lifetime;
        List<string>? expired = null;
        foreach (var (token, record) in _records)
        {
            if (now >= record.ExpiresAtUtc + forgetAt)
            {
                expired ??= new List<string>();
                expired.Add(token);
            }
        }

        if (expired is null)
        {
            return;
        }

        foreach (var token in expired)
        {
            _records.Remove(token);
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
