using LetheWake.Contracts;

namespace LetheWake.Core.Plugins;

/// <summary>
/// 03-B adapter detail seam. The shared DTO is the frozen
/// <see cref="BatchTransportOutcome"/> in Contracts; this interface only lets Core (which
/// cannot reference the Doris adapter) call the adapter's detailed entry point with its
/// bound config/table. There is no duplicate transport DTO here.
/// </summary>
public interface IDorisTransportDetailProvider
{
    Task<BatchTransportOutcome> WriteStreamLoadDetailedAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        ReadOnlyMemory<byte> payload,
        string label,
        CompressionKind compression,
        string? temporaryPartitionName,
        CancellationToken ct);

    Task<BatchTransportOutcome> QueryLoadDetailedAsync(
        DorisSinkConfig sink,
        string label,
        CancellationToken ct);
}

/// <summary>Pure evidence predicates shared by the Doris adapter and the batch target.</summary>
public static class DorisTransportEvidenceRules
{
    /// <summary>
    /// All key counters were observed and are internally consistent: visible, filtered=0,
    /// unselected null/0, and when TotalRows is present it equals loaded+filtered+unselected.
    /// Null means "not observed" and never satisfies any count predicate.
    /// </summary>
    public static bool CountsObserved(StreamLoadResult receipt)
    {
        if (receipt.State != LoadState.Visible || receipt.LoadedRows is not { } loaded ||
            receipt.FilteredRows is not { } filtered || filtered != 0 || receipt.UnselectedRows is not (null or 0))
        {
            return false;
        }

        return receipt.TotalRows is not { } total || total == loaded + filtered;
    }

    /// <summary>Frozen-contract definition: complete observed counts match the batch's expected range.</summary>
    public static bool MatchesExpected(StreamLoadResult receipt, long expectedRows) =>
        receipt.State == LoadState.Visible && CountsObserved(receipt) &&
        receipt.LoadedRows == expectedRows &&
        (receipt.TotalRows is null || receipt.TotalRows == expectedRows) &&
        receipt.UnselectedRows is null or 0;
}