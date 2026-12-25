using System.Security.Cryptography;
using System.Text.Json;
using LetheWake.Contracts.Plugins.V1;

namespace LetheWake.Contracts;

/// <summary>
/// Version scope ("stream") of the atomic evidence-commit contract: one logical batch label inside one
/// project/pipeline/mapping/target identity. A version is a monotonically increasing revision of the
/// committed (BatchEvidence observation + TransferBatch local stage) pair for this stream. Different
/// mappings, targets or labels never share a version. Attempt and Digest are evidence attributes inside
/// the stream, not part of this key.
/// </summary>
public sealed record BatchEvidenceStream
{
    public required string ProjectName { get; init; }
    public required string PipelineId { get; init; }
    public required string MappingHash { get; init; }
    public required string TargetKey { get; init; }
    public required string Label { get; init; }

    public static BatchEvidenceStream For(PipelineIdentity identity, string label) => new()
    {
        ProjectName = identity.ProjectName,
        PipelineId = identity.PipelineId,
        MappingHash = identity.MappingHash,
        TargetKey = identity.TargetKey,
        Label = label
    };

    public static BatchEvidenceStream For(BatchEvidence evidence) => new()
    {
        ProjectName = evidence.ProjectName,
        PipelineId = evidence.PipelineId,
        MappingHash = evidence.MappingHash,
        TargetKey = evidence.TargetKey,
        Label = evidence.Label
    };
}

/// <summary>Append-only discriminator for the physical target scope addressed by a <see cref="BatchEvidenceTarget"/>.</summary>
public enum BatchEvidenceTargetScopeKind
{
    /// <summary>A database namespace: the built-in Doris sink or a plugin connection with an explicit
    /// "Database" option. <see cref="BatchEvidenceTarget.TargetDatabase"/> is always non-blank.</summary>
    Database = 0,
    /// <summary>A plugin's own native target scope (its connection has no "Database" option). There is no
    /// database name, so <see cref="BatchEvidenceTarget.TargetDatabase"/> is exactly empty and must never be
    /// fabricated. <see cref="BatchEvidenceTarget.TargetScope"/> names the credential-free option scope.</summary>
    PluginNative = 1
}

/// <summary>
/// The trusted expected physical target of one pipeline, derived from the compiled plan/config and never from
/// the observation being checked. <see cref="PipelineIdentity.TargetKey"/> identifies the target while the
/// instance/database/table triple names the actual destination. <see cref="PipelineIdentity.TableName"/> is the
/// pipeline's logical name and is never a physical target table. Database targets (the default) name a database
/// namespace; plugin-native targets name the plugin's own scope without a fabricated database.
/// </summary>
public sealed record BatchEvidenceTarget
{
    private const string BuiltInDorisProviderId = "lethewake.doris";

    public required string TargetKey { get; init; }
    public required string TargetInstance { get; init; }
    public required string TargetDatabase { get; init; }
    public required string TargetTable { get; init; }
    public int FormatVersion { get; init; } = 1;
    /// <summary>Which scope kind <see cref="TargetScope"/> and <see cref="TargetDatabase"/> describe. The
    /// backward-compatible default is <see cref="BatchEvidenceTargetScopeKind.Database"/>.</summary>
    public BatchEvidenceTargetScopeKind TargetScopeKind { get; init; } = BatchEvidenceTargetScopeKind.Database;
    /// <summary>Plugin-native scope of the target (credential-free canonical option hash), or null for database
    /// targets. Must be non-blank for <see cref="BatchEvidenceTargetScopeKind.PluginNative"/> and blank for
    /// <see cref="BatchEvidenceTargetScopeKind.Database"/>.</summary>
    public string? TargetScope { get; init; }

