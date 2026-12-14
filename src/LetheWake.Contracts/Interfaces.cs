namespace LetheWake.Contracts;

public interface ISourceAdapter
{
    SourceKind Kind { get; }

    Task TestConnectionAsync(SourceConnectionConfig connection, CancellationToken ct);

    /// <summary>
    /// Introspects column metadata, primary keys, and deterministic schema fingerprint without raw caller SQL.
    /// </summary>
    Task<TableSchema> DescribeTableAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        CancellationToken ct);

    Task<IReadOnlyList<SplitSpec>> PlanFullSplitsAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        CancellationToken ct);

    IAsyncEnumerable<RowRecord> ReadSplitAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SplitSpec split,
        CancellationToken ct);

    IAsyncEnumerable<RowRecord> ReadIncrementalAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SyncWatermark? watermark,
        CancellationToken ct);

    IAsyncEnumerable<RowRecord> ReadPartitionAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        DateOnly partitionDay,
        CancellationToken ct);

    Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        DateOnly fromDay,
        DateOnly toDay,
        CancellationToken ct);

    /// <summary>
    /// Optional post-commit hook for sources that maintain explicit change queues (such as Oracle MLOG$_).
    /// </summary>
    Task AcknowledgeWatermarkAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SyncWatermark watermark,
        CancellationToken ct);
}

public interface IStreamLoader
{
    Task TestConnectionAsync(DorisSinkConfig sink, CancellationToken ct);

    Task<StreamLoadResult> WriteStreamLoadAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        ReadOnlyMemory<byte> payload,
        string label,
        CompressionKind compression,
        string? temporaryPartitionName,
        CancellationToken ct);

}

public interface IPartitionManager : IDorisRecovery
{
    Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        DateOnly fromDay,
        DateOnly toDay,
        CancellationToken ct);

    Task<string> CreateTemporaryPartitionAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        DateOnly partitionDay,
        CancellationToken ct);

    Task ReplacePartitionWithTemporaryAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        DateOnly partitionDay,
        string temporaryPartitionName,
        CancellationToken ct);

    Task DropTemporaryPartitionIfExistsAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        string temporaryPartitionName,
        CancellationToken ct);

}

public interface IWideTableManager
{
    Task RefreshMaterializedViewsAsync(
        DorisSinkConfig sink,
        IReadOnlyList<string> materializedViews,
        CancellationToken ct);

    Task<IReadOnlyList<DorisMaterializedViewStatus>> ListMaterializedViewsAsync(
        DorisSinkConfig sink,
        CancellationToken ct);

    Task ExecuteWideTableCommandAsync(
        DorisSinkConfig sink,
        WideTableConfig definition,
        CancellationToken ct);

    Task DropMaterializedViewIfExistsAsync(
        DorisSinkConfig sink,
        string materializedViewName,
        CancellationToken ct);

    Task<WideTablePreviewResult> PreviewWideTableAsync(
        DorisSinkConfig sink,
        string wideTableName,
        int limit,
        CancellationToken ct);
}

public interface IDorisSink : IStreamLoader, IPartitionManager, IWideTableManager
{
}

public interface IStateStore
{
    Task InitializeAsync(CancellationToken ct);

    /// <summary>
    /// Acquires a non-blocking exclusive lock for a single table. Returns null if another run holds the lock.
    /// </summary>
    ValueTask<IAsyncDisposable?> TryAcquireTableLockAsync(
        string projectName,
        string tableName,
        CancellationToken ct);

    Task<SyncWatermark?> GetWatermarkAsync(string projectName, string tableName, CancellationToken ct);

    Task<IReadOnlyList<StoredWatermarkEntry>> GetAllWatermarksAsync(string projectName, CancellationToken ct);

    Task SaveWatermarkAsync(string projectName, string tableName, SyncWatermark watermark, CancellationToken ct);

    Task SaveSyncReportAsync(SyncRunReport report, CancellationToken ct);

    Task SaveInspectionReportAsync(InspectionReport report, CancellationToken ct);

    Task<IReadOnlyList<SyncRunReport>> GetRecentSyncReportsAsync(string? tableName, int limit, CancellationToken ct);

    Task<IReadOnlyList<InspectionReport>> GetRecentInspectionReportsAsync(string? tableName, int limit, CancellationToken ct);

    Task SaveWideTableReportAsync(WideTableRunReport report, CancellationToken ct);

    Task<IReadOnlyList<WideTableRunReport>> GetRecentWideTableReportsAsync(string? wideTableName, int limit, CancellationToken ct);
}

public interface IAlertNotifier
{
    Task SendAsync(AlertConfig config, AlertNotification notification, CancellationToken ct);
}

public interface IDiagnosticLog
{
    void Info(string message);
    void Error(string message, Exception? exception = null);
}

/// <summary>
/// Decoupled liveness boundary between the sync daemon (writer) and the out-of-process watchdog (reader).
/// </summary>
public interface IHeartbeatStore
{
    Task WriteAsync(DaemonHeartbeat heartbeat, CancellationToken ct);
    Task<DaemonHeartbeat?> TryReadAsync(CancellationToken ct);
}

/// <summary>
/// Primary control-plane contract for standalone CLI/daemon, Web console, or external host integration.
/// </summary>
public interface ISyncEngineService
{
    Task<TableSchema> DescribeTableAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        CancellationToken ct);

    Task<PreviewReport> PreviewTableAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        int limit,
        CancellationToken ct);

    Task<SyncRunReport> RunTableSyncAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        SyncMode mode,
        CancellationToken ct);

    Task<InspectionReport> RunInspectionAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        bool? autoHealOverride,
        CancellationToken ct);

    /// <summary>
    /// Atomically rebuilds a single daily partition in Doris using a temporary partition swap.
    /// </summary>
    Task<SyncRunReport> RebuildPartitionAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        DateOnly partitionDay,
        CancellationToken ct);

    Task RefreshMaterializedViewsAsync(
        LetheWakeConfig config,
        IReadOnlyList<string> materializedViews,
        CancellationToken ct);

    Task<IReadOnlyList<DorisMaterializedViewStatus>> ListDorisMaterializedViewsAsync(
        LetheWakeConfig config,
        CancellationToken ct);

    Task<WideTableRunReport> DeployWideTableAsync(
        LetheWakeConfig config,
        WideTableConfig wideTable,
        bool recreate,
        CancellationToken ct);

    Task<WideTableRunReport> ExecuteWideTableAsync(
        LetheWakeConfig config,
        WideTableConfig wideTable,
        CancellationToken ct);

    Task<WideTablePreviewResult> PreviewWideTableAsync(
        LetheWakeConfig config,
        WideTableConfig wideTable,
        int limit,
        CancellationToken ct);
}
