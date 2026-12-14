using LetheWake.Contracts;
using LetheWake.Core.Translation;
using Microsoft.Data.Sqlite;

namespace LetheWake.Storage.Sqlite;

public sealed partial class SqliteStateStore : IVerifiedRepairStore
{
    private static async Task RecordVerifiedRepairAsync(
        SqliteTransaction tx, PipelineIdentity identity, RunCommit commit, CancellationToken ct)
    {
        await using var cmd = Command(tx.Connection!, tx, identity, SqliteSqlWriter.RepairForCommit);
        cmd.Parameters.AddWithValue("$key", commit.FinishedRepair!);
        if (await cmd.ExecuteScalarAsync(ct) is not string data) return;
        var operation = Decode<PendingOperation>(data);
        if (operation is not { Kind: OperationKind.Repair, State: OperationState.Replacing, Day: { } day } ||
            operation.Id != commit.FinishedRepair ||
            commit.TemporaryPartition is not null && operation.Name != commit.TemporaryPartition ||
            operation.Expected is { } expected && expected.PartitionDay != day)
        {
            return;
        }

        // A lost REPLACE response may leave an error on the journal entry. The engine
        // submits FinishedRepair only after the source and formal partition match again.
        await ExecuteAsync(tx, identity, SqliteSqlWriter.WriteVerifiedRepair, ct,
            ("$day", day.DayNumber), ("$ticks", commit.Report.FinishedAtUtc.UtcTicks));
    }

    public Task<IReadOnlyList<VerifiedRepair>> GetVerifiedRepairsAsync(string projectName, CancellationToken ct) =>
        ReadVerifiedRepairsAsync(projectName, 0, 4096, ct);

    public Task<IReadOnlyList<VerifiedRepair>> GetVerifiedRepairsAsync(
        string projectName, DateTimeOffset sinceUtc, CancellationToken ct) =>
        ReadVerifiedRepairsAsync(projectName, sinceUtc.UtcTicks, -1, ct);

    private async Task<IReadOnlyList<VerifiedRepair>> ReadVerifiedRepairsAsync(
        string projectName, long sinceTicks, int limit, CancellationToken ct)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqliteCommand(SqliteSqlWriter.VerifiedRepairs, conn);
        cmd.Parameters.AddWithValue("$project", projectName);
        cmd.Parameters.AddWithValue("$since", sinceTicks);
        cmd.Parameters.AddWithValue("$limit", limit);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<VerifiedRepair>();
        while (await reader.ReadAsync(ct))
        {
            result.Add(new VerifiedRepair(
                reader.GetString(0), reader.GetString(1), reader.GetString(2),
                DateOnly.FromDayNumber(reader.GetInt32(3)), new DateTimeOffset(reader.GetInt64(4), TimeSpan.Zero)));
        }
        return result;
    }
}
