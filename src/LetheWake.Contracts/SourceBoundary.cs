namespace LetheWake.Contracts;

/// <summary>
/// Captures a source-side replay boundary before any parallel full scan starts.
/// A source with no safe ordering token must reject an implicit starting point.
/// </summary>
public interface ISourceBoundary
{
    Task<SyncWatermark> CaptureBoundaryAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        CancellationToken ct);
}
