using System.Globalization;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Recovery;
using LetheWake.Core.Translation;
using Microsoft.Data.Sqlite;

namespace LetheWake.Storage.Sqlite;

public sealed partial class SqliteStateStore : IRecoveryReviewStore, IRecoveryReviewAuditStore,
    IRecoveryReviewApplyStore, IRecoveryAuditStore
{
    // All review reads use a strictly read-only SQLite connection. They never call InitializeAsync,
    // never create a missing database and never touch schema, evidence, batches, watermarks or audit.
    private async Task<SqliteConnection?> TryOpenReviewReadOnlyAsync(CancellationToken ct)
    {
        var builder = new SqliteConnectionStringBuilder(_connectionString)
        {
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };
        if (!File.Exists(builder.DataSource))
        {
            return null;
        }

        var conn = new SqliteConnection(builder.ToString());
        try
        {
            await conn.OpenAsync(ct);
            await using var pragma = new SqliteCommand(SqliteSqlWriter.BusyTimeout, conn);
            await pragma.ExecuteNonQueryAsync(ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private static async Task<bool> ReviewTableExistsAsync(
        SqliteConnection conn, string name, CancellationToken ct)
    {
        await using var cmd = new SqliteCommand(SqliteSqlWriter.RecoveryReviewTableExists, conn);
        AddParameter(cmd, "$name", name);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is not null and not DBNull &&
               Convert.ToInt64(value, CultureInfo.InvariantCulture) != 0;
    }

    public async Task<IReadOnlyList<RecoveryReviewStoredBatch>> ReadProjectBatchesAsync(
        string projectName, CancellationToken ct)
    {
        var result = new List<RecoveryReviewStoredBatch>();
        await using var conn = await TryOpenReviewReadOnlyAsync(ct);
        if (conn is null || !await ReviewTableExistsAsync(conn, "transfer_batches", ct))
        {
            return result;
        }

        await using var cmd = new SqliteCommand(SqliteSqlWriter.RecoveryReviewOpenBatches, conn);
        AddParameter(cmd, "$project", projectName);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var batch = JsonSerializer.Deserialize<TransferBatch>(reader.GetString(4))
                ?? throw new InvalidDataException("invalid_recovery_record");
            result.Add(new RecoveryReviewStoredBatch(
                projectName,
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                batch));
        }

        return result;
    }

    public async Task<IReadOnlyList<RecoveryReviewStoredPending>> ReadProjectPendingAsync(
        string projectName, CancellationToken ct)
    {
        var result = new List<RecoveryReviewStoredPending>();
        await using var conn = await TryOpenReviewReadOnlyAsync(ct);
        if (conn is null || !await ReviewTableExistsAsync(conn, "pending_operations", ct))
        {
            return result;
        }

        await using var cmd = new SqliteCommand(SqliteSqlWriter.RecoveryReviewOpenPending, conn);
        AddParameter(cmd, "$project", projectName);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var operation = JsonSerializer.Deserialize<PendingOperation>(reader.GetString(3))
                ?? throw new InvalidDataException("invalid_recovery_record");
            result.Add(new RecoveryReviewStoredPending(
                projectName,
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                operation));
        }

        return result;
    }

    public async Task<RecoveryReviewStreamSnapshot> ReadReviewStreamAsync(
        BatchEvidenceStream stream, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        await using var conn = await TryOpenReviewReadOnlyAsync(ct);
        if (conn is null ||
            !await ReviewTableExistsAsync(conn, "batch_evidence", ct) ||
            !await ReviewTableExistsAsync(conn, "batch_evidence_streams", ct))
        {
            return new RecoveryReviewStreamSnapshot(stream, null, [], []);
        }

        BatchEvidenceCommittedState? state = null;
        await using (var stateCmd = new SqliteCommand(SqliteSqlWriter.EvidenceReadState, conn))
        {
            AddStreamParameters(stateCmd, stream);
            await using var reader = await stateCmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                var batch = JsonSerializer.Deserialize<TransferBatch>(reader.GetString(3))
                    ?? throw new InvalidDataException("invalid_evidence_batch");
                state = new BatchEvidenceCommittedState
                {
                    Stream = stream,
                    Version = reader.GetInt64(0),
                    CommittedAtUtc = DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind),
                    Evidence = DecodeEvidence(reader.GetString(2)),
                    Batch = batch
                };
            }
        }

        var versioned = await ReadReviewEvidenceAsync(conn, stream, versioned: 1, ct);
        var legacy = await ReadReviewEvidenceAsync(conn, stream, versioned: 0, ct);
        return new RecoveryReviewStreamSnapshot(stream, state, versioned, legacy);
    }

    private static async Task<IReadOnlyList<BatchEvidence>> ReadReviewEvidenceAsync(
        SqliteConnection conn, BatchEvidenceStream stream, int versioned, CancellationToken ct)
    {
        var list = new List<BatchEvidence>();
        await using var cmd = new SqliteCommand(SqliteSqlWriter.EvidenceQuery, conn);
        cmd.Parameters.AddWithValue("$versioned", versioned);
        AddStreamParameters(cmd, stream);
        cmd.Parameters.AddWithValue("$attempt", DBNull.Value);
        cmd.Parameters.AddWithValue("$digest", DBNull.Value);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(DecodeEvidence(reader.GetString(0)));
        }

        return list;
    }

    // ----- explicit POST side effects (never reached by any GET route) ---------------------------

    public async Task AppendReviewAuditAsync(RecoveryReviewAuditEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ct.ThrowIfCancellationRequested();
        await _writeGate.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            using var tx = conn.BeginTransaction(deferred: false);
            await EnsureAuditSchemaAsync(conn, tx, ct);
            await InsertAuditAsync(conn, tx, entry, ct);
            ct.ThrowIfCancellationRequested();
            tx.Commit();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<RecoveryReviewAuditEntry>> ListReviewAuditAsync(
        string projectName, string? pipelineId, string? label, int limit, CancellationToken ct)
    {
        var result = new List<RecoveryReviewAuditEntry>();
        await using var conn = await TryOpenReviewReadOnlyAsync(ct);
        if (conn is null || !await ReviewTableExistsAsync(conn, "recovery_audit_log", ct))
        {
            return result;
        }

        var sql = !string.IsNullOrWhiteSpace(pipelineId) && !string.IsNullOrWhiteSpace(label)
            ? SqliteSqlWriter.RecoveryReviewAuditPipelineLabel
            : !string.IsNullOrWhiteSpace(pipelineId)
                ? SqliteSqlWriter.RecoveryReviewAuditPipeline
                : !string.IsNullOrWhiteSpace(label)
                    ? SqliteSqlWriter.RecoveryReviewAuditLabel
                    : SqliteSqlWriter.RecoveryReviewAuditProject;
        await using var cmd = new SqliteCommand(sql, conn);
        AddParameter(cmd, "$project", projectName);
        if (!string.IsNullOrWhiteSpace(pipelineId))
        {
            AddParameter(cmd, "$pipeline", pipelineId);
        }

        if (!string.IsNullOrWhiteSpace(label))
        {
            AddParameter(cmd, "$label", label);
        }

        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new RecoveryReviewAuditEntry
            {
                AuditId = reader.GetString(0),
                OccurredAtUtc = DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind),
                ProjectName = reader.GetString(2),
                PipelineId = reader.GetString(3),
                MappingHash = reader.GetString(4),
                TargetKey = reader.GetString(5),
                Action = reader.GetString(6),
                Outcome = reader.GetString(7),
                Label = reader.IsDBNull(8) ? null : reader.GetString(8),
                OperatorId = reader.IsDBNull(9) ? null : reader.GetString(9),
                ConfigVersion = reader.IsDBNull(10) ? null : reader.GetString(10),
                EvidenceVersion = reader.IsDBNull(11) ? null : reader.GetString(11),
                ReasonCode = reader.IsDBNull(12) ? null : reader.GetString(12),
                Detail = reader.IsDBNull(13) ? null : reader.GetString(13),
                FormatVersion = reader.GetInt32(14)
            });
        }

        return result;
    }

    public async Task<RecoveryReviewAcknowledgeResult> AcknowledgeVerifiedBatchAsync(
        RecoveryReviewAcknowledgeRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.ExpectedBatch);
        ArgumentNullException.ThrowIfNull(request.NextBatch);
        ArgumentNullException.ThrowIfNull(request.Audit);
        ct.ThrowIfCancellationRequested();

        await _writeGate.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            using var tx = conn.BeginTransaction(deferred: false);
            var stream = BatchEvidenceStream.For(request.Identity, request.Label);
            long currentVersion;
            await using (var version = new SqliteCommand(SqliteSqlWriter.EvidenceReadVersion, conn, tx))
            {
                AddStreamParameters(version, stream);
                var scalar = await version.ExecuteScalarAsync(ct);
                currentVersion = scalar is null or DBNull
                    ? 0
                    : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
            }

            if (currentVersion != request.ExpectedStateVersion || currentVersion <= 0)
            {
                return ConflictAck("evidence_version_conflict", currentVersion);
            }

            if (request.NextBatch.Stage != BatchStage.Verified ||
                request.ExpectedBatch.Stage == BatchStage.Verified ||
                !Equals(request.NextBatch, request.ExpectedBatch with { Stage = BatchStage.Verified }))
            {
                return ConflictAck("recovery_action_invalid", currentVersion);
            }

            TransferBatch current;
            await using (var read = new SqliteCommand(SqliteSqlWriter.RecoveryReviewOpenBatch, conn, tx))
            {
                AddParameter(read, "$project", request.Identity.ProjectName);
                AddParameter(read, "$pipeline", request.Identity.PipelineId);
                AddParameter(read, "$mapping", request.Identity.MappingHash);
                AddParameter(read, "$target", request.Identity.TargetKey);
                AddParameter(read, "$label", request.Label);
                var json = await read.ExecuteScalarAsync(ct) as string;
                if (json is null)
                {
                    return ConflictAck("recovery_batch_missing", currentVersion);
                }

                current = JsonSerializer.Deserialize<TransferBatch>(json)
                    ?? throw new InvalidDataException("invalid_recovery_record");
            }

            if (!Equals(current, request.ExpectedBatch))
            {
                return ConflictAck("recovery_batch_state_conflict", currentVersion);
            }

            if (request.Audit.FormatVersion != 1 ||
                !string.Equals(request.Audit.ProjectName, request.Identity.ProjectName, StringComparison.Ordinal) ||
                !string.Equals(request.Audit.PipelineId, request.Identity.PipelineId, StringComparison.Ordinal) ||
                !string.Equals(request.Audit.MappingHash, request.Identity.MappingHash, StringComparison.Ordinal) ||
                !string.Equals(request.Audit.TargetKey, request.Identity.TargetKey, StringComparison.Ordinal) ||
                !string.Equals(request.Audit.Label, request.Label, StringComparison.Ordinal))
            {
                return ConflictAck("recovery_audit_invalid", currentVersion);
            }

            await using (var update = new SqliteCommand(SqliteSqlWriter.WriteBatch, conn, tx))
            {
                AddParameter(update, "$p", request.Identity.ProjectName);
                AddParameter(update, "$id", request.Identity.PipelineId);
                AddParameter(update, "$map", request.Identity.MappingHash);
                AddParameter(update, "$target", request.Identity.TargetKey);
                AddParameter(update, "$key", request.Label);
                AddParameter(update, "$temp", request.NextBatch.TemporaryPartition);
                AddParameter(update, "$data", JsonSerializer.Serialize(request.NextBatch));
                update.Parameters.AddWithValue("$open", request.NextBatch.Stage == BatchStage.Failed ? 0 : 1);
                if (await update.ExecuteNonQueryAsync(ct) == 0)
                {
                    return ConflictAck("recovery_batch_state_conflict", currentVersion);
                }
            }

            await EnsureAuditSchemaAsync(conn, tx, ct);
            await InsertAuditAsync(conn, tx, request.Audit, ct);
            ct.ThrowIfCancellationRequested();
            tx.Commit();
            return new RecoveryReviewAcknowledgeResult
            {
                Applied = true,
                Code = "acknowledged_verified_batch",
                StateVersion = currentVersion,
                Batch = request.NextBatch
            };
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static RecoveryReviewAcknowledgeResult ConflictAck(string code, long version) =>
        new() { Applied = false, Code = code, StateVersion = version };

    private static async Task EnsureAuditSchemaAsync(
        SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        await using var cmd = new SqliteCommand(SqliteSqlWriter.RecoveryReviewAuditSchema, conn, tx);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task InsertAuditAsync(
        SqliteConnection conn, SqliteTransaction tx, RecoveryReviewAuditEntry entry, CancellationToken ct)
    {
        await using var cmd = new SqliteCommand(SqliteSqlWriter.RecoveryReviewAuditInsert, conn, tx);
        AddParameter(cmd, "$auditId", entry.AuditId);
        AddParameter(cmd, "$occurredAt", entry.OccurredAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        AddParameter(cmd, "$project", entry.ProjectName);
        AddParameter(cmd, "$pipeline", entry.PipelineId);
        AddParameter(cmd, "$mapping", entry.MappingHash);
        AddParameter(cmd, "$target", entry.TargetKey);
        AddParameter(cmd, "$action", entry.Action);
        AddParameter(cmd, "$outcome", entry.Outcome);
        AddParameter(cmd, "$label", entry.Label);
        AddParameter(cmd, "$operator", entry.OperatorId);
        AddParameter(cmd, "$configVersion", entry.ConfigVersion);
        AddParameter(cmd, "$evidenceVersion", entry.EvidenceVersion);
        AddParameter(cmd, "$reasonCode", entry.ReasonCode);
        AddParameter(cmd, "$detail", entry.Detail);
        cmd.Parameters.AddWithValue("$format", entry.FormatVersion);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ----- shared W3 contract adapter (names/types frozen by 01) ---------------------------------

    public Task AppendRecoveryAuditAsync(RecoveryAuditEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return AppendReviewAuditAsync(ToReviewAudit(entry), ct);
    }

    public async Task<IReadOnlyList<RecoveryAuditEntry>> ListRecoveryAuditAsync(
        string projectName, string? pipelineId, string? label, int limit, CancellationToken ct)
    {
        var rows = await ListReviewAuditAsync(projectName, pipelineId, label, limit, ct).ConfigureAwait(false);
        return rows.Select(ToSharedAudit).ToArray();
    }

    private static RecoveryReviewAuditEntry ToReviewAudit(RecoveryAuditEntry entry) => new()
    {
        AuditId = entry.AuditId,
        OccurredAtUtc = entry.OccurredAtUtc,
        ProjectName = entry.ProjectName,
        PipelineId = entry.PipelineId,
        MappingHash = entry.MappingHash,
        TargetKey = entry.TargetKey,
        Action = entry.Action,
        Outcome = entry.Outcome,
        Label = entry.Label,
        OperatorId = entry.OperatorId,
        ConfigVersion = entry.ConfigVersion,
        EvidenceVersion = entry.EvidenceVersion,
        ReasonCode = entry.ReasonCode,
        Detail = entry.Detail,
        FormatVersion = entry.FormatVersion
    };

    private static RecoveryAuditEntry ToSharedAudit(RecoveryReviewAuditEntry entry) => new()
    {
        AuditId = entry.AuditId,
        OccurredAtUtc = entry.OccurredAtUtc,
        ProjectName = entry.ProjectName,
        PipelineId = entry.PipelineId,
        MappingHash = entry.MappingHash,
        TargetKey = entry.TargetKey,
        Action = entry.Action,
        Outcome = entry.Outcome,
        Label = entry.Label,
        OperatorId = entry.OperatorId,
        ConfigVersion = entry.ConfigVersion,
        EvidenceVersion = entry.EvidenceVersion,
        ReasonCode = entry.ReasonCode,
        Detail = entry.Detail,
        FormatVersion = entry.FormatVersion
    };
}
