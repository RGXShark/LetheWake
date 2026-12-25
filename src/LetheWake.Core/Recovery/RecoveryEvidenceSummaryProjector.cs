using System.Security.Cryptography;
using System.Text.Json;
using LetheWake.Contracts;

namespace LetheWake.Core.Recovery;

/// <summary>
/// Pure projection of the recovery review classification into per-table counters. The projector
/// never decides a batch outcome itself: every counter comes from the <see cref="RecoveryReviewBatch"/>
/// fields produced by <see cref="RecoveryReviewService"/>, so the overview, list, header and ledger
/// cannot disagree about the same evidence snapshot. It has no I/O, no clock and no mutable state.
/// </summary>
public static class RecoveryEvidenceSummaryProjector
{
    /// <summary>
    /// Projects the single project-wide classification returned by
    /// <c>RecoveryReviewService.ClassifyProjectBatchesReadOnlyAsync</c> into one summary per
    /// configured table. <paramref name="pendingByTable"/> is keyed by table name (an
    /// <see cref="StringComparer.OrdinalIgnoreCase"/> lookup is used even for other comparers) and
    /// contains only the independent pending operations for that table; it is never mixed into the
    /// batch review counters. Batches are matched to a table by <see cref="RecoveryReviewBatch.TableName"/>
    /// (ordinal-ignore-case), the same field the recovery ledger filters on.
    /// </summary>
    public static IReadOnlyDictionary<string, RecoveryTableSummary> ProjectByTable(
        LetheWakeConfig config,
        IReadOnlyList<RecoveryReviewBatch> classifiedBatches,
        IReadOnlyDictionary<string, IReadOnlyList<PendingOperation>> pendingByTable)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(classifiedBatches);
        ArgumentNullException.ThrowIfNull(pendingByTable);

        var batchesByTable = new Dictionary<string, List<RecoveryReviewBatch>>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in classifiedBatches)
        {
            if (batch is null || string.IsNullOrWhiteSpace(batch.TableName))
            {
                continue;
            }

            if (!batchesByTable.TryGetValue(batch.TableName, out var list))
            {
                list = [];
                batchesByTable.Add(batch.TableName, list);
            }

            list.Add(batch);
        }

        var result = new Dictionary<string, RecoveryTableSummary>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in config.Tables)
        {
            batchesByTable.TryGetValue(table.Name, out var tableBatches);
            var batches = tableBatches ?? [];
            var pending = PendingFor(pendingByTable, table.Name);

            var verified = batches
                .Where(batch => batch.Outcome == RecoveryBatchOutcome.Verified)
                .ToArray();
            var pendingReviewCount = batches.Count(batch => batch.Status is "pending" or "unknown");
            var unknownCount = batches.Count(batch => batch.Status == "unknown");
            var conflictCount = batches.Count(batch => batch.Status == "conflict");
            var failedCount = batches.Count(batch => batch.Status == "failed");

            // RecoveryReviewBatch.ConfirmedRows is a non-nullable long whose value is only
            // established for a verified outcome. A non-positive value therefore means the
            // count was not established (the model has no separate presence flag); it is never
            // silently summed as zero rows. The verified count still includes the batch.
            var verifiedRowsUnknownCount = verified.Count(batch => batch.ConfirmedRows <= 0);
            var verifiedRowsKnown = verified
                .Where(batch => batch.ConfirmedRows > 0)
                .Sum(batch => batch.ConfirmedRows);

            var summary = new RecoveryTableSummary
            {
                ProjectName = config.ProjectName,
                TableName = table.Name,
                PipelineId = string.IsNullOrWhiteSpace(table.PipelineId) ? table.Name : table.PipelineId.Trim(),
                EvidenceStateVersion = EvidenceStateVersion(batches, pending),
                TotalBatches = batches.Count,
                VerifiedCount = verified.Length,
                // The local ledger stage is a separate fact from the evidence adjudication. This
                // counter is never used to rewrite LocalStage or to infer an outcome.
                ArchivedCount = batches.Count(batch => batch.LocalStage == BatchStage.Verified),
                VerifiedRows = verifiedRowsUnknownCount == 0
                    ? verifiedRowsKnown
                    : null,
                VerifiedRowsKnown = verifiedRowsKnown,
                VerifiedRowsUnknownCount = verifiedRowsUnknownCount,
                ExpectedRows = batches.Sum(batch => batch.ExpectedRows),
                PendingReviewCount = pendingReviewCount,
                // UnknownCount is a strict subset of PendingReviewCount, never added to it.
                UnknownCount = unknownCount,
                ConflictCount = conflictCount,
                FailedCount = failedCount,
                PendingOperationCount = pending.Count
            };
            result[table.Name] = summary;
        }

        return result;
    }

    /// <summary>
    /// Deterministic SHA-256 (lowercase hex) over the table's labelled evidence state and its
    /// pending operations. Input order never matters: batches are ordered by the frozen tuple
    /// (Label, LocalStage, EvidenceVersion, Outcome, ConfirmedRows), operations by Id.
    /// </summary>
    public static string EvidenceStateVersion(
        IEnumerable<RecoveryReviewBatch> batches,
        IEnumerable<PendingOperation> pendingOperations)
    {
        ArgumentNullException.ThrowIfNull(batches);
        ArgumentNullException.ThrowIfNull(pendingOperations);

        var orderedBatches = batches
            .OrderBy(batch => batch.Label, StringComparer.Ordinal)
            .ThenBy(batch => batch.LocalStage.ToString(), StringComparer.Ordinal)
            .ThenBy(batch => batch.EvidenceVersion, StringComparer.Ordinal)
            .ThenBy(batch => batch.Outcome.ToString(), StringComparer.Ordinal)
            .ThenBy(batch => batch.ConfirmedRows)
            .Select(batch => new
            {
                label = batch.Label,
                localStage = batch.LocalStage.ToString(),
                evidenceVersion = batch.EvidenceVersion,
                outcome = batch.Outcome.ToString(),
                confirmedRows = batch.ConfirmedRows
            })
            .ToArray();
        var orderedPending = pendingOperations
            .OrderBy(operation => operation.Id, StringComparer.Ordinal)
            .ThenBy(operation => operation.Kind.ToString(), StringComparer.Ordinal)
            .ThenBy(operation => operation.Name, StringComparer.Ordinal)
            .Select(operation => new
            {
                id = operation.Id,
                kind = operation.Kind.ToString(),
                name = operation.Name,
                state = operation.State.ToString(),
                operation
            })
            .ToArray();

        var canonical = new
        {
            formatVersion = 1,
            batches = orderedBatches,
            operations = orderedPending
        };
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(canonical)));
    }

    private static IReadOnlyList<PendingOperation> PendingFor(
        IReadOnlyDictionary<string, IReadOnlyList<PendingOperation>> pendingByTable,
        string tableName)
    {
        if (pendingByTable.TryGetValue(tableName, out var exact) && exact is not null)
        {
            return exact;
        }

        foreach (var entry in pendingByTable)
        {
            if (string.Equals(entry.Key, tableName, StringComparison.OrdinalIgnoreCase) && entry.Value is not null)
            {
                return entry.Value;
            }
        }

        return [];
    }
}
