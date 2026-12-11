using System.Text;
using System.Threading.Channels;
using LetheWake.Contracts;
using LetheWake.Core.Localization;
using LetheWake.Core.Translation;

namespace LetheWake.Core;

public sealed class SyncEngineService : ISyncEngineService
{
    private readonly IReadOnlyDictionary<SourceKind, ISourceAdapter> _sources;
    private readonly IDorisSink _dorisSink;
    private readonly IStateStore _stateStore;
    private readonly IAlertNotifier? _alertNotifier;
    private readonly IDiagnosticLog? _diagnosticLog;

    public SyncEngineService(
        IEnumerable<ISourceAdapter> sources,
        IDorisSink dorisSink,
        IStateStore stateStore,
        IAlertNotifier? alertNotifier = null,
        IDiagnosticLog? diagnosticLog = null)
    {
        _sources = sources.ToDictionary(s => s.Kind);
        _dorisSink = dorisSink;
        _stateStore = stateStore;
        _alertNotifier = alertNotifier;
        _diagnosticLog = diagnosticLog;
    }

    public Task<TableSchema> DescribeTableAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        CancellationToken ct)
    {
        var sourceConfig = ResolveSourceConfig(config, table);
        var adapter = ResolveAdapter(sourceConfig.Kind);
        return adapter.DescribeTableAsync(sourceConfig, table, ct);
    }

    public async Task<PreviewReport> PreviewTableAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        int limit,
        CancellationToken ct)
    {
        var boundedLimit = Math.Clamp(limit, 1, 200);
        var sourceConfig = ResolveSourceConfig(config, table);
        var adapter = ResolveAdapter(sourceConfig.Kind);

        var (resolvedTable, schema) = await ResolveAndVerifySchemaAsync(adapter, sourceConfig, table, previousFingerprint: null, ct);
        var split = new PreviewLimitSplit("preview", boundedLimit);

        var encoder = new DorisRowEncoder(initialCapacity: 4096);
        var rows = new List<PreviewRow>(boundedLimit);
        long rowNum = 0;

        await foreach (var row in adapter.ReadSplitAsync(sourceConfig, resolvedTable, split, ct).WithCancellation(ct))
        {
            rowNum++;
            encoder.Reset();
            encoder.AppendRow(row);
            var encoded = Encoding.UTF8.GetString(encoder.BuildPayload(CompressionKind.None));
            rows.Add(new PreviewRow(rowNum, row.Values, encoded));
            if (rows.Count >= boundedLimit)
            {
                break;
            }
        }

        return new PreviewReport(
            resolvedTable.Name,
            schema?.Fingerprint ?? string.Empty,
            resolvedTable.Columns,
            rows);
    }

    public async Task<SyncRunReport> RunTableSyncAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        SyncMode mode,
        CancellationToken ct)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var sourceConfig = ResolveSourceConfig(config, table);
        var adapter = ResolveAdapter(sourceConfig.Kind);

        await _stateStore.InitializeAsync(ct);

        await using var tableLock = await _stateStore.TryAcquireTableLockAsync(config.ProjectName, table.Name, ct);
        if (tableLock is null)
        {
            return new SyncRunReport(
                table.Name,
                mode,
                startedAt,
                DateTimeOffset.UtcNow,
                0,
                0,
                0,
                0,
                Succeeded: false,
                ErrorMessage: $"target_busy: another LetheWake run is currently active for table '{table.Name}'.");
        }

        long rowsRead = 0;
        long rowsLoaded = 0;
        int batchesSent = 0;
        long bytesSent = 0;

        try
        {
            var currentWatermark = await _stateStore.GetWatermarkAsync(config.ProjectName, table.Name, ct);
            var (resolvedTable, discoveredSchema) = await ResolveAndVerifySchemaAsync(
                adapter, sourceConfig, table, currentWatermark?.SchemaFingerprint, ct);

            var runToken = startedAt.ToString("yyyyMMddHHmmssfff");
            SyncWatermark? nextWatermark = null;

            if (mode == SyncMode.Full)
            {
                var splits = await adapter.PlanFullSplitsAsync(sourceConfig, resolvedTable, ct);
                var writeParallelism = Math.Max(1, resolvedTable.WriteParallelism);

                var result = await StreamSplitsToDorisAsync(
                    config.Doris,
                    resolvedTable,
                    splits,
                    (split, token) => adapter.ReadSplitAsync(sourceConfig, resolvedTable, split, token),
                    runToken,
                    temporaryPartitionName: null,
                    writeParallelism,
                    ct);

                rowsRead = result.RowsRead;
                rowsLoaded = result.RowsLoaded;
                batchesSent = result.BatchesSent;
                bytesSent = result.BytesSent;
                nextWatermark = AttachFingerprint(result.ObservedWatermark, discoveredSchema?.Fingerprint);
            }
            else if (mode == SyncMode.Incremental)
            {
                SplitSpec singleSplit = new FullScanSplit("incremental");
                // Keep MLOG incremental single-writer to preserve strict sequence order of deletes/upserts.
                var writeParallelism = resolvedTable.IncrementalStrategy == IncrementalStrategy.OracleMlog
                    ? 1
                    : Math.Max(1, resolvedTable.WriteParallelism);

                var result = await StreamSplitsToDorisAsync(
                    config.Doris,
                    resolvedTable,
                    [singleSplit],
                    (_, token) => adapter.ReadIncrementalAsync(sourceConfig, resolvedTable, currentWatermark, token),
                    runToken,
                    temporaryPartitionName: null,
                    writeParallelism,
                    ct);

                rowsRead = result.RowsRead;
                rowsLoaded = result.RowsLoaded;
                batchesSent = result.BatchesSent;
                bytesSent = result.BytesSent;
                nextWatermark = AttachFingerprint(
                    MergeWatermark(currentWatermark, result.ObservedWatermark),
                    discoveredSchema?.Fingerprint);
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Use RebuildPartitionAsync for partition rebuilds.");
            }

            if (nextWatermark is not null)
            {
                await _stateStore.SaveWatermarkAsync(config.ProjectName, resolvedTable.Name, nextWatermark, ct);
                if (mode == SyncMode.Incremental)
                {
                    await adapter.AcknowledgeWatermarkAsync(sourceConfig, resolvedTable, nextWatermark, ct);
                }
            }

            if (rowsLoaded > 0)
            {
                await TriggerDownstreamWideTablesAsync(config, resolvedTable, ct);
            }

            var report = new SyncRunReport(
                resolvedTable.Name,
                mode,
                startedAt,
                DateTimeOffset.UtcNow,
                rowsRead,
                rowsLoaded,
                batchesSent,
                bytesSent,
                Succeeded: true);

            await _stateStore.SaveSyncReportAsync(report, ct);
            return report;
        }
        catch (Exception ex)
        {
            var report = new SyncRunReport(
                table.Name,
                mode,
                startedAt,
                DateTimeOffset.UtcNow,
                rowsRead,
                rowsLoaded,
                batchesSent,
                bytesSent,
                Succeeded: false,
                ErrorMessage: ex.Message);

            _diagnosticLog?.Error($"Sync failed for table '{table.Name}' (mode={mode}).", ex);
            await _stateStore.SaveSyncReportAsync(report, ct);
            await TryNotifySyncFailureAsync(config, report, ct);
            return report;
        }
    }

    public async Task<SyncRunReport> RebuildPartitionAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        DateOnly partitionDay,
        CancellationToken ct)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var sourceConfig = ResolveSourceConfig(config, table);
        var adapter = ResolveAdapter(sourceConfig.Kind);

        await _stateStore.InitializeAsync(ct);

        await using var tableLock = await _stateStore.TryAcquireTableLockAsync(config.ProjectName, table.Name, ct);
        if (tableLock is null)
        {
            return new SyncRunReport(
                table.Name,
                SyncMode.PartitionRebuild,
                startedAt,
                DateTimeOffset.UtcNow,
                0,
                0,
                0,
                0,
                Succeeded: false,
                ErrorMessage: $"target_busy: another LetheWake run is currently active for table '{table.Name}'.");
        }

        try
        {
            var currentWatermark = await _stateStore.GetWatermarkAsync(config.ProjectName, table.Name, ct);
            var (resolvedTable, _) = await ResolveAndVerifySchemaAsync(
                adapter, sourceConfig, table, currentWatermark?.SchemaFingerprint, ct);

            var stats = await RebuildSinglePartitionAtomicallyAsync(
                config, resolvedTable, sourceConfig, adapter, partitionDay, ct);

            await TriggerDownstreamWideTablesAsync(config, resolvedTable, ct);

            var report = new SyncRunReport(
                resolvedTable.Name,
                SyncMode.PartitionRebuild,
                startedAt,
                DateTimeOffset.UtcNow,
                stats.RowsRead,
                stats.RowsLoaded,
                stats.BatchesSent,
                stats.BytesSent,
                Succeeded: true);

            await _stateStore.SaveSyncReportAsync(report, ct);
            return report;
        }
        catch (Exception ex)
        {
            var report = new SyncRunReport(
                table.Name,
                SyncMode.PartitionRebuild,
                startedAt,
                DateTimeOffset.UtcNow,
                0,
                0,
                0,
                0,
                Succeeded: false,
                ErrorMessage: ex.Message);

            _diagnosticLog?.Error($"Partition rebuild failed for table '{table.Name}' (day={partitionDay:yyyy-MM-dd}).", ex);
            await _stateStore.SaveSyncReportAsync(report, ct);
            await TryNotifySyncFailureAsync(config, report, ct);
            return report;
        }
    }

    public async Task<InspectionReport> RunInspectionAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        bool? autoHealOverride,
        CancellationToken ct)
    {
        var checkedAt = DateTimeOffset.UtcNow;
        var toDay = DateOnly.FromDateTime(DateTime.Now);
        var windowDays = Math.Max(1, config.Inspection.HotWindowDays);
        var fromDay = toDay.AddDays(-(windowDays - 1));
        var autoHeal = autoHealOverride ?? config.Inspection.AutoHealOnMismatch;

        var sourceConfig = ResolveSourceConfig(config, table);
        var adapter = ResolveAdapter(sourceConfig.Kind);

        await _stateStore.InitializeAsync(ct);

        await using var tableLock = await _stateStore.TryAcquireTableLockAsync(config.ProjectName, table.Name, ct);
        if (tableLock is null)
        {
            return new InspectionReport(
                table.Name,
                fromDay,
                toDay,
                checkedAt,
                Mismatches: [],
                HealedPartitions: [],
                Succeeded: false,
                ErrorMessage: $"target_busy: another LetheWake run is currently active for table '{table.Name}'.");
        }

        var healed = new List<DateOnly>();
        try
        {
            var currentWatermark = await _stateStore.GetWatermarkAsync(config.ProjectName, table.Name, ct);
            var (resolvedTable, _) = await ResolveAndVerifySchemaAsync(
                adapter, sourceConfig, table, currentWatermark?.SchemaFingerprint, ct);

            var sourceFingerprints = await adapter.ComputePartitionFingerprintsAsync(
                sourceConfig, resolvedTable, fromDay, toDay, ct);
            var targetFingerprints = await _dorisSink.ComputePartitionFingerprintsAsync(
                config.Doris, resolvedTable, fromDay, toDay, ct);

            var mismatches = PartitionDiffer.Diff(sourceFingerprints, targetFingerprints);

            if (autoHeal && mismatches.Count > 0)
            {
                foreach (var diff in mismatches)
                {
                    await RebuildSinglePartitionAtomicallyAsync(
                        config, resolvedTable, sourceConfig, adapter, diff.PartitionDay, ct);
                    healed.Add(diff.PartitionDay);
                }

                if (healed.Count > 0 && config.Inspection.RefreshMvAfterHeal)
                {
                    await TriggerDownstreamWideTablesAsync(config, resolvedTable, ct);
                }
            }

            var report = new InspectionReport(
                resolvedTable.Name,
                fromDay,
                toDay,
                checkedAt,
                mismatches,
                healed,
                Succeeded: true);

            await _stateStore.SaveInspectionReportAsync(report, ct);
            if (mismatches.Count > 0)
            {
                await TryNotifyInspectionMismatchAsync(config, report, ct);
            }

            return report;
        }
        catch (Exception ex)
        {
            var report = new InspectionReport(
                table.Name,
                fromDay,
                toDay,
                checkedAt,
                Mismatches: [],
                HealedPartitions: healed,
                Succeeded: false,
                ErrorMessage: ex.Message);

            _diagnosticLog?.Error($"Inspection failed for table '{table.Name}'.", ex);
            await _stateStore.SaveInspectionReportAsync(report, ct);
            await TryNotifyInspectionFailureAsync(config, report, ct);
            return report;
        }
    }

    public Task RefreshMaterializedViewsAsync(
        LetheWakeConfig config,
        IReadOnlyList<string> materializedViews,
        CancellationToken ct)
    {
        return _dorisSink.RefreshMaterializedViewsAsync(config.Doris, materializedViews, ct);
    }

    public Task<IReadOnlyList<DorisMaterializedViewStatus>> ListDorisMaterializedViewsAsync(
        LetheWakeConfig config,
        CancellationToken ct)
    {
        return _dorisSink.ListMaterializedViewsAsync(config.Doris, ct);
    }

    public Task<WideTablePreviewResult> PreviewWideTableAsync(
        LetheWakeConfig config,
        WideTableConfig wideTable,
        int limit,
        CancellationToken ct)
    {
        return _dorisSink.PreviewWideTableAsync(config.Doris, wideTable.Name, Math.Clamp(limit, 1, 100), ct);
    }

    public async Task<WideTableRunReport> DeployWideTableAsync(
        LetheWakeConfig config,
        WideTableConfig wideTable,
        bool recreate,
        CancellationToken ct)
    {
        var startedAt = DateTimeOffset.UtcNow;
        await _stateStore.InitializeAsync(ct);

        try
        {
            if (wideTable.Kind == WideTableKind.AsyncMv)
            {
                if (recreate)
                {
                    await _dorisSink.DropMaterializedViewIfExistsAsync(config.Doris, wideTable.Name, ct);
                }

                var ddl = DorisSqlWriter.WriteCreateAsyncMaterializedViewDdl(config.Doris.Database, wideTable);
                await _dorisSink.ExecuteDorisSqlAsync(config.Doris, ddl, ct);
            }
            else
            {
                var statements = DorisSqlWriter.SplitSqlStatements(wideTable.QuerySql);
                if (statements.Count == 0)
                {
                    throw new InvalidOperationException($"Wide table '{wideTable.Name}' has no SQL statements to deploy/run.");
                }

                foreach (var stmt in statements)
                {
                    await _dorisSink.ExecuteDorisSqlAsync(config.Doris, stmt, ct);
                }
            }

            var report = new WideTableRunReport(
                wideTable.Name,
                recreate ? "Recreate" : "Deploy",
                startedAt,
                DateTimeOffset.UtcNow,
                Succeeded: true,
                Message: wideTable.Kind == WideTableKind.AsyncMv
                    ? $"Deployed Doris Async MV '{config.Doris.Database}.{wideTable.Name}'."
                    : $"Executed Doris SQL script '{wideTable.Name}'.");
            await _stateStore.SaveWideTableReportAsync(report, ct);
            return report;
        }
        catch (Exception ex)
        {
            _diagnosticLog?.Error($"Failed to deploy wide table '{wideTable.Name}'.", ex);
            var report = new WideTableRunReport(
                wideTable.Name,
                recreate ? "Recreate" : "Deploy",
                startedAt,
                DateTimeOffset.UtcNow,
                Succeeded: false,
                ErrorMessage: ex.Message);
            await _stateStore.SaveWideTableReportAsync(report, ct);
            return report;
        }
    }

    public async Task<WideTableRunReport> ExecuteWideTableAsync(
        LetheWakeConfig config,
        WideTableConfig wideTable,
        CancellationToken ct)
    {
        var startedAt = DateTimeOffset.UtcNow;
        await _stateStore.InitializeAsync(ct);

        try
        {
            if (wideTable.Kind == WideTableKind.AsyncMv)
            {
                await _dorisSink.RefreshMaterializedViewsAsync(config.Doris, [wideTable.Name], ct);
            }
            else
            {
                var statements = DorisSqlWriter.SplitSqlStatements(wideTable.QuerySql);
                if (statements.Count == 0)
                {
                    throw new InvalidOperationException($"Wide table '{wideTable.Name}' has no SQL statements.");
                }

                foreach (var stmt in statements)
                {
                    await _dorisSink.ExecuteDorisSqlAsync(config.Doris, stmt, ct);
                }
            }

            var report = new WideTableRunReport(
                wideTable.Name,
                wideTable.Kind == WideTableKind.AsyncMv ? "Refresh" : "ExecuteSql",
                startedAt,
                DateTimeOffset.UtcNow,
                Succeeded: true,
                Message: wideTable.Kind == WideTableKind.AsyncMv
                    ? $"Refreshed Doris Async MV '{wideTable.Name}' (AUTO)."
                    : $"Executed Doris wide-table SQL script '{wideTable.Name}'.");
            await _stateStore.SaveWideTableReportAsync(report, ct);
            return report;
        }
        catch (Exception ex)
        {
            _diagnosticLog?.Error($"Failed to execute wide table '{wideTable.Name}'.", ex);
            var report = new WideTableRunReport(
                wideTable.Name,
                wideTable.Kind == WideTableKind.AsyncMv ? "Refresh" : "ExecuteSql",
                startedAt,
                DateTimeOffset.UtcNow,
                Succeeded: false,
                ErrorMessage: ex.Message);
            await _stateStore.SaveWideTableReportAsync(report, ct);
            return report;
        }
    }

    private async Task TriggerDownstreamWideTablesAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        CancellationToken ct)
    {
        var triggeredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Trigger declarative WideTables that subscribe to this upstream base table.
        foreach (var wt in config.WideTables)
        {
            if (!wt.UpstreamTables.Any(u => u.Equals(table.Name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var report = await ExecuteWideTableAsync(config, wt, ct);
            if (!report.Succeeded)
            {
                throw new InvalidOperationException(
                    $"wide_table_refresh_failed: '{wt.Name}' failed after syncing '{table.Name}': {report.ErrorMessage}");
            }

            triggeredNames.Add(wt.Name);
        }

        // 2. Refresh any legacy DownstreamMaterializedViews not already covered above.
        var remainingMvs = table.DownstreamMaterializedViews
            .Where(mv => !string.IsNullOrWhiteSpace(mv) && !triggeredNames.Contains(mv))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (remainingMvs.Count > 0)
        {
            await _dorisSink.RefreshMaterializedViewsAsync(config.Doris, remainingMvs, ct);
        }
    }

    private static async Task<(TableSyncConfig Resolved, TableSchema? Schema)> ResolveAndVerifySchemaAsync(
        ISourceAdapter adapter,
        SourceConnectionConfig sourceConfig,
        TableSyncConfig table,
        string? previousFingerprint,
        CancellationToken ct)
    {
        var needsDescribe = table.Columns.Count == 0 ||
                            !string.IsNullOrWhiteSpace(table.ExpectedSchemaFingerprint) ||
                            !string.IsNullOrWhiteSpace(previousFingerprint);

        if (!needsDescribe)
        {
            return (table, null);
        }

        var schema = await adapter.DescribeTableAsync(sourceConfig, table, ct);

        if (!string.IsNullOrWhiteSpace(table.ExpectedSchemaFingerprint) &&
            !table.ExpectedSchemaFingerprint.Equals(schema.Fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"source_schema_changed: expected fingerprint '{table.ExpectedSchemaFingerprint}', actual '{schema.Fingerprint}' for '{table.Name}'.");
        }

        if (!string.IsNullOrWhiteSpace(previousFingerprint) &&
            !previousFingerprint.Equals(schema.Fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"source_schema_changed: previous watermark fingerprint '{previousFingerprint}', actual '{schema.Fingerprint}' for '{table.Name}'.");
        }

        if (table.Columns.Count > 0)
        {
            return (table, schema);
        }

        if (schema.Columns.Count == 0)
        {
            throw new InvalidOperationException(
                $"Auto-discovery returned 0 columns for source table '{table.SourceTable}'.");
        }

        var discoveredColumns = schema.Columns.Select(c => c.Name).ToList();
        var discoveredPks = table.PrimaryKeys.Count > 0
            ? table.PrimaryKeys
            : schema.Columns.Where(c => c.IsPrimaryKey).Select(c => c.Name).ToList();

        return (table with { Columns = discoveredColumns, PrimaryKeys = discoveredPks }, schema);
    }

    private async Task<StreamStats> RebuildSinglePartitionAtomicallyAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        SourceConnectionConfig sourceConfig,
        ISourceAdapter adapter,
        DateOnly partitionDay,
        CancellationToken ct)
    {
        var tempPartition = await _dorisSink.CreateTemporaryPartitionAsync(config.Doris, table, partitionDay, ct);
        try
        {
            var runToken = $"heal_{partitionDay:yyyyMMdd}_{DateTimeOffset.UtcNow:HHmmssfff}";
            SplitSpec singleSplit = new FullScanSplit($"p_{partitionDay:yyyyMMdd}");

            var stats = await StreamSplitsToDorisAsync(
                config.Doris,
                table,
                [singleSplit],
                (_, token) => adapter.ReadPartitionAsync(sourceConfig, table, partitionDay, token),
                runToken,
                temporaryPartitionName: tempPartition,
                writeParallelism: Math.Max(1, table.WriteParallelism),
                ct);

            await _dorisSink.ReplacePartitionWithTemporaryAsync(config.Doris, table, partitionDay, tempPartition, ct);
            return stats;
        }
        catch
        {
            await _dorisSink.DropTemporaryPartitionIfExistsAsync(config.Doris, table, tempPartition, CancellationToken.None);
            throw;
        }
    }

    private async Task<StreamStats> StreamSplitsToDorisAsync(
        DorisSinkConfig dorisConfig,
        TableSyncConfig table,
        IReadOnlyList<SplitSpec> splits,
        Func<SplitSpec, CancellationToken, IAsyncEnumerable<RowRecord>> readerFactory,
        string runToken,
        string? temporaryPartitionName,
        int writeParallelism,
        CancellationToken ct)
    {
        var writerCount = Math.Max(1, writeParallelism);
        var maxReadParallel = Math.Max(1, Math.Min(table.Parallelism, splits.Count));

        // Bounded raw-batch channel provides tight backpressure without queuing excessive multi-MB raw buffers.
        var batchChannel = Channel.CreateBounded<RawBatch>(new BoundedChannelOptions(Math.Max(2, writerCount))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = writerCount == 1,
            SingleWriter = splits.Count <= 1
        });

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linkedCts.Token;

        long rowsRead = 0;
        long rowsLoaded = 0;
        int batchesSent = 0;
        long bytesSent = 0;
        int batchSequence = -1;
        var labelPrefix = SanitizeLabel(table.TargetTable);

        var watermarkLock = new Lock();
        DateTimeOffset? maxWatermarkTime = null;
        long? maxWatermarkSeq = null;

        void MergeLocalWatermark(DateTimeOffset? localTime, long? localSeq)
        {
            if (!localTime.HasValue && !localSeq.HasValue)
            {
                return;
            }

            lock (watermarkLock)
            {
                if (localTime.HasValue && (!maxWatermarkTime.HasValue || localTime.Value > maxWatermarkTime.Value))
                {
                    maxWatermarkTime = localTime.Value;
                }

                if (localSeq.HasValue && (!maxWatermarkSeq.HasValue || localSeq.Value > maxWatermarkSeq.Value))
                {
                    maxWatermarkSeq = localSeq.Value;
                }
            }
        }

        // Stage 1: Parallel split readers, each with its own local DorisRowEncoder (parallel CPU encoding, zero row-level Channel lock).
        var producerTask = Task.Run(async () =>
        {
            try
            {
                using var gate = new SemaphoreSlim(maxReadParallel, maxReadParallel);
                var workerTasks = new List<Task>(splits.Count);

                foreach (var split in splits)
                {
                    await gate.WaitAsync(token);
                    workerTasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            using var encoder = new DorisRowEncoder(initialCapacity: Math.Min(table.MaxBatchBytes, 256 * 1024));
                            long localRows = 0;
                            int batchRows = 0;
                            DateTimeOffset? localMaxTime = null;
                            long? localMaxSeq = null;

                            async Task FlushLocalBatchAsync()
                            {
                                if (batchRows == 0)
                                {
                                    return;
                                }

                                var seq = Interlocked.Increment(ref batchSequence);
                                var label = $"{labelPrefix}_{runToken}_b{seq:D5}";
                                var rawBuffer = encoder.DetachPooledRaw();
                                batchRows = 0;

                                try
                                {
                                    await batchChannel.Writer.WriteAsync(new RawBatch(label, rawBuffer), token);
                                }
                                catch
                                {
                                    rawBuffer.Dispose();
                                    throw;
                                }
                            }

                            await foreach (var row in readerFactory(split, token).WithCancellation(token))
                            {
                                encoder.AppendRow(row);
                                localRows++;
                                batchRows++;

                                if (row.WatermarkTime.HasValue &&
                                    (!localMaxTime.HasValue || row.WatermarkTime.Value > localMaxTime.Value))
                                {
                                    localMaxTime = row.WatermarkTime.Value;
                                }

                                if (row.WatermarkSequence.HasValue &&
                                    (!localMaxSeq.HasValue || row.WatermarkSequence.Value > localMaxSeq.Value))
                                {
                                    localMaxSeq = row.WatermarkSequence.Value;
                                }

                                if (batchRows >= table.BatchRowCount || encoder.WrittenBytes >= table.MaxBatchBytes)
                                {
                                    await FlushLocalBatchAsync();
                                }
                            }

                            await FlushLocalBatchAsync();
                            Interlocked.Add(ref rowsRead, localRows);
                            MergeLocalWatermark(localMaxTime, localMaxSeq);
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }, token));
                }

                await Task.WhenAll(workerTasks);
                batchChannel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                batchChannel.Writer.TryComplete(ex);
                await linkedCts.CancelAsync();
                throw;
            }
        }, token);

        // Stage 2: Parallel Zstd/Gzip compression + concurrent Doris Stream Load HTTP PUT writers.
        var writerTasks = Enumerable.Range(0, writerCount).Select(_ => Task.Run(async () =>
        {
            try
            {
                await foreach (var batch in batchChannel.Reader.ReadAllAsync(token))
                {
                    PooledByteBuffer? compressed = null;
                    try
                    {
                        ReadOnlyMemory<byte> payload;
                        if (dorisConfig.Compression == CompressionKind.None)
                        {
                            payload = batch.RawPayload.Memory;
                        }
                        else
                        {
                            compressed = DorisRowEncoder.CompressPooled(batch.RawPayload.Span, dorisConfig.Compression);
                            // Return the large raw batch buffer to ArrayPool immediately before waiting on network I/O.
                            batch.RawPayload.Dispose();
                            payload = compressed.Memory;
                        }

                        var result = await _dorisSink.WriteStreamLoadAsync(
                            dorisConfig,
                            table,
                            payload,
                            batch.Label,
                            dorisConfig.Compression,
                            temporaryPartitionName,
                            token);

                        Interlocked.Increment(ref batchesSent);
                        Interlocked.Add(ref bytesSent, payload.Length);
                        Interlocked.Add(ref rowsLoaded, result.LoadedRows);
                    }
                    finally
                    {
                        compressed?.Dispose();
                        batch.RawPayload.Dispose();
                    }
                }
            }
            catch
            {
                await linkedCts.CancelAsync();
                throw;
            }
        }, token)).ToArray();

        try
        {
            await Task.WhenAll([producerTask, .. writerTasks]);
        }
        finally
        {
            while (batchChannel.Reader.TryRead(out var leftover))
            {
                leftover.RawPayload.Dispose();
            }
        }

        var observedWatermark = maxWatermarkTime.HasValue || maxWatermarkSeq.HasValue
            ? new SyncWatermark(maxWatermarkTime, maxWatermarkSeq, DateTimeOffset.UtcNow)
            : null;

        return new StreamStats(rowsRead, rowsLoaded, batchesSent, bytesSent, observedWatermark);
    }

    private async Task TryNotifySyncFailureAsync(LetheWakeConfig config, SyncRunReport report, CancellationToken ct)
    {
        if (_alertNotifier is null || !config.Alerts.NotifyOnSyncFailure || config.Alerts.Channel == AlertChannelKind.None)
        {
            return;
        }

        try
        {
            var lang = Messages.Resolve(null, config.Language);
            var modeLabel = Messages.Get(lang, $"sync.mode.{report.Mode}");
            var notification = new AlertNotification(
                Severity: "ERROR",
                Code: "sync_failed",
                Title: Messages.Format(lang, "alert.sync_failed.title", report.TableName),
                Body: Messages.Format(lang, "alert.sync_failed.body", modeLabel, report.ErrorMessage ?? "unknown"),
                OccurredAtUtc: report.FinishedAtUtc);
            await _alertNotifier.SendAsync(config.Alerts, notification, ct);
        }
        catch (Exception notifyEx)
        {
            // Never mask the original sync failure, but always record webhook delivery failure to diagnostic log.
            _diagnosticLog?.Error($"Alert webhook delivery failed for sync failure on table '{report.TableName}'.", notifyEx);
        }
    }

    private async Task TryNotifyInspectionFailureAsync(LetheWakeConfig config, InspectionReport report, CancellationToken ct)
    {
        if (_alertNotifier is null || !config.Alerts.NotifyOnInspectionMismatch || config.Alerts.Channel == AlertChannelKind.None)
        {
            return;
        }

        try
        {
            var lang = Messages.Resolve(null, config.Language);
            var notification = new AlertNotification(
                Severity: "ERROR",
                Code: "inspection_failed",
                Title: Messages.Format(lang, "alert.inspect_failed.title", report.TableName),
                Body: Messages.Format(lang, "alert.inspect_failed.body", report.ErrorMessage ?? "unknown"),
                OccurredAtUtc: report.CheckedAtUtc);
            await _alertNotifier.SendAsync(config.Alerts, notification, ct);
        }
        catch (Exception notifyEx)
        {
            _diagnosticLog?.Error($"Alert webhook delivery failed for inspection failure on table '{report.TableName}'.", notifyEx);
        }
    }

    private async Task TryNotifyInspectionMismatchAsync(LetheWakeConfig config, InspectionReport report, CancellationToken ct)
    {
        if (_alertNotifier is null || !config.Alerts.NotifyOnInspectionMismatch || config.Alerts.Channel == AlertChannelKind.None)
        {
            return;
        }

        try
        {
            var lang = Messages.Resolve(null, config.Language);
            var notification = new AlertNotification(
                Severity: report.HealedPartitions.Count == report.Mismatches.Count ? "WARN" : "ERROR",
                Code: "inspection_mismatch",
                Title: Messages.Format(lang, "alert.inspect_mismatch.title", report.TableName),
                Body: Messages.Format(
                    lang,
                    "alert.inspect_mismatch.body",
                    report.FromDay.ToString("yyyy-MM-dd"),
                    report.ToDay.ToString("yyyy-MM-dd"),
                    report.Mismatches.Count,
                    report.HealedPartitions.Count),
                OccurredAtUtc: report.CheckedAtUtc);
            await _alertNotifier.SendAsync(config.Alerts, notification, ct);
        }
        catch (Exception notifyEx)
        {
            _diagnosticLog?.Error($"Alert webhook delivery failed for inspection mismatch on table '{report.TableName}'.", notifyEx);
        }
    }

    private static SyncWatermark? AttachFingerprint(SyncWatermark? watermark, string? fingerprint)
    {
        if (watermark is null)
        {
            return string.IsNullOrWhiteSpace(fingerprint)
                ? null
                : new SyncWatermark(null, null, DateTimeOffset.UtcNow, fingerprint);
        }

        return string.IsNullOrWhiteSpace(fingerprint)
            ? watermark
            : watermark with { SchemaFingerprint = fingerprint };
    }

    private static SyncWatermark? MergeWatermark(SyncWatermark? previous, SyncWatermark? observed)
    {
        if (observed is null)
        {
            return previous;
        }

        var maxTime = (previous?.LastUpdateTime, observed.LastUpdateTime) switch
        {
            (DateTimeOffset a, DateTimeOffset b) => a >= b ? a : b,
            (DateTimeOffset a, null) => a,
            (null, DateTimeOffset b) => b,
            _ => (DateTimeOffset?)null
        };

        var maxSeq = (previous?.LastSequence, observed.LastSequence) switch
        {
            (long a, long b) => Math.Max(a, b),
            (long a, null) => a,
            (null, long b) => b,
            _ => (long?)null
        };

        return new SyncWatermark(maxTime, maxSeq, DateTimeOffset.UtcNow, observed.SchemaFingerprint ?? previous?.SchemaFingerprint);
    }

    private static SourceConnectionConfig ResolveSourceConfig(LetheWakeConfig config, TableSyncConfig table)
    {
        if (!config.Sources.TryGetValue(table.SourceName, out var source))
        {
            throw new InvalidOperationException($"Source '{table.SourceName}' referenced by table '{table.Name}' was not found.");
        }

        return source;
    }

    private ISourceAdapter ResolveAdapter(SourceKind kind)
    {
        if (!_sources.TryGetValue(kind, out var adapter))
        {
            throw new InvalidOperationException($"No source adapter is registered for kind '{kind}'.");
        }

        return adapter;
    }

    private static string SanitizeLabel(string name)
    {
        Span<char> buf = stackalloc char[Math.Min(name.Length, 48)];
        for (var i = 0; i < buf.Length; i++)
        {
            var c = name[i];
            buf[i] = char.IsLetterOrDigit(c) || c == '_' ? c : '_';
        }

        return new string(buf);
    }

    private sealed record RawBatch(string Label, PooledByteBuffer RawPayload);

    private sealed record StreamStats(
        long RowsRead,
        long RowsLoaded,
        int BatchesSent,
        long BytesSent,
        SyncWatermark? ObservedWatermark);
}
