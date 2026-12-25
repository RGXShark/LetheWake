using LetheWake.Contracts;
using LetheWake.Core.Translation;

namespace LetheWake.Sink.Doris;

public sealed partial class DorisStreamLoadSink
{
    /// <summary>
    /// Read-only readiness probe. It issues at most DESCRIBE and, only when a partition column is
    /// configured, SHOW CREATE TABLE. It never sends HTTP, Stream Load, or any DDL statement.
    /// </summary>
    public async Task<TargetReadinessFacts> ProbeTargetReadinessAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        TableSchema? expectedSchema,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(table);
        ct.ThrowIfCancellationRequested();

        // NameGuard failures are configuration errors and must not be disguised as a target state.
        var describeStatement = DorisLoadSqlWriter.WriteDescribeTable(sink.Database, table.TargetTable);
        DorisSqlQueryResult describe;
        try
        {
            describe = await _sqlQuery.QueryAsync(sink, describeStatement, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return DorisTargetReadinessProbe.FromFailure(DorisSqlFailureKind.Timeout, null);
        }
        catch (TimeoutException) when (!ct.IsCancellationRequested)
        {
            return DorisTargetReadinessProbe.FromFailure(DorisSqlFailureKind.Timeout, null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
                                  DorisTargetReadinessProbe.IsConnectionFailure(ex))
        {
            return DorisTargetReadinessProbe.FromFailure(DorisSqlFailureKind.ConnectionUnavailable, null);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return DorisTargetReadinessProbe.FromFailure(DorisSqlFailureKind.Unknown, null);
        }

        if (!describe.IsSuccess)
        {
            return DorisTargetReadinessProbe.FromFailure(describe);
        }

        DorisSqlQueryResult? showCreate = null;
        if (!string.IsNullOrWhiteSpace(table.PartitionColumn) &&
            DorisTargetReadinessProbe.HasUsableColumns(describe))
        {
            var showCreateStatement = DorisLoadSqlWriter.WriteShowCreateTable(sink.Database, table.TargetTable);
            try
            {
                showCreate = await _sqlQuery.QueryAsync(sink, showCreateStatement, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Missing/failed SHOW CREATE evidence is not proof of incompatibility:
                // Evaluate keeps PartitioningCompatible = null.
                showCreate = null;
            }
        }

        return DorisTargetReadinessProbe.Evaluate(describe, table, expectedSchema, showCreate);
    }
}
