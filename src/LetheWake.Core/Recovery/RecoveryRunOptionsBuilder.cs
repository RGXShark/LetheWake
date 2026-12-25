using LetheWake.Contracts;
using LetheWake.Core.Pipeline;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;

namespace LetheWake.Core.Recovery;

/// <summary>
/// W1-01 end-to-end wiring helper: builds the per-run <see cref="TransferRunOptions"/> for a pipeline
/// from the trusted <see cref="ExecutionPlanBinding"/> and the optional ambient options
/// (<see cref="TransferRunOptions.Use"/>). An ambient Trace/DrainBudget/custom coordinator is always
/// preserved; a missing ExecutionBinding is filled from the trusted binding; and when the store
/// exposes the W1 atomic evidence capability and no coordinator was supplied, 05-C2's
/// <see cref="RecoveryCoordinationService"/> is injected together with a real read-only target query.
/// </summary>
internal static class RecoveryRunOptionsBuilder
{
    public static TransferRunOptions Build(
        ExecutionPlanBinding trustedBinding, IRecoveryStore journal, IBatchTarget target, int maxScanQueries = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(trustedBinding);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(target);

        var ambient = TransferRunOptions.Current;
        if (ambient is not null)
        {
            // An explicit ambient scope is the caller's (test) configuration: honor it exactly.
            // In particular a binding-without-coordinator run exercises the executor's own atomic
            // evidence-commit path — do not override it by injecting 05-C2's coordinator.
            // A custom coordinator supplied without an explicit binding is a deliberate
            // misconfiguration: leave it so the pipeline rejects it (execution_snapshot_required)
            // instead of silently repairing it here.
            if (ambient.RecoveryCoordinator is not null && ambient.ExecutionBinding is null) return ambient;
            return ambient.ExecutionBinding is null
                ? ambient with { ExecutionBinding = trustedBinding }
                : ambient;
        }

        var options = TransferRunOptions.Default with { ExecutionBinding = trustedBinding };
        if (journal is IBatchEvidenceCommitter)
        {
            var queryTarget = target;
            options = options with
            {
                RecoveryCoordinator = new RecoveryCoordinationService(
                    journal, trustedBinding,
                    maxScanQueries: maxScanQueries,
                    labelQuery: (label, token) => QueryEvidenceAsync(queryTarget, label, token))
            };
        }

        return options;
    }

    /// <summary>One real read-only label query on the actual target. Never writes anything.</summary>
    public static async Task<BatchTransportOutcome> QueryEvidenceAsync(
        IBatchTarget target, string label, CancellationToken ct)
    {
        if (target is IEvidenceAwareBatchSink evidenceAware)
        {
            return await evidenceAware.QueryWithEvidenceAsync(label, ct).ConfigureAwait(false);
        }

        var response = await target.QueryAsync(label, ct).ConfigureAwait(false);
        var receipt = response.Receipt;
        var rows = receipt.LoadedRows.HasValue || receipt.FilteredRows.HasValue ||
                   receipt.TotalRows.HasValue || receipt.UnselectedRows.HasValue
            ? new BatchRowCounts
            {
                LoadedRows = receipt.LoadedRows,
                FilteredRows = receipt.FilteredRows,
                TotalRows = receipt.TotalRows,
                UnselectedRows = receipt.UnselectedRows
            }
            : null;
        return new BatchTransportOutcome
        {
            Receipt = receipt,
            RemoteStateRaw = receipt.Status,
            Rows = rows,
            TransactionId = response.Evidence?.TransactionId,
            Source = BatchEvidenceSource.LoadStateQuery,
            IsAmbiguous = receipt.State is LoadState.Pending or LoadState.Committed,
            FormatVersion = 1
        };
    }
}