    /// <summary>
    /// Builds the expected physical target from trusted configuration only (never from a <see cref="BatchEvidence"/>).
    /// The identity must belong to the same pipeline and the same physical target as (<paramref name="config"/>,
    /// <paramref name="table"/>): the project name, logical table name and effective pipeline id must match exactly,
    /// and the identity's target key must equal the one recomputed here with the plan's algorithm. Any mismatch
    /// throws <see cref="ArgumentException"/>.
    /// </summary>
    /// <remarks>
    /// For the built-in Doris sink the instance is the configured cluster id, or the trimmed query host when no
    /// cluster id is set; the database is <see cref="DorisSinkConfig.Database"/> and the table is the physical
    /// <see cref="TableSyncConfig.TargetTable"/>. A named non-Doris sink connection uses its instance id and its
    /// "Database" option when present. A named non-Doris connection without that option is a plugin-native target:
    /// its database is exactly empty (never fabricated) and its scope is a SHA-256 hash of the provider, instance
    /// and recursively canonical credential-free options. Missing fields stay blank and are rejected by
    /// <see cref="BatchEvidenceCommitRules.ValidateCommit"/>.
    /// </remarks>
    public static BatchEvidenceTarget FromConfig(PipelineIdentity identity, LetheWakeConfig config, TableSyncConfig table)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(table);

        if (string.IsNullOrWhiteSpace(config.ProjectName) ||
            !string.Equals(identity.ProjectName, config.ProjectName, StringComparison.Ordinal))
        {
            throw new ArgumentException("project_name_mismatch", nameof(identity));
        }

        if (string.IsNullOrWhiteSpace(table.Name) ||
            !string.Equals(identity.TableName, table.Name, StringComparison.Ordinal))
        {
            throw new ArgumentException("table_name_mismatch", nameof(identity));
        }

        var expectedPipelineId = string.IsNullOrWhiteSpace(table.PipelineId) ? table.Name : table.PipelineId.Trim();
        if (!string.Equals(identity.PipelineId, expectedPipelineId, StringComparison.Ordinal))
        {
            throw new ArgumentException("pipeline_id_mismatch", nameof(identity));
        }

        if (string.IsNullOrWhiteSpace(identity.TargetKey) || string.IsNullOrWhiteSpace(table.TargetTable))
        {
            throw new ArgumentException("target_key_or_table_missing", nameof(identity));
        }

        if (!string.IsNullOrWhiteSpace(table.TargetName))
        {
            if (!config.Connections.TryGetValue(table.TargetName, out var connection))
            {
                throw new ArgumentException($"target_missing: {table.TargetName}");
            }

            if (!string.Equals(connection.ProviderId, BuiltInDorisProviderId, StringComparison.Ordinal))
            {
                return FromPluginConnection(identity, config, table, connection);
            }
        }

        var cluster = string.IsNullOrWhiteSpace(config.Doris.ClusterId)
            ? $"{config.Doris.QueryHost.Trim().ToLowerInvariant()}:{config.Doris.QueryPort}"
            : config.Doris.ClusterId.Trim();
        RequireTargetKey(identity, Hash(new
        {
            cluster,
            db = config.Doris.Database.ToUpperInvariant(),
            table = table.TargetTable.ToUpperInvariant()
        }));

