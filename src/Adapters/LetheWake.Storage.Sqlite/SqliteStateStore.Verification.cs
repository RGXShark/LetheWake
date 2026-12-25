using System.Runtime.CompilerServices;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Translation;
using Microsoft.Data.Sqlite;

namespace LetheWake.Storage.Sqlite;

public sealed partial class SqliteStateStore : IVerificationStore
{
    public Task SaveExpectedAsync(PipelineIdentity identity, BatchExpectation batch, CancellationToken ct) =>
        WriteAsync(tx => ExecuteAsync(tx, identity, VerificationStateSqlWriter.Insert, ct,
            ("$label", batch.Label), ("$data", JsonSerializer.Serialize(batch))), ct);

    public async Task<bool> WasEnabledAsync(PipelineIdentity identity, CancellationToken ct) =>
        await ScalarAsync(identity, VerificationStateSqlWriter.Enabled, ct) != null;

    private Task ChangeVerificationAsync(PipelineIdentity identity, string sql, CancellationToken ct) =>
        WriteAsync(async tx =>
        {
            await using var cmd = Command(tx.Connection!, tx, identity, sql);
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);

    public Task SetEnabledAsync(PipelineIdentity identity, CancellationToken ct) =>
        ChangeVerificationAsync(identity, VerificationStateSqlWriter.Enable, ct);

    public Task ResolveDeferredAsync(PipelineIdentity identity, CancellationToken ct) =>
        ChangeVerificationAsync(identity, VerificationStateSqlWriter.Clear, ct);

    public async IAsyncEnumerable<BatchExpectation> ExpectedAsync(PipelineIdentity identity, bool deferred,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var connection = await OpenConnectionAsync(ct);
        await using var cmd = Command(connection, null, identity,
            deferred ? VerificationStateSqlWriter.Deferred : VerificationStateSqlWriter.Read);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) yield return Decode<BatchExpectation>(reader.GetString(0));
    }
}
