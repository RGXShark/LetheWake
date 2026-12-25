using LetheWake.Contracts;
using LetheWake.Core.Plugins;

namespace LetheWake.Core.Pipeline;

/// <summary>Transport acceptance only. This evidence is independent of content verification.</summary>
internal static class BatchDelivery
{
    internal static bool Accepts(StreamLoadResult receipt, string label, long rows, string target) =>
        receipt.State == LoadState.Visible && receipt.Label == label &&
        (receipt.TargetTable is null || receipt.TargetTable == target) &&
        receipt.LoadedRows == rows && receipt.FilteredRows == 0 &&
        (receipt.TotalRows is null || receipt.TotalRows == rows) && receipt.UnselectedRows is null or 0;

    internal static async Task<BatchTransportOutcome> SendAsync(IStreamLoader sink, DorisSinkConfig config,
        TableSyncConfig table, ReadOnlyMemory<byte> payload, string label, CompressionKind compression,
        string? temporary, CancellationToken ct)
    {
        if (sink is IDorisTransportDetailProvider detailed)
            return await detailed.WriteStreamLoadDetailedAsync(config, table, payload, label, compression, temporary, ct);
        return DorisBatchTarget.Legacy(await sink.WriteStreamLoadAsync(config, table, payload, label, compression, temporary, ct), BatchEvidenceSource.PutResponse);
    }
}