        return new BatchEvidenceTarget
        {
            TargetKey = identity.TargetKey,
            TargetInstance = string.IsNullOrWhiteSpace(config.Doris.ClusterId)
                ? config.Doris.QueryHost.Trim()
                : config.Doris.ClusterId.Trim(),
            TargetDatabase = config.Doris.Database,
            TargetTable = table.TargetTable,
            TargetScopeKind = BatchEvidenceTargetScopeKind.Database,
            TargetScope = null
        };
    }

    private static BatchEvidenceTarget FromPluginConnection(PipelineIdentity identity, LetheWakeConfig config,
        TableSyncConfig table, PluginConnection connection)
    {
        if (TryReadConnectionDatabase(connection.Options, out var database))
        {
            if (string.IsNullOrWhiteSpace(database))
            {
                // A configured-but-blank database is a broken database target, never a file/native plugin.
                throw new ArgumentException("target_database_invalid", nameof(config));
            }

            RequireTargetKey(identity, Hash(new
            {
                cluster = connection.InstanceId,
                db = database.ToUpperInvariant(),
                table = table.TargetTable.ToUpperInvariant()
            }));

            return new BatchEvidenceTarget
            {
                TargetKey = identity.TargetKey,
                TargetInstance = connection.InstanceId,
                TargetDatabase = database,
                TargetTable = table.TargetTable,
                TargetScopeKind = BatchEvidenceTargetScopeKind.Database,
                TargetScope = null
            };
        }

        if (string.IsNullOrWhiteSpace(connection.ProviderId) || string.IsNullOrWhiteSpace(connection.InstanceId))
        {
            throw new ArgumentException("plugin_native_identity_invalid", nameof(config));
        }

        RequireTargetKey(identity, Hash(new
        {
            cluster = connection.InstanceId,
            table = table.TargetTable.ToUpperInvariant()
        }));

        return new BatchEvidenceTarget
        {
            TargetKey = identity.TargetKey,
            TargetInstance = connection.InstanceId,
            TargetDatabase = string.Empty,
            TargetTable = table.TargetTable,
            TargetScopeKind = BatchEvidenceTargetScopeKind.PluginNative,
            TargetScope = ComputePluginNativeScope(connection)
        };
    }

    private static void RequireTargetKey(PipelineIdentity identity, string expectedTargetKey)
    {
        if (!string.Equals(identity.TargetKey, expectedTargetKey, StringComparison.Ordinal))
        {
            throw new ArgumentException("target_key_mismatch", nameof(identity));
        }
    }

    /// <summary>
    /// Credential-free scope of a plugin-native target. Mirrors the plan's connection canonicalization: object
    /// properties are sorted with <see cref="StringComparer.Ordinal"/>, credential reference fields are dropped
    /// (case-insensitive) at every depth, arrays recurse and null/undefined become JSON null.
    /// </summary>
    private static string ComputePluginNativeScope(PluginConnection connection)
    {
        var canonical = Canonical(connection.Options);
        var hash = Hash(new { provider = connection.ProviderId, instance = connection.InstanceId, options = canonical });
        return $"plugin:{connection.ProviderId}:{hash}";
    }

    private static object? Canonical(JsonElement node) => node.ValueKind switch
    {
        JsonValueKind.Object => node.EnumerateObject()
            .Where(p => !IsCredentialReference(p.Name))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(p => p.Name, p => Canonical(p.Value), StringComparer.Ordinal),
        JsonValueKind.Array => node.EnumerateArray().Select(Canonical).ToArray(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => node
    };

    private static bool IsCredentialReference(string name) =>
        name.Equals("PasswordEnv", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("TokenEnv", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("ApiKeyEnv", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("SecretEnv", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("CredentialEnv", StringComparison.OrdinalIgnoreCase);

    private static bool TryReadConnectionDatabase(JsonElement options, out string? database)
    {
        database = null;
        if (options.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var property in options.EnumerateObject())
        {
            if (!property.Name.Equals("Database", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            database = property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString()
                : null;
            return true;
        }

        return false;
    }

    private static string Hash<T>(T value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}

/// <summary>
/// One atomic commit request: identity, the local batch row, the new observation, the optimistic
/// expected stream version and an idempotency key. A commit that changes the recovery stage and appends
/// an observation MUST be persisted in ONE transaction by <see cref="IBatchEvidenceCommitter.CommitAsync"/>.
/// Calling <see cref="IBatchEvidenceStore.AppendAsync"/> and the old IRecoveryStore separately is not
/// an atomic substitute and cannot be used to complete a state transition.
/// </summary>
public sealed record BatchEvidenceCommit
{
    /// <summary>Project/pipeline/mapping/target identity. Every field must agree with <see cref="Evidence"/>.</summary>
    public required PipelineIdentity Identity { get; init; }
    /// <summary>The local batch row including its new <see cref="TransferBatch.Stage"/>; Label/Digest/range must match Evidence.</summary>
    public required TransferBatch Batch { get; init; }
    /// <summary>The observation appended by this commit.</summary>
    public required BatchEvidence Evidence { get; init; }
    /// <summary>The trusted expected physical target, built from plan/config by <see cref="BatchEvidenceTarget.FromConfig"/>.
    /// It is never inferred from <see cref="Evidence"/>; all four target fields must exactly match the evidence and
    /// its TargetKey must equal <see cref="Identity"/>'s TargetKey.</summary>
    public required BatchEvidenceTarget ExpectedTarget { get; init; }
    /// <summary>The stream version this commit expects to replace. 0 is valid only for the first versioned write.</summary>
    public long ExpectedVersion { get; init; }
    /// <summary>Caller-stable key for this logical commit, unique within its stream. Replaying the same key with the
    /// same content returns the original result (Duplicate) without another transition.</summary>
    public required string IdempotencyKey { get; init; }
    public int FormatVersion { get; init; } = 1;
}

/// <summary>Outcome of one commit attempt. Values are append-only.</summary>
public enum BatchEvidenceCommitOutcome
{
    /// <summary>Both the observation append and the batch stage write were applied atomically; Version is the new version.</summary>
    Applied = 0,
    /// <summary>Same idempotency key and same content as a previously applied commit: no new write; Version is the
    /// version recorded when the original commit was applied. That version is not guaranteed to be the stream's
    /// current latest version, so after Duplicate the caller must re-read ReadStateAsync and adjudicate again.</summary>
    Duplicate = 1,
    /// <summary>Stale ExpectedVersion or same key with different content: nothing changed; ConflictCode explains.</summary>
    Conflict = 2,
    /// <summary>No atomic commit capability (or capability unavailable): no transition; stop automatic action / manual review.</summary>
    Unavailable = 3
}

/// <summary>Machine-readable ConflictCode values returned by the atomic commit contract.</summary>
public static class BatchEvidenceCommitCodes
{
    public const string VersionConflict = "evidence_version_conflict";
    public const string IdempotencyConflict = "evidence_idempotency_conflict";
    public const string IdentityMismatch = "evidence_commit_identity_mismatch";
    public const string FormatUnsupported = "evidence_commit_format_unsupported";
    public const string Invalid = "evidence_commit_invalid";
    public const string Unavailable = "evidence_commit_unavailable";
    /// <summary>The bound recovery decision is stale or does not belong to the expected stream, state or action.</summary>
    public const string DecisionStaleOrMismatched = "evidence_decision_stale_or_mismatched";
    /// <summary>Unversioned legacy observations exist for the stream and must be verified before any decision.</summary>
    public const string LegacyEvidenceUnverified = "evidence_legacy_unverified";
}

/// <summary>
/// Result of <see cref="IBatchEvidenceCommitter.CommitAsync"/>; always carries the authoritative stream
/// version the caller can use for the next optimistic ExpectedVersion and for RecoveryDecision.EvidenceVersion.
/// </summary>
public sealed record BatchEvidenceCommitResult
{
    public required BatchEvidenceCommitOutcome Outcome { get; init; }
    /// <summary>Applied: the new version. Duplicate: the version at which the original commit was applied; it is
    /// not guaranteed to be the stream's current latest version, and the caller must re-read
    /// <see cref="IBatchEvidenceCommitter.ReadStateAsync"/> and adjudicate again after Duplicate.
    /// Conflict/Unavailable: the currently known version, or 0 when the stream has no versioned commit.</summary>
    public long Version { get; init; }
    public string? ConflictCode { get; init; }
    public int FormatVersion { get; init; } = 1;
}

/// <summary>The last atomically committed state of one stream, read back for verification.</summary>
public sealed record BatchEvidenceCommittedState
{
    public required BatchEvidenceStream Stream { get; init; }
    public required long Version { get; init; }
    public required BatchEvidence Evidence { get; init; }
    public required TransferBatch Batch { get; init; }
    public required DateTimeOffset CommittedAtUtc { get; init; }
    public int FormatVersion { get; init; } = 1;
}

/// <summary>
/// Typed filter for turning stored observations into evidence. Project/pipeline/mapping/target/full label are
/// required so one stream can never be mixed with another mapping, target or label; Attempt and Digest narrow
/// the result further. A query never merges records: all exact matches are returned in append order and the
/// caller must treat contradicting observations as conflict. C is the ONLY component allowed to use this query
/// (or any other evidence read) as current recovery input; <see cref="IBatchEvidenceStore.ListByLabelAsync"/>
/// is a history view only and must not be used for recovery decisions.
/// </summary>
public sealed record BatchEvidenceQuery
{
    public required string ProjectName { get; init; }
    public required string PipelineId { get; init; }
    public required string MappingHash { get; init; }
    public required string TargetKey { get; init; }
    public required string Label { get; init; }
    /// <summary>Optional attempt filter; null means all attempts of the label in this stream.</summary>
    public int? Attempt { get; init; }
    /// <summary>Optional full-digest filter; null means all digests of the label in this stream.</summary>
    public string? Digest { get; init; }

    public BatchEvidenceQuery ForAttempt(int attempt) => this with { Attempt = attempt };
    public BatchEvidenceQuery ForDigest(string digest) => this with { Digest = digest };
}

/// <summary>Pure exact-match implementation of <see cref="BatchEvidenceQuery"/>; it never merges or discards conflicts.</summary>
public static class BatchEvidenceQueryMatcher
{
    public static bool Matches(BatchEvidenceQuery query, BatchEvidence evidence) =>
        string.Equals(query.ProjectName, evidence.ProjectName, StringComparison.Ordinal) &&
        string.Equals(query.PipelineId, evidence.PipelineId, StringComparison.Ordinal) &&
        string.Equals(query.MappingHash, evidence.MappingHash, StringComparison.Ordinal) &&
        string.Equals(query.TargetKey, evidence.TargetKey, StringComparison.Ordinal) &&
        string.Equals(query.Label, evidence.Label, StringComparison.Ordinal) &&
        (query.Attempt is null || query.Attempt == evidence.Attempt) &&
        (query.Digest is null || string.Equals(query.Digest, evidence.Digest, StringComparison.Ordinal));

    public static IReadOnlyList<BatchEvidence> Apply(BatchEvidenceQuery query, IEnumerable<BatchEvidence> evidence) =>
        evidence.Where(e => Matches(query, e)).ToArray();
}

/// <summary>
/// Optional atomic evidence-commit capability (owned by I; SQLite implementation by A in W1). A store that
/// does not implement it must be treated as incapable: do not emulate the commit with a separate
/// <see cref="IBatchEvidenceStore.AppendAsync"/> plus IRecoveryStore write, do not automatically change the
/// stage, and stop for manual review. The old IRecoveryStore and plugin contracts are not changed.
/// </summary>
public interface IBatchEvidenceCommitter
{
    /// <summary>
    /// Atomically validates and applies one commit. On success both the observation and the batch stage are
    /// durable and Version is incremented by one. Idempotency is checked before ExpectedVersion, so replaying
    /// the exact same commit (same key and content, including the original ExpectedVersion) returns Duplicate
    /// with the original version even after the stream has moved on. A same-key commit with different content
    /// is a Conflict and changes nothing. Two commits racing on the same ExpectedVersion: exactly one is Applied;
    /// the other is Conflict with evidence_version_conflict and must re-read state before adjudicating.
    /// </summary>
    Task<BatchEvidenceCommitResult> CommitAsync(BatchEvidenceCommit commit, CancellationToken ct);

    /// <summary>Reads the last atomically committed (versioned) state for a stream. Returns null when the stream
    /// has no versioned commit (including when only legacy AppendAsync observations exist). This is the only
    /// version read-back a RecoveryDecision.EvidenceVersion / confirmation token may bind.</summary>
    Task<BatchEvidenceCommittedState?> ReadStateAsync(BatchEvidenceStream stream, CancellationToken ct);

    /// <summary>Typed recovery-input query (see <see cref="BatchEvidenceQuery"/>). Returns exact matches in append
    /// order without merging conflicts. It returns ONLY observations written by versioned atomic commits and
    /// NEVER includes unversioned <see cref="IBatchEvidenceStore.AppendAsync"/> records; use
    /// <see cref="QueryUnversionedLegacyAsync"/> to read those legacy observations. C is the sole user for
    /// recovery decisions.</summary>
    Task<IReadOnlyList<BatchEvidence>> QueryAsync(BatchEvidenceQuery query, CancellationToken ct);

    /// <summary>Returns the unversioned legacy observations (written by <see cref="IBatchEvidenceStore.AppendAsync"/>)
    /// that exactly match the query, in append order. They are not part of the versioned state, never make
    /// <see cref="ReadStateAsync"/> non-null and never supply a version. When the result is non-empty the caller
    /// must verify the legacy evidence (see <see cref="BatchEvidenceCommitRules.RequiresLegacyVerification"/>)
    /// instead of treating the stream as a clean first write.</summary>
    Task<IReadOnlyList<BatchEvidence>> QueryUnversionedLegacyAsync(BatchEvidenceQuery query, CancellationToken ct);
}

/// <summary>Small pure helpers that keep the versioning contract unambiguous for C.</summary>
public static class BatchEvidenceCommitRules
{
    /// <summary>
    /// True only when the trusted expected target is fully populated for its scope kind. A database target (the
    /// default) needs a non-blank <see cref="BatchEvidenceTarget.TargetDatabase"/> and no plugin scope. A
    /// plugin-native target needs an exactly empty database (never a fabricated name, not even whitespace) and a
    /// non-blank <see cref="BatchEvidenceTarget.TargetScope"/>. An undefined scope kind is never valid.
    /// </summary>
    public static bool IsExpectedTargetValid(BatchEvidenceTarget target)
    {
        if (target is null || !Enum.IsDefined(target.TargetScopeKind))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(target.TargetKey) ||
            string.IsNullOrWhiteSpace(target.TargetInstance) ||
            string.IsNullOrWhiteSpace(target.TargetTable))
        {
            return false;
        }

        return target.TargetScopeKind switch
        {
            BatchEvidenceTargetScopeKind.Database =>
                !string.IsNullOrWhiteSpace(target.TargetDatabase) && string.IsNullOrWhiteSpace(target.TargetScope),
            BatchEvidenceTargetScopeKind.PluginNative =>
                target.TargetDatabase is { Length: 0 } && !string.IsNullOrWhiteSpace(target.TargetScope),
            _ => false
        };
    }

    /// <summary>
    /// True only when the expected target is fully populated for its scope kind and the identity and observation
    /// agree on the same physical target. <see cref="PipelineIdentity.TableName"/> is a pipeline's logical name and
    /// is deliberately never compared with <see cref="BatchEvidence.TargetTable"/>. Database targets require a
    /// non-blank database; plugin-native targets require an exactly empty database.
    /// </summary>
    public static bool MatchesExpectedTarget(BatchEvidenceTarget? expectedTarget, PipelineIdentity? identity, BatchEvidence? evidence)
    {
        if (expectedTarget is null || identity is null || evidence is null)
        {
            return false;
        }

        if (!IsExpectedTargetValid(expectedTarget) ||
            string.IsNullOrWhiteSpace(identity.TargetKey) ||
            string.IsNullOrWhiteSpace(evidence.TargetKey) ||
            string.IsNullOrWhiteSpace(evidence.TargetInstance) ||
            evidence.TargetDatabase is null ||
            string.IsNullOrWhiteSpace(evidence.TargetTable))
        {
            return false;
        }

        if (!MatchesScope(expectedTarget.TargetScopeKind, evidence.TargetDatabase))
        {
            return false;
        }

        return string.Equals(expectedTarget.TargetKey, identity.TargetKey, StringComparison.Ordinal) &&
               string.Equals(evidence.TargetKey, expectedTarget.TargetKey, StringComparison.Ordinal) &&
               string.Equals(evidence.TargetInstance, expectedTarget.TargetInstance, StringComparison.Ordinal) &&
               string.Equals(evidence.TargetDatabase, expectedTarget.TargetDatabase, StringComparison.Ordinal) &&
               string.Equals(evidence.TargetTable, expectedTarget.TargetTable, StringComparison.Ordinal);
    }

    /// <summary>
    /// The single validation entry point for <see cref="BatchEvidenceCommit"/>: returns null when the commit is
    /// valid, otherwise one of <see cref="BatchEvidenceCommitCodes"/> (Invalid, FormatUnsupported or
    /// IdentityMismatch). It never changes state.
    /// </summary>
    public static string? ValidateCommit(BatchEvidenceCommit? commit)
    {
        if (commit is null || commit.Identity is null || commit.Batch is null || commit.Evidence is null ||
            commit.ExpectedTarget is null)
        {
            return BatchEvidenceCommitCodes.Invalid;
        }

        if (commit.FormatVersion != 1 || commit.Batch.FormatVersion != 1 || commit.Evidence.FormatVersion != 1 ||
            commit.ExpectedTarget.FormatVersion != 1)
        {
            return BatchEvidenceCommitCodes.FormatUnsupported;
        }

        if (string.IsNullOrWhiteSpace(commit.IdempotencyKey) || commit.ExpectedVersion < 0 ||
            !IsExpectedTargetValid(commit.ExpectedTarget) ||
            string.IsNullOrWhiteSpace(commit.Evidence.Label) || string.IsNullOrWhiteSpace(commit.Evidence.Digest) ||
            commit.Evidence.Range is null)
        {
            return BatchEvidenceCommitCodes.Invalid;
        }

        if (!MatchesExpectedTarget(commit.ExpectedTarget, commit.Identity, commit.Evidence))
        {
            return BatchEvidenceCommitCodes.IdentityMismatch;
        }

        var range = commit.Evidence.Range;
        if (!string.Equals(commit.Identity.ProjectName, commit.Evidence.ProjectName, StringComparison.Ordinal) ||
            !string.Equals(commit.Identity.PipelineId, commit.Evidence.PipelineId, StringComparison.Ordinal) ||
            !string.Equals(commit.Identity.MappingHash, commit.Evidence.MappingHash, StringComparison.Ordinal) ||
            !string.Equals(commit.Identity.TargetKey, commit.Evidence.TargetKey, StringComparison.Ordinal) ||
            !string.Equals(commit.Evidence.Label, commit.Batch.Label, StringComparison.Ordinal) ||
            !string.Equals(commit.Evidence.Digest, commit.Batch.Digest, StringComparison.Ordinal) ||
            !string.Equals(range.Split, commit.Batch.Split, StringComparison.Ordinal) ||
            range.Ordinal != commit.Batch.Ordinal ||
            range.ExpectedRows != commit.Batch.ExpectedRows ||
            range.SourceRowEnd != commit.Batch.SourceRowEnd ||
            !string.Equals(range.Through, commit.Batch.Through, StringComparison.Ordinal) ||
            range.Boundary != commit.Batch.Boundary ||
            !string.Equals(range.TemporaryPartition, commit.Batch.TemporaryPartition, StringComparison.Ordinal))
        {
            return BatchEvidenceCommitCodes.IdentityMismatch;
        }

        return null;
    }

    /// <summary>Creates the stable, replay-safe idempotency key of one logical observation.</summary>
    public static string CreateObservationIdempotencyKey(string label, int attempt, string observationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(observationId);
        ArgumentOutOfRangeException.ThrowIfNegative(attempt);
        return $"obs:{label}:{attempt}:{observationId}";
    }

    /// <summary>True when unversioned legacy observations exist for the stream and must be verified before
    /// a versioned commit may be treated as a clean first write.</summary>
    public static bool RequiresLegacyVerification(IReadOnlyList<BatchEvidence>? unversionedLegacy) =>
        unversionedLegacy is { Count: > 0 };

    /// <summary>True only when the bound decision belongs to the current committed state. Source stream,
    /// version and permitted action are checked by <see cref="RecoveryDecisionBindingRules"/>.</summary>
    public static bool IsDecisionCurrent(BoundRecoveryDecision? boundDecision, BatchEvidenceCommittedState? state) =>
        RecoveryDecisionBindingRules.IsBoundDecisionCurrent(boundDecision, state);

    /// <summary>True only when the bound decision belongs to the expected stream, current state and required action.
    /// A null or mismatched decision, stream or state is never authorized.</summary>
    public static bool IsDecisionAuthorized(BoundRecoveryDecision? boundDecision, BatchEvidenceStream? expectedStream,
        BatchEvidenceCommittedState? state, RecoveryNextAction requiredAction) =>
        RecoveryDecisionBindingRules.IsBoundDecisionAuthorized(boundDecision, expectedStream, state, requiredAction);

    /// <summary>The conservative result to use when no <see cref="IBatchEvidenceCommitter"/> is available.
    /// It never changes state and is not permission for the two-step fallback.</summary>
    public static BatchEvidenceCommitResult Unavailable(long knownVersion = 0) => new()
    {
        Outcome = BatchEvidenceCommitOutcome.Unavailable,
        Version = knownVersion,
        ConflictCode = BatchEvidenceCommitCodes.Unavailable
    };

    private static bool MatchesScope(BatchEvidenceTargetScopeKind kind, string database) => kind switch
    {
        BatchEvidenceTargetScopeKind.Database => !string.IsNullOrWhiteSpace(database),
        BatchEvidenceTargetScopeKind.PluginNative => database.Length == 0,
        _ => false
    };
}
