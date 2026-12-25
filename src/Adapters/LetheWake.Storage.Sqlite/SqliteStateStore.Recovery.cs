using System.Globalization;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Translation;
using Microsoft.Data.Sqlite;

namespace LetheWake.Storage.Sqlite;

public sealed partial class SqliteStateStore : IRecoveryInventory, ITargetHistory
{
    public async Task<bool> HasOtherMappingAsync(PipelineIdentity identity, CancellationToken ct) =>
        (long)(await ScalarAsync(identity, SqliteSqlWriter.OtherTargetMapping, ct))! != 0;

    // Read the whole project even when a provider was removed or the active mapping changed.
    public async Task<IReadOnlyList<OpenWork>> ListOpenWorkAsync(string projectName, CancellationToken ct)
    {
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = new SqliteCommand(SqliteSqlWriter.OpenInventory, conn);
        cmd.Parameters.AddWithValue("$project", projectName);
        await using var cursor = await cmd.ExecuteReaderAsync(ct);
        var list = new List<OpenWork>();
        while (await cursor.ReadAsync(ct))
        {
            using var doc = JsonDocument.Parse(cursor.GetString(6));
            string? Field(string key) => doc.RootElement.TryGetProperty(key, out var v) ? v.ToString() : null;
            var batch = cursor.GetString(5) == "batch";
            var kind = batch ? "Batch" : Field("Kind");
            var stage = Field(batch ? "Stage" : "State");
            if (!batch && Enum.TryParse<OperationKind>(kind, out var op)) kind = op.ToString();
            if (batch && Enum.TryParse<BatchStage>(stage, out var b)) stage = b.ToString();
            if (!batch && Enum.TryParse<OperationState>(stage, out var o)) stage = o.ToString();
            list.Add(new OpenWork(cursor.GetString(0), cursor.GetString(1), cursor.GetString(2),
                cursor.GetString(3), cursor.GetString(4), kind ?? "Unknown", stage, Field("Binding")));
        }
        return list;
    }

    public async Task<IReadOnlyList<CheckpointReference>> ListCheckpointsAsync(string projectName, CancellationToken ct)
    {
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = new SqliteCommand(SqliteSqlWriter.CheckpointInventory, conn);
        cmd.Parameters.AddWithValue("$project", projectName);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<CheckpointReference>();
        while (await reader.ReadAsync(ct))
        {
            result.Add(new CheckpointReference(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2)));
        }
        return result;
    }

    public async Task<SyncWatermark?> GetCheckpointAsync(PipelineIdentity identity, CancellationToken ct)
    {
        var data = await ScalarAsync(identity, SqliteSqlWriter.Checkpoint, ct);
        return data is string json ? Decode<SyncWatermark>(json) : null;
    }

    private async Task<SyncWatermark?> ReadByNameAsync(string project, string name, CancellationToken ct)
    {
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = new SqliteCommand(SqliteSqlWriter.CheckpointByName, conn);
        cmd.Parameters.AddWithValue("$p", project);
        cmd.Parameters.AddWithValue("$name", name);
        return await cmd.ExecuteScalarAsync(ct) is string json ? Decode<SyncWatermark>(json) : null;
    }

    public async Task<bool> HasIncompatibleWorkAsync(PipelineIdentity identity, CancellationToken ct) =>
        (long)(await ScalarAsync(identity, SqliteSqlWriter.IncompatibleWork, ct))! != 0;

    public async Task<DateOnly?> GetColdCursorAsync(PipelineIdentity identity, CancellationToken ct) =>
        await ScalarAsync(identity, SqliteSqlWriter.ReadCursor, ct) is string date
            ? DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;

    public Task SaveColdCursorAsync(PipelineIdentity identity, DateOnly nextDay, CancellationToken ct) =>
        WriteAsync(async tx => await ExecuteAsync(tx, identity, SqliteSqlWriter.WriteCursor, ct,
            ("$next", nextDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))), ct);

    public Task InitializeCheckpointAsync(PipelineIdentity identity, SyncWatermark checkpoint, bool importLegacy, CancellationToken ct) =>
        WriteAsync(async tx =>
        {
            using var check = Command(tx.Connection!, tx, identity, SqliteSqlWriter.Checkpoint);
            if (await check.ExecuteScalarAsync(ct) is string) return;
            if (importLegacy)
            {
                await ExecuteAsync(tx, identity, SqliteSqlWriter.ImportLegacy, ct);
            }

            await ExecuteAsync(tx, identity, SqliteSqlWriter.WriteCheckpoint, ct, ("$data", JsonSerializer.Serialize(checkpoint)));
        }, ct);

    public Task<IReadOnlyList<TransferBatch>> GetOpenBatchesAsync(PipelineIdentity identity, CancellationToken ct) =>
        ReadAsync<TransferBatch>(identity, SqliteSqlWriter.OpenBatches, ct);

    public Task RecordBatchAsync(PipelineIdentity identity, TransferBatch batch, CancellationToken ct) =>
        WriteAsync(async tx => await ExecuteAsync(tx, identity, SqliteSqlWriter.WriteBatch, ct,
            ("$key", batch.Label), ("$temp", batch.TemporaryPartition), ("$data", JsonSerializer.Serialize(batch)),
            ("$open", batch.Stage == BatchStage.Failed ? 0 : 1)), ct);

    public Task<IReadOnlyList<PendingOperation>> GetPendingAsync(PipelineIdentity identity, CancellationToken ct) =>
        ReadAsync<PendingOperation>(identity, SqliteSqlWriter.Pending, ct);

    public Task SaveOperationAsync(PipelineIdentity identity, PendingOperation operation, CancellationToken ct) =>
        WriteAsync(async tx =>
        {
            await SaveOperationAsync(tx, identity, operation, ct);
            if (operation.Kind == OperationKind.Cleanup && operation.State == OperationState.Completed)
            {
                await ExecuteAsync(tx, identity, SqliteSqlWriter.CloseBatches, ct, ("$temp", operation.Name));
            }
        }, ct);

    private static Task SaveOperationAsync(SqliteTransaction tx, PipelineIdentity identity, PendingOperation operation, CancellationToken ct) =>
        ExecuteAsync(tx, identity, SqliteSqlWriter.WritePending, ct,
            ("$key", operation.Id), ("$data", JsonSerializer.Serialize(operation)),
            ("$open", operation.State == OperationState.Completed ? 0 : 1));

    public Task CommitAsync(PipelineIdentity identity, RunCommit commit, CancellationToken ct) =>
        WriteAsync(async tx =>
        {
            // Capture the original day before any downstream operation can change the journal.
            if (commit.FinishedRepair is not null && commit.Report is { Succeeded: true, Mode: SyncMode.PartitionRebuild })
            {
                await RecordVerifiedRepairAsync(tx, identity, commit, ct);
            }
            if (commit.Watermark is not null)
            {
                await ExecuteAsync(tx, identity, SqliteSqlWriter.WriteCheckpoint, ct, ("$data", JsonSerializer.Serialize(commit.Watermark)));
            }
            await WriteReportAsync(tx.Connection!, tx, commit.Report, ct);
            foreach (var op in commit.Operations)
            {
                var next = op;
                if (op.Kind == OperationKind.Refresh)
                {
                    using var cmd = Command(tx.Connection!, tx, identity, SqliteSqlWriter.PendingById);
                    cmd.Parameters.AddWithValue("$key", op.Id);
                    if (await cmd.ExecuteScalarAsync(ct) is string data &&
                        Decode<PendingOperation>(data) is { State: OperationState.Submitted } inFlight)
                    {
                        next = inFlight with { NeedsRefresh = true };
                    }
                }
                await SaveOperationAsync(tx, identity, next, ct);
            }
            if (commit.FinishedRepair is not null)
            {
                await ExecuteAsync(tx, identity, SqliteSqlWriter.FinishOperation, ct, ("$key", commit.FinishedRepair));
            }
            if (commit.Report.Mode == SyncMode.Incremental && commit.Report.Verification is { } outcome)
            {
                var sql = outcome.State == VerificationState.Deferred ?
                    VerificationStateSqlWriter.Defer : VerificationStateSqlWriter.Done;
                await using var finish = Command(tx.Connection!, tx, identity, sql);
                await finish.ExecuteNonQueryAsync(ct);
            }
            await ExecuteAsync(tx, identity, SqliteSqlWriter.CloseBatches, ct, ("$temp", commit.TemporaryPartition));
        }, ct);

    private Task WriteAsync(Func<SqliteTransaction, Task> work, CancellationToken ct) =>
        WithWriteGateAsync(async () =>
        {
            await using var conn = await OpenConnectionAsync(ct);
            using var tx = conn.BeginTransaction(deferred: false);
            await work(tx);
            ct.ThrowIfCancellationRequested();
            tx.Commit();
        }, ct);

    private static SqliteCommand Command(SqliteConnection conn, SqliteTransaction? tx, PipelineIdentity identity, string sql)
    {
        var cmd = new SqliteCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("$p", identity.ProjectName);
        cmd.Parameters.AddWithValue("$id", identity.PipelineId);
        cmd.Parameters.AddWithValue("$map", identity.MappingHash);
        cmd.Parameters.AddWithValue("$name", identity.TableName);
        cmd.Parameters.AddWithValue("$target", identity.TargetKey);
        return cmd;
    }

    private static async Task ExecuteAsync(SqliteTransaction tx, PipelineIdentity identity, string sql, CancellationToken ct,
        params (string Key, object? Value)[] values)
    {
        await using var cmd = Command(tx.Connection!, tx, identity, sql);
        foreach (var (key, value) in values)
        {
            cmd.Parameters.AddWithValue(key, value ?? DBNull.Value);
        }
        var changed = await cmd.ExecuteNonQueryAsync(ct);
        if (changed == 0 && sql != SqliteSqlWriter.CloseBatches)
        {
            throw new InvalidOperationException(sql == SqliteSqlWriter.ImportLegacy
                ? "legacy_already_imported" : "state_identity_conflict");
        }
    }

    private async Task<object?> ScalarAsync(PipelineIdentity identity, string sql, CancellationToken ct)
    {
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = Command(conn, null, identity, sql);
        return await cmd.ExecuteScalarAsync(ct);
    }

    private static T Decode<T>(string json) =>
        JsonSerializer.Deserialize<T>(json) ?? throw new InvalidDataException("invalid_recovery_record");

    private async Task<IReadOnlyList<T>> ReadAsync<T>(PipelineIdentity identity, string sql, CancellationToken ct)
    {
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = Command(conn, null, identity, sql);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var entries = new List<T>();
        while (await reader.ReadAsync(ct))
        {
            entries.Add(Decode<T>(reader.GetString(0)));
        }
        return entries;
    }
}
