using System.Text;
using System.Threading.Channels;
using LetheWake.Contracts;

namespace LetheWake.Core;

public sealed class SyncEngineService : ISyncEngineService
{
    private readonly IReadOnlyDictionary<SourceKind, ISourceAdapter> _sources;
    private readonly IDorisSink _dorisSink;
    private readonly IStateStore _stateStore;

    public SyncEngineService(
        IEnumerable<ISourceAdapter> sources,
        IDorisSink dorisSink,
        IStateStore stateStore)
    {
        _sources = sources.ToDictionary(s => s.Kind);
        _dorisSink = dorisSink;
        _stateStore = stateStore;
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
                var result = await StreamSplitsToDorisAsync(
                    config.Doris,
                    resolvedTable,
                    splits,
                    (split, token) => adapter.ReadSplitAsync(sourceConfig, resolvedTable, split, token),
                    runToken,
                    temporaryPartitionName: null,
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

                var result = await StreamSplitsToDorisAsync(
                    config.Doris,
                    resolvedTable,
                    [singleSplit],
                    (_, token) => adapter.ReadIncrementalAsync(sourceConfig, resolvedTable, currentWatermark, token),
                    runToken,
                    temporaryPartitionName: null,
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
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Use RunInspectionAsync for partition rebuilds.");
            }

            if (nextWatermark is not null)
            {
                await _stateStore.SaveWatermarkAsync(config.ProjectName, resolvedTable.Name, nextWatermark, ct);
                if (mode == SyncMode.Incremental)
                {
                    await adapter.AcknowledgeWatermarkAsync(sourceConfig, resolvedTable, nextWatermark, ct);
                }
            }

            if (rowsLoaded > 0 && resolvedTable.DownstreamMaterializedViews.Count > 0)
            {
                await _dorisSink.RefreshMaterializedViewsAsync(config.Doris, resolvedTable.DownstreamMaterializedViews, ct);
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

            await _stateStore.SaveSyncReportAsync(report, ct);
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

                if (healed.Count > 0 && config.Inspection.RefreshMvAfterHeal && resolvedTable.DownstreamMaterializedViews.Count > 0)
                {
                    await _dorisSink.RefreshMaterializedViewsAsync(config.Doris, resolvedTable.DownstreamMaterializedViews, ct);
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

            await _stateStore.SaveInspectionReportAsync(report, ct);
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

    private async Task RebuildSinglePartitionAtomicallyAsync(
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

            await StreamSplitsToDorisAsync(
                config.Doris,
                table,
                [singleSplit],
                (_, token) => adapter.ReadPartitionAsync(sourceConfig, table, partitionDay, token),
                runToken,
                temporaryPartitionName: tempPartition,
                ct);

            await _dorisSink.ReplacePartitionWithTemporaryAsync(config.Doris, table, partitionDay, tempPartition, ct);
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
        CancellationToken ct)
    {
        var channelCapacity = Math.Max(table.BatchRowCount * 2, 10_000);
        var channel = Channel.CreateBounded<RowRecord>(new BoundedChannelOptions(channelCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = splits.Count <= 1
        });

        var maxParallel = Math.Max(1, Math.Min(table.Parallelism, splits.Count));
        var producerTask = Task.Run(async () =>
        {
            try
            {
                using var gate = new SemaphoreSlim(maxParallel, maxParallel);
                var workerTasks = new List<Task>(splits.Count);

                foreach (var split in splits)
                {
                    await gate.WaitAsync(ct);
                    workerTasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            await foreach (var row in readerFactory(split, ct).WithCancellation(ct))
                            {
                                await channel.Writer.WriteAsync(row, ct);
                            }
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }, ct));
                }

                await Task.WhenAll(workerTasks);
                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
                throw;
            }
        }, ct);

        var encoder = new DorisRowEncoder();
        long rowsRead = 0;
        long rowsLoaded = 0;
        int batchesSent = 0;
        long bytesSent = 0;
        int batchRows = 0;
        DateTimeOffset? maxWatermarkTime = null;
        long? maxWatermarkSeq = null;

        async Task FlushBatchAsync()
        {
            if (batchRows == 0)
            {
                return;
            }

            var payload = encoder.BuildPayload(dorisConfig.Compression);
            var label = $"{SanitizeLabel(table.TargetTable)}_{runToken}_b{batchesSent:D5}";

            var result = await _dorisSink.WriteStreamLoadAsync(
                dorisConfig,
                table,
                payload,
                label,
                dorisConfig.Compression,
                temporaryPartitionName,
                ct);

            batchesSent++;
            bytesSent += payload.Length;
            rowsLoaded += result.LoadedRows;
            batchRows = 0;
            encoder.Reset();
        }

        await foreach (var row in channel.Reader.ReadAllAsync(ct))
        {
            encoder.AppendRow(row);
            rowsRead++;
            batchRows++;

            if (row.WatermarkTime.HasValue &&
                (!maxWatermarkTime.HasValue || row.WatermarkTime.Value > maxWatermarkTime.Value))
            {
                maxWatermarkTime = row.WatermarkTime.Value;
            }

            if (row.WatermarkSequence.HasValue &&
                (!maxWatermarkSeq.HasValue || row.WatermarkSequence.Value > maxWatermarkSeq.Value))
            {
                maxWatermarkSeq = row.WatermarkSequence.Value;
            }

            if (batchRows >= table.BatchRowCount || encoder.WrittenBytes >= table.MaxBatchBytes)
            {
                await FlushBatchAsync();
            }
        }

        await producerTask;
        await FlushBatchAsync();

        var observedWatermark = maxWatermarkTime.HasValue || maxWatermarkSeq.HasValue
            ? new SyncWatermark(maxWatermarkTime, maxWatermarkSeq, DateTimeOffset.UtcNow)
            : null;

        return new StreamStats(rowsRead, rowsLoaded, batchesSent, bytesSent, observedWatermark);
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

    private sealed record StreamStats(
        long RowsRead,
        long RowsLoaded,
        int BatchesSent,
        long BytesSent,
        SyncWatermark? ObservedWatermark);
}
