using System.Globalization;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Recovery;
using LetheWake.Core.Translation;
using Microsoft.Data.Sqlite;

namespace LetheWake.Storage.Sqlite;

/// <summary>
/// W1-FIX-02: durable progress of a budgeted recovery scan round, keyed by the full trusted
/// <see cref="PipelineIdentity"/>. The table is created lazily and idempotently on the first save, in the
/// same write-gate/IMMEDIATE transaction as the row, so an existing (including pre-W1) database and its
/// one-time evidence migration are never touched until a bounded scan actually needs to persist progress.
/// The new table also carries the same write fence as the legacy tables: an older host connection that
/// does not register <c>lw_w1_write_authorized</c> cannot change persisted scan progress.
/// </summary>
public sealed partial class SqliteStateStore : IRecoveryScanProgressStore
{
    public async Task<RecoveryScanProgress?> GetRecoveryScanProgressAsync(
        PipelineIdentity identity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ct.ThrowIfCancellationRequested();
        await using var conn = await OpenConnectionAsync(ct);
        if (!await HasRecoveryScanTableAsync(conn, ct).ConfigureAwait(false))
        {
            return null;
        }

        await using var cmd = Command(conn, null, identity, SqliteSqlWriter.RecoveryScanRead);
        var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (value is not string json)
        {
            return null;
        }

        return JsonSerializer.Deserialize<RecoveryScanProgress>(json)
               ?? throw new InvalidDataException("invalid_recovery_scan_state");
    }

    public Task SaveRecoveryScanProgressAsync(
        PipelineIdentity identity, RecoveryScanProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(progress);
        return WithWriteGateAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            await using var conn = await OpenConnectionAsync(ct);
            using var tx = conn.BeginTransaction(deferred: false);
            await using (var schema = new SqliteCommand(SqliteSqlWriter.RecoveryScanSchema, conn, tx))
            {
                await schema.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var cmd = Command(conn, tx, identity, SqliteSqlWriter.RecoveryScanWrite))
            {
                cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(progress));
                cmd.Parameters.AddWithValue("$updated",
                    DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            tx.Commit();
        }, ct);
    }

    public Task DeleteRecoveryScanProgressAsync(PipelineIdentity identity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return WithWriteGateAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            await using var conn = await OpenConnectionAsync(ct);
            if (!await HasRecoveryScanTableAsync(conn, ct).ConfigureAwait(false))
            {
                return;
            }

            await using var cmd = Command(conn, null, identity, SqliteSqlWriter.RecoveryScanDelete);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    private static async Task<bool> HasRecoveryScanTableAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var cmd = new SqliteCommand(SqliteSqlWriter.RecoveryScanTableExists, conn);
        var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is not null and not DBNull &&
               Convert.ToInt64(value, CultureInfo.InvariantCulture) != 0;
    }
}