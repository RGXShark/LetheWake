using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using LetheWake.Contracts;
using LetheWake.Core.Translation;
using Microsoft.Data.Sqlite;

namespace LetheWake.Storage.Sqlite;

/// <summary>
/// W1-02 (A): SQLite implementation of the append-only evidence store and the versioned atomic commit.
/// The whole commit (validation, idempotency lookup, ExpectedVersion comparison, observation append,
/// local batch-stage write, stream version and idempotency record) runs inside ONE
/// <c>BEGIN IMMEDIATE</c> transaction held under the store's local write gate. Nothing in that
/// transaction awaits a network call or an external lock. A rejected commit therefore rolls back
/// without changing any table, and an unconsumed idempotency key stays reusable by a correct commit.
/// </summary>
public sealed partial class SqliteStateStore : IBatchEvidenceStore, IBatchEvidenceCommitter
{
    private static readonly JsonSerializerOptions s_commitHashOptions = CreateCommitHashOptions();

    // ----- IBatchEvidenceStore: legacy, append-only and UNVERSIONED -------------------------------

    public Task AppendAsync(BatchEvidence evidence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        return WithWriteGateAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            await using var conn = await OpenConnectionAsync(ct);
            using var tx = conn.BeginTransaction(deferred: false);

            await using (var cmd = new SqliteCommand(SqliteSqlWriter.EvidenceInsertLegacy, conn, tx))
            {
                AddParameter(cmd, "$project", evidence.ProjectName);
                AddParameter(cmd, "$pipeline", evidence.PipelineId);
                AddParameter(cmd, "$mapping", evidence.MappingHash);
                AddParameter(cmd, "$target", evidence.TargetKey);
                AddParameter(cmd, "$label", evidence.Label);
                cmd.Parameters.AddWithValue("$attempt", evidence.Attempt);
                AddParameter(cmd, "$digest", evidence.Digest);
                AddParameter(cmd, "$evidence", JsonSerializer.Serialize(evidence));
                AddParameter(cmd, "$appended", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                await cmd.ExecuteNonQueryAsync(ct);
            }

            ct.ThrowIfCancellationRequested();
            tx.Commit();
        }, ct);
    }

    public async Task<IReadOnlyList<BatchEvidence>> ListByLabelAsync(
        string projectName, string pipelineId, string label, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = new SqliteCommand(SqliteSqlWriter.EvidenceByLabel, conn);
        AddParameter(cmd, "$project", projectName);
        AddParameter(cmd, "$pipeline", pipelineId);
        AddParameter(cmd, "$label", label);
        return await ReadEvidenceAsync(cmd, ct);
    }

    public async Task<IReadOnlyList<BatchEvidence>> ListByPipelineAsync(
        string projectName, string pipelineId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = new SqliteCommand(SqliteSqlWriter.EvidenceByPipeline, conn);
        AddParameter(cmd, "$project", projectName);
        AddParameter(cmd, "$pipeline", pipelineId);
        return await ReadEvidenceAsync(cmd, ct);
    }

    // ----- IBatchEvidenceCommitter: versioned, atomic commit --------------------------------------

    public async Task<BatchEvidenceCommitResult> CommitAsync(BatchEvidenceCommit commit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await _writeGate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            await using var conn = await OpenConnectionAsync(ct);
            using var tx = conn.BeginTransaction(deferred: false);

            // 1. The single validation entry point. Purely in-memory, no state touched.
            var invalid = BatchEvidenceCommitRules.ValidateCommit(commit);
            if (invalid is not null)
            {
                var knownForInvalid = await TryReadVersionAsync(conn, tx, commit, ct);
                return ConflictResult(invalid, knownForInvalid);
            }

            var stream = BatchEvidenceStream.For(commit.Identity, commit.Evidence.Label);
            var current = await ReadVersionAsync(conn, tx, stream, ct);

            // 2. Idempotency is checked BEFORE ExpectedVersion: a verbatim replay returns the original
            //    version even after the stream moved on; the same key with different content conflicts.
            var contentHash = ComputeCommitHash(commit);
            var prior = await ReadIdempotencyAsync(conn, tx, stream, commit.IdempotencyKey, ct);
            if (prior is not null)
            {
                return string.Equals(prior.Value.ContentHash, contentHash, StringComparison.Ordinal)
                    ? new BatchEvidenceCommitResult
                    {
                        Outcome = BatchEvidenceCommitOutcome.Duplicate,
                        Version = prior.Value.Version
                    }
                    : ConflictResult(BatchEvidenceCommitCodes.IdempotencyConflict, current);
            }

            // 3. Optimistic concurrency: only ExpectedVersion == current may write.
            if (commit.ExpectedVersion != current)
            {
                return ConflictResult(BatchEvidenceCommitCodes.VersionConflict, current);
            }

            SqliteEvidenceFaults.Trigger(SqliteEvidenceFaults.BeforeApply);

            var nextVersion = checked(current + 1);
            var committedAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            var evidenceJson = JsonSerializer.Serialize(commit.Evidence);
            var batchJson = JsonSerializer.Serialize(commit.Batch);
            var idempotencyKey = commit.IdempotencyKey;

            // 4. Append versioned evidence, write the local batch stage, the stream state/version and the
            //    idempotency record. All four writes share this transaction; none of them is visible alone.
            await using (var insert = new SqliteCommand(SqliteSqlWriter.EvidenceInsertVersioned, conn, tx))
            {
                AddStreamParameters(insert, stream);
                insert.Parameters.AddWithValue("$attempt", commit.Evidence.Attempt);
                AddParameter(insert, "$digest", commit.Evidence.Digest);
                insert.Parameters.AddWithValue("$version", nextVersion);
                AddParameter(insert, "$key", idempotencyKey);
                AddParameter(insert, "$evidence", evidenceJson);
                AddParameter(insert, "$batch", batchJson);
                AddParameter(insert, "$committed", committedAt);
                AddParameter(insert, "$appended", committedAt);
                await insert.ExecuteNonQueryAsync(ct);
            }

            await using (var lastId = new SqliteCommand(SqliteSqlWriter.EvidenceLastRowId, conn, tx))
            {
                var value = await lastId.ExecuteScalarAsync(ct);
                var evidenceSeq = value is null or DBNull
                    ? throw new InvalidDataException("evidence_commit_missing_rowid")
                    : Convert.ToInt64(value, CultureInfo.InvariantCulture);

                await using (var batch = new SqliteCommand(SqliteSqlWriter.WriteBatch, conn, tx))
                {
                    AddParameter(batch, "$p", stream.ProjectName);
                    AddParameter(batch, "$id", stream.PipelineId);
                    AddParameter(batch, "$map", stream.MappingHash);
                    AddParameter(batch, "$target", stream.TargetKey);
                    AddParameter(batch, "$key", commit.Batch.Label);
                    AddParameter(batch, "$temp", commit.Batch.TemporaryPartition);
                    AddParameter(batch, "$data", batchJson);
                    batch.Parameters.AddWithValue("$open", commit.Batch.Stage == BatchStage.Failed ? 0 : 1);
                    await batch.ExecuteNonQueryAsync(ct);
                }

                await using (var state = new SqliteCommand(SqliteSqlWriter.EvidenceWriteStream, conn, tx))
                {
                    AddStreamParameters(state, stream);
                    state.Parameters.AddWithValue("$version", nextVersion);
                    state.Parameters.AddWithValue("$seq", evidenceSeq);
                    AddParameter(state, "$committed", committedAt);
                    await state.ExecuteNonQueryAsync(ct);
                }
            }

            await using (var idempotency = new SqliteCommand(SqliteSqlWriter.EvidenceWriteIdempotency, conn, tx))
            {
                AddStreamParameters(idempotency, stream);
                AddParameter(idempotency, "$key", idempotencyKey);
                AddParameter(idempotency, "$hash", contentHash);
                idempotency.Parameters.AddWithValue("$version", nextVersion);
                AddParameter(idempotency, "$created", committedAt);
                await idempotency.ExecuteNonQueryAsync(ct);
            }

            SqliteEvidenceFaults.Trigger(SqliteEvidenceFaults.AfterApply);
            ct.ThrowIfCancellationRequested();
            SqliteEvidenceFaults.Trigger(SqliteEvidenceFaults.BeforeCommit);
            tx.Commit();
            return new BatchEvidenceCommitResult
            {
                Outcome = BatchEvidenceCommitOutcome.Applied,
                Version = nextVersion
            };
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<BatchEvidenceCommittedState?> ReadStateAsync(BatchEvidenceStream stream, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ct.ThrowIfCancellationRequested();
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = new SqliteCommand(SqliteSqlWriter.EvidenceReadState, conn);
        AddStreamParameters(cmd, stream);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        var version = reader.GetInt64(0);
        var committedAt = DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);
        var evidence = DecodeEvidence(reader.GetString(2));
        var batch = reader.IsDBNull(3)
            ? throw new InvalidDataException("invalid_evidence_batch")
            : JsonSerializer.Deserialize<TransferBatch>(reader.GetString(3))
              ?? throw new InvalidDataException("invalid_evidence_batch");

        return new BatchEvidenceCommittedState
        {
            Stream = stream,
            Version = version,
            Evidence = evidence,
            Batch = batch,
            CommittedAtUtc = committedAt
        };
    }

    public Task<IReadOnlyList<BatchEvidence>> QueryAsync(BatchEvidenceQuery query, CancellationToken ct) =>
        QueryVersionedAsync(query, versioned: 1, ct);

    public Task<IReadOnlyList<BatchEvidence>> QueryUnversionedLegacyAsync(BatchEvidenceQuery query, CancellationToken ct) =>
        QueryVersionedAsync(query, versioned: 0, ct);

    private async Task<IReadOnlyList<BatchEvidence>> QueryVersionedAsync(
        BatchEvidenceQuery query, int versioned, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = new SqliteCommand(SqliteSqlWriter.EvidenceQuery, conn);
        cmd.Parameters.AddWithValue("$versioned", versioned);
        AddParameter(cmd, "$project", query.ProjectName);
        AddParameter(cmd, "$pipeline", query.PipelineId);
        AddParameter(cmd, "$mapping", query.MappingHash);
        AddParameter(cmd, "$target", query.TargetKey);
        AddParameter(cmd, "$label", query.Label);
        cmd.Parameters.AddWithValue("$attempt", query.Attempt.HasValue ? query.Attempt.Value : DBNull.Value);
        AddParameter(cmd, "$digest", query.Digest);
        return await ReadEvidenceAsync(cmd, ct);
    }

    // ----- helpers -------------------------------------------------------------------------------

    private static BatchEvidenceCommitResult ConflictResult(string code, long version) => new()
    {
        Outcome = BatchEvidenceCommitOutcome.Conflict,
        Version = version,
        ConflictCode = code
    };

    private static async Task<long> TryReadVersionAsync(
        SqliteConnection conn, SqliteTransaction tx, BatchEvidenceCommit? commit, CancellationToken ct)
    {
        if (commit?.Identity is null || commit.Evidence is null)
        {
            return 0;
        }

        var stream = BatchEvidenceStream.For(commit.Identity, commit.Evidence.Label);
        return await ReadVersionAsync(conn, tx, stream, ct);
    }

    private static async Task<long> ReadVersionAsync(
        SqliteConnection conn, SqliteTransaction tx, BatchEvidenceStream stream, CancellationToken ct)
    {
        await using var cmd = new SqliteCommand(SqliteSqlWriter.EvidenceReadVersion, conn, tx);
        AddStreamParameters(cmd, stream);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static async Task<(string ContentHash, long Version)?> ReadIdempotencyAsync(
        SqliteConnection conn, SqliteTransaction tx, BatchEvidenceStream stream, string idempotencyKey,
        CancellationToken ct)
    {
        await using var cmd = new SqliteCommand(SqliteSqlWriter.EvidenceReadIdempotency, conn, tx);
        AddStreamParameters(cmd, stream);
        AddParameter(cmd, "$key", idempotencyKey);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return (reader.GetString(0), reader.GetInt64(1));
    }

    private static async Task<IReadOnlyList<BatchEvidence>> ReadEvidenceAsync(SqliteCommand cmd, CancellationToken ct)
    {
        var list = new List<BatchEvidence>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(DecodeEvidence(reader.GetString(0)));
        }

        return list;
    }

    private static BatchEvidence DecodeEvidence(string json) =>
        JsonSerializer.Deserialize<BatchEvidence>(json) ?? throw new InvalidDataException("invalid_evidence_record");

    private static void AddStreamParameters(SqliteCommand cmd, BatchEvidenceStream stream)
    {
        AddParameter(cmd, "$project", stream.ProjectName);
        AddParameter(cmd, "$pipeline", stream.PipelineId);
        AddParameter(cmd, "$mapping", stream.MappingHash);
        AddParameter(cmd, "$target", stream.TargetKey);
        AddParameter(cmd, "$label", stream.Label);
    }

    private static void AddParameter(SqliteCommand cmd, string name, object? value) =>
        cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private static string ComputeCommitHash(BatchEvidenceCommit commit) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(commit, s_commitHashOptions)));

    private static JsonSerializerOptions CreateCommitHashOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.General);
        options.Converters.Add(new UtcDateTimeOffsetConverter());
        return options;
    }

    /// <summary>Normalizes equal instants with different offsets to the same canonical text for idempotency.</summary>
    private sealed class UtcDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetDateTimeOffset();

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
    }
}