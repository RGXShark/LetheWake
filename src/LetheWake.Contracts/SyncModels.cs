namespace LetheWake.Contracts;

public enum SourceKind
{
    Oracle,
    MySql
}

public enum SyncMode
{
    Full,
    Incremental,
    PartitionRebuild
}

public enum IncrementalStrategy
{
    UpdateTime,
    OracleMlog
}

public enum CompressionKind
{
    None,
    Gzip,
    Zstd
}

public enum AlertChannelKind
{
    None,
    GenericWebhook,
    WeCom,
    DingTalk,
    Feishu
}

public enum WatchdogHealthStatus
{
    Healthy,
    MissingHeartbeat,
    DaemonCrashed,
    ProcessExited,
    HeartbeatStale,
    ConsecutiveFailures
}

public enum WideTableKind
{
    AsyncMv,
    SqlScript
}

public enum RowOperation : byte
{
    Upsert = 0,
    Delete = 1
}

public enum CanonicalType
{
    String,
    Boolean,
    Int32,
    Int64,
    Decimal,
    Double,
    Date,
    DateTime,
    Binary
}

public sealed record ColumnSchema(
    string Name,
    CanonicalType CanonicalType,
    string NativeType,
    bool Nullable,
    int? Precision = null,
    int? Scale = null,
    int? MaxLength = null,
    bool IsPrimaryKey = false);

public sealed record TableSchema(
    string? SchemaName,
    string TableName,
    IReadOnlyList<ColumnSchema> Columns,
    string Fingerprint);

public sealed record SqlParam(string Name, object? Value);

public sealed record SqlStatement(string Sql, IReadOnlyList<SqlParam> Parameters);

/// <summary>
/// Strongly-typed split and query specification — callers never pass raw SQL strings across boundaries.
/// </summary>
public abstract record SplitSpec(string SplitId);

public sealed record FullScanSplit(string SplitId) : SplitSpec(SplitId);

public sealed record OracleRowIdRangeSplit(
    string SplitId,
    string StartRowId,
    string EndRowId) : SplitSpec(SplitId);

public sealed record NumericRangeSplit(
    string SplitId,
    string ColumnName,
    long StartInclusive,
    long EndInclusive) : SplitSpec(SplitId);

public sealed record TimeRangeSplit(
    string SplitId,
    string ColumnName,
    DateTime StartInclusive,
    DateTime EndExclusive) : SplitSpec(SplitId);

public sealed record UpdateTimeSinceSplit(
    string SplitId,
    string ColumnName,
    DateTime SinceInclusive) : SplitSpec(SplitId);

public sealed record OracleMlogSinceSplit(
    string SplitId,
    string MlogTableName,
    IReadOnlyList<string> PrimaryKeys,
    long LastSequenceExclusive,
    int? MaxRows = null) : SplitSpec(SplitId);

public sealed record PreviewLimitSplit(
    string SplitId,
    int Limit) : SplitSpec(SplitId);

