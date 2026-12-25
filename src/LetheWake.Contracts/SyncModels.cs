using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LetheWake.Contracts.Plugins.V1;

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
    ConsecutiveFailures,
    TaskStalled,
    ConfigurationRejected,
    RestartRequired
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
    [JsonIgnore]
    public JsonObject? DocumentV2 { get; init; }
    [JsonIgnore]
    public JsonObject? DocumentV1 { get; init; }
    [JsonIgnore]
    public Dictionary<string, PluginConnection> Connections { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public ResourceLimits Limits { get; init; } = new();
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
    [JsonIgnore] public string? CredentialOwner { get; init; }
    public string? InstanceId { get; init; }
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
    [JsonIgnore] public string? CredentialOwner { get; init; }
    public string? ClusterId { get; init; }
    public bool ReadStreamLoadHistory { get; init; }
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
    /// <summary>
    /// Optional run-level compression selection mode (append-only). <c>null</c> keeps the legacy explicit behavior
    /// of <see cref="Compression"/> for old configurations; <see cref="CompressionSelectionMode.Auto"/> asks for a
    /// run-level negotiated, positively verified algorithm. Existing enum values and defaults are unchanged.
    /// </summary>
    public CompressionSelectionMode? CompressionMode { get; init; }
    public int MaxRetries { get; init; } = 3;
    public int HttpTimeoutSeconds { get; init; } = 300;
}

public sealed record TableSyncConfig
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VerificationPolicy? Verification { get; init; }
    [JsonIgnore]
    public string? TargetName { get; init; }
    [JsonIgnore]
    public string? StrategyId { get; init; }
    [JsonIgnore]
    public List<TransformSpec> Transforms { get; init; } = [];
    public string? PipelineId { get; init; }
    public InitializationMode Initialization { get; init; } = InitializationMode.RequireFull;
    public DateTimeOffset? InitialTime { get; init; }
    public long? InitialSequence { get; init; }
    public string? LegacyMappingHash { get; init; }
    public bool DedicatedOracleMlog { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public TableSchema? ResolvedSchema { get; init; }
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
    /// <summary>
    /// Optional explicit per-column mapping decisions (append-only W3). An empty list is the legacy
    /// behaviour and is omitted from typed V1 JSON/migration; a non-empty list participates in the
    /// protected mapping hash in canonical SourceColumn order.
    /// </summary>
    public List<MappingOverride> MappingOverrides { get; init; } = [];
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
    public DateOnly? ColdStartDay { get; init; }
    public int ColdDaysPerRun { get; init; } = 1;
    public int HotWindowDays { get; init; } = 7;
    // Keep partition replacement opt-in for new installations.
    public bool AutoHealOnMismatch { get; init; }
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
    public int HeartbeatIntervalSeconds { get; init; } = 10;
    public int ProgressTimeoutSeconds { get; init; } = 600;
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
    string? SchemaFingerprint = null,
    long? AcknowledgeAfterSequence = null,
    DateTimeOffset? InitialFloor = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Position { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousPosition { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OutputFingerprint { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ObservedMinSequence { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ObservedMaxSequence { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ObservedRowCount { get; init; }
}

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
    long? LoadedRows,
    long? FilteredRows,
    long LoadBytes,
    string? Message,
    LoadState? Confirmation = null,
    string? ExistingJobStatus = null,
    string? ConfirmedBy = null,
    long? TotalRows = null,
    long? UnselectedRows = null,
    string? TargetTable = null)
{
    // A status-only lookup cannot tell whether zero rows or an unknown number were loaded.
    public LoadState State => Confirmation ?? Status.ToUpperInvariant() switch
    {
        "SUCCESS" => LoadState.Visible,
        "FAIL" or "ABORTED" => LoadState.Failed,
        "PUBLISH TIMEOUT" => LoadState.Committed,
        _ => LoadState.Pending
    };
}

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
    string? ErrorMessage = null)
{
    public long RowsSkippedByTransform { get; init; }
    public long RowsEmitted { get; init; } = RowsLoaded;
    // V1 compatibility: this counts accepted load receipts, not reconciled rows.
    public long RowsVerified => RowsLoaded;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VerificationOutcome? Verification { get; init; }
    public string? DecisionDigest { get; init; }
}

public sealed record InspectionReport(
    string TableName,
    DateOnly FromDay,
    DateOnly ToDay,
    DateTimeOffset CheckedAtUtc,
    IReadOnlyList<PartitionDiff> Mismatches,
    IReadOnlyList<DateOnly> HealedPartitions,
    bool Succeeded,
    string? ErrorMessage = null,
    bool Skipped = false,
    IReadOnlyList<DateOnly>? VerifiedPartitions = null,
    bool IsCold = false,
    InspectionReport? ColdReport = null);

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
    int IntervalSeconds,
    string? ConfigVersion = null,
    string? ConfigReloadError = null,
    bool RestartRequired = false,
    string? ActiveTable = null,
    string? ActiveStage = null,
    DateTimeOffset? LastProgressUtc = null,
    long ProgressRows = 0,
    IReadOnlyList<DaemonTableProgress>? ProgressByTable = null,
    string? RequestedConfigVersion = null)
{
    public string? CatalogVersion { get; init; }
    public bool? CredentialsReady { get; init; }
}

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