public sealed record LetheWakeConfig
{
    public string ProjectName { get; init; } = "lethewake";
    /// <summary>
    /// Optional UI/CLI display language (e.g. "zh-CN", "en-US"). Falls back to LETHEWAKE_LANG or OS culture.
    /// </summary>
    public string? Language { get; init; }
    public string StateDbPath { get; init; } = "lethewake.state.db";
    public Dictionary<string, SourceConnectionConfig> Sources { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public DorisSinkConfig Doris { get; init; } = new();
    public List<TableSyncConfig> Tables { get; init; } = [];
    /// <summary>
    /// Doris-side wide tables (Async Materialized Views or multi-step Doris ELT SQL scripts) orchestrated by LetheWake.
    /// All computation runs inside Apache Doris 4.x, never in LetheWake memory.
    /// </summary>
    public List<WideTableConfig> WideTables { get; init; } = [];
    public InspectionConfig Inspection { get; init; } = new();
    public AlertConfig Alerts { get; init; } = new();
    public LoggingConfig Logging { get; init; } = new();
    public WatchdogConfig Watchdog { get; init; } = new();
}

public sealed record SourceConnectionConfig
{
    public SourceKind Kind { get; init; } = SourceKind.Oracle;
    public string ConnectionString { get; init; } = string.Empty;
    /// <summary>
    /// Optional environment variable name supplying the connection string (preferred over plaintext ConnectionString).
    /// </summary>
    public string? ConnectionStringEnv { get; init; }
    public int FetchSizeBytes { get; init; } = 4 * 1024 * 1024;
    public int CommandTimeoutSeconds { get; init; } = 300;
}

public sealed record DorisSinkConfig
{
    public string FeHttpEndpoints { get; init; } = "http://127.0.0.1:8030";
    public string? BeHttpEndpoints { get; init; }
    public bool DirectToBe { get; init; }
    public string QueryHost { get; init; } = "127.0.0.1";
    public int QueryPort { get; init; } = 9030;
    public string Database { get; init; } = string.Empty;
    public string Username { get; init; } = "root";
    public string? UsernameEnv { get; init; }
    public string Password { get; init; } = string.Empty;
    public string? PasswordEnv { get; init; }
    public CompressionKind Compression { get; init; } = CompressionKind.Zstd;
    public int MaxRetries { get; init; } = 3;
    public int HttpTimeoutSeconds { get; init; } = 300;
}

public sealed record TableSyncConfig
{
    public string Name { get; init; } = string.Empty;
    public string SourceName { get; init; } = string.Empty;
    public string? SourceSchema { get; init; }
    public string SourceTable { get; init; } = string.Empty;
    public string TargetTable { get; init; } = string.Empty;
    /// <summary>
    /// Optional explicit column list. When empty, LetheWake auto-discovers columns via DescribeTableAsync.
    /// </summary>
    public List<string> Columns { get; init; } = [];
    public List<string> PrimaryKeys { get; init; } = [];
    /// <summary>
    /// Optional pinned SHA-256 schema fingerprint (from `lethewake describe`). When set, sync aborts on schema drift.
    /// </summary>
    public string? ExpectedSchemaFingerprint { get; init; }
    public string? PartitionColumn { get; init; }
    public string? UpdateTimeColumn { get; init; }
    public IncrementalStrategy IncrementalStrategy { get; init; } = IncrementalStrategy.UpdateTime;
    public string? OracleMlogTable { get; init; }
    public bool PurgeOracleMlogAfterSync { get; init; }
    /// <summary>
    /// Optional upper bound on rows fetched per Oracle MLOG$_ incremental cycle to bound memory/undo usage.
    /// </summary>
    public int? MlogMaxBatchRows { get; init; } = 200_000;
    public string? ChecksumNumericColumn { get; init; }
    /// <summary>
    /// Optional multi-column list for cross-database MD5-32bit commutative hash checksums (ideal for tables without numeric columns).
    /// </summary>
    public List<string> ChecksumColumns { get; init; } = [];
    public int Parallelism { get; init; } = 4;
    /// <summary>
    /// Concurrent Doris Stream Load HTTP PUT writers for Full/PartitionRebuild loads (Incremental MLOG always uses 1 to preserve order).
    /// </summary>
    public int WriteParallelism { get; init; } = 2;
    public int BatchRowCount { get; init; } = 50_000;
    public int MaxBatchBytes { get; init; } = 32 * 1024 * 1024;
    public int LookbackSeconds { get; init; } = 120;
    public List<string> DownstreamMaterializedViews { get; init; } = [];
}

/// <summary>
/// Declarative Doris 4.x wide-table definition orchestrated by LetheWake (Async MV or Doris-side SQL script).
/// </summary>
public sealed record WideTableConfig
{
    public string Name { get; init; } = string.Empty;
    public WideTableKind Kind { get; init; } = WideTableKind.AsyncMv;
    public string? Description { get; init; }
    /// <summary>
    /// Upstream LetheWake base table names whose sync/heal automatically triggers this wide table.
    /// </summary>
    public List<string> UpstreamTables { get; init; } = [];
    /// <summary>
    /// Optional partition column for Doris Async Materialized View (e.g. CREATE_DAY).
    /// </summary>
    public string? PartitionColumn { get; init; }
    /// <summary>
    /// Optional hash distribution column (e.g. ORDER_ID). Omit to use RANDOM distribution.
    /// </summary>
    public string? DistributedByColumn { get; init; }
    public int GracePeriodSeconds { get; init; } = 60;
    /// <summary>
    /// For AsyncMv: the SELECT ... query body. For SqlScript: semicolon-separated Doris ELT SQL statements.
    /// </summary>
    public string QuerySql { get; init; } = string.Empty;
}

public sealed record InspectionConfig
{
    public int HotWindowDays { get; init; } = 7;
    public bool AutoHealOnMismatch { get; init; } = true;
    public bool RefreshMvAfterHeal { get; init; } = true;
}

public sealed record AlertConfig
{
    public AlertChannelKind Channel { get; init; } = AlertChannelKind.None;
    public string? WebhookUrl { get; init; }
    public string? WebhookUrlEnv { get; init; }
    public bool NotifyOnSyncFailure { get; init; } = true;
    public bool NotifyOnInspectionMismatch { get; init; } = true;
}

public sealed record LoggingConfig
{
    public string? LogDirectory { get; init; }
    public long MaxFileBytes { get; init; } = 10 * 1024 * 1024;
    public int RetainedFiles { get; init; } = 10;
}

/// <summary>
/// Out-of-process watchdog configuration shared via config file only; never couples watchdog runtime to the main sync process.
/// </summary>
public sealed record WatchdogConfig
{
    public string? HeartbeatFilePath { get; init; }
    public string? WatchdogStateFilePath { get; init; }
    public int StaleThresholdSeconds { get; init; } = 300;
    public int RepeatAlertIntervalSeconds { get; init; } = 600;
    public bool CheckProcessAlive { get; init; } = true;
    public bool NotifyOnRecovery { get; init; } = true;
    public string? DeadMansSwitchUrl { get; init; }
    public string? DeadMansSwitchUrlEnv { get; init; }
}

public sealed record RowRecord(
    object?[] Values,
    RowOperation Operation = RowOperation.Upsert,
    DateTimeOffset? WatermarkTime = null,
    long? WatermarkSequence = null);

public sealed record SyncWatermark(
    DateTimeOffset? LastUpdateTime,
    long? LastSequence,
    DateTimeOffset UpdatedAtUtc,
    string? SchemaFingerprint = null);

public sealed record StoredWatermarkEntry(
    string ProjectName,
    string TableName,
    SyncWatermark Watermark);

public sealed record PreviewRow(
    long RowNumber,
    object?[] RawValues,
    string EncodedPayload);

public sealed record PreviewReport(
    string TableName,
    string SchemaFingerprint,
    IReadOnlyList<string> Columns,
    IReadOnlyList<PreviewRow> Rows);

public sealed record StreamLoadResult(
    string Label,
    string Status,
    long LoadedRows,
    long FilteredRows,
    long LoadBytes,
    string? Message);

public sealed record PartitionFingerprint(
    DateOnly PartitionDay,
    long RowCount,
    decimal? NumericChecksum,
    long? HashChecksum = null);

public sealed record PartitionDiff(
    DateOnly PartitionDay,
    long SourceRowCount,
    long TargetRowCount,
    decimal? SourceChecksum,
    decimal? TargetChecksum,
    string Reason,
    long? SourceHashChecksum = null,
    long? TargetHashChecksum = null);

public sealed record SyncRunReport(
    string TableName,
    SyncMode Mode,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset FinishedAtUtc,
    long RowsRead,
    long RowsLoaded,
    int BatchesSent,
    long BytesSent,
    bool Succeeded,
    string? ErrorMessage = null);

public sealed record InspectionReport(
    string TableName,
    DateOnly FromDay,
    DateOnly ToDay,
    DateTimeOffset CheckedAtUtc,
    IReadOnlyList<PartitionDiff> Mismatches,
    IReadOnlyList<DateOnly> HealedPartitions,
    bool Succeeded,
    string? ErrorMessage = null);

public sealed record AlertNotification(
    string Severity,
    string Code,
    string Title,
    string Body,
    DateTimeOffset OccurredAtUtc);

/// <summary>
/// Lightweight file-backed liveness snapshot written atomically by the sync daemon and read independently by LetheWake.Host.Watchdog.
/// </summary>
public sealed record DaemonHeartbeat(
    string ProjectName,
    int ProcessId,
    string MachineName,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset LastBeatUtc,
    string State,
    long CycleCount,
    int ConsecutiveFailures,
    string? LastError,
    int IntervalSeconds);

/// <summary>
/// Persistent state owned exclusively by the independent watchdog process to drive repeat-alert cadence and recovery detection.
/// </summary>
public sealed record WatchdogMonitorState(
    bool ActiveIncident,
    string? LastIncidentCode,
    DateTimeOffset? FirstDetectedUtc,
    DateTimeOffset? LastAlertSentUtc,
    int AlertCount);

public sealed record WatchdogEvaluation(
    WatchdogHealthStatus Status,
    string Code,
    string Detail,
    bool ShouldSendAlert,
    bool IsRecovery,
    bool ShouldPingDeadMansSwitch,
    WatchdogMonitorState NextState);

public sealed record DorisMaterializedViewStatus(
    string Name,
    string Database,
    string State,
    bool SyncWithBaseTable,
    string RefreshType,
    string? LastRefreshState,
    string? LastRefreshTime,
    string? LastRefreshDuration,
    string? ErrorMessage);

public sealed record WideTableRunReport(
    string WideTableName,
    string Action,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset FinishedAtUtc,
    bool Succeeded,
    string? Message = null,
    string? ErrorMessage = null);

public sealed record WideTablePreviewResult(
    string WideTableName,
    IReadOnlyList<string> Columns,
    IReadOnlyList<object?[]> Rows);
