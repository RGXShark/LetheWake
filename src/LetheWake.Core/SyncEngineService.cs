using System.Text;
using LetheWake.Core.Planning;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Pipeline;
using LetheWake.Core.Reconciliation;
using LetheWake.Core.Recovery;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Plugins;
using LetheWake.Core.Transforms;
using LetheWake.Core.Translation;

namespace LetheWake.Core;

public sealed partial class SyncEngineService : ISyncEngineService
{
    private readonly IConnectorRegistry _registry;
    private IDorisSink _dorisSink => (_registry.Resolve("sink", BuiltInIds.Doris) as BuiltInTarget)?.Adapter
        ?? throw new InvalidOperationException("plugin_capability_unsupported: doris");
    private readonly IStateStore _stateStore;
    private readonly IAlertNotifier? _alertNotifier;
    private readonly IProgressSink? _progress;
    private readonly IDiagnosticLog? _diagnosticLog;

    public SyncEngineService(IEnumerable<ISourceAdapter> sources, IDorisSink dorisSink, IStateStore stateStore,
        IAlertNotifier? alertNotifier = null, IDiagnosticLog? diagnosticLog = null, IProgressSink? progress = null)
        : this(ConnectorRegistry.Create(sources, dorisSink), stateStore, alertNotifier, diagnosticLog, progress)
    {
    }

    public SyncEngineService(IConnectorRegistry registry, IStateStore stateStore,
        IAlertNotifier? alertNotifier = null, IDiagnosticLog? diagnosticLog = null, IProgressSink? progress = null)
    {
        _registry = registry;
        _stateStore = stateStore;
        _alertNotifier = alertNotifier;
        _diagnosticLog = diagnosticLog;
        _progress = progress;
    }

    public async Task<TableSchema> DescribeTableAsync(LetheWakeConfig config, TableSyncConfig table, CancellationToken ct)
    {
        try
        {
            if (config.DocumentV2 is not null) PlanCompiler.Require(config, table, _registry, "describe");
            await using var source = new SourceReader(config, table, _registry);
            return await source.DescribeAsync(table, ct);
        }
        catch (Exception ex) when (config.DocumentV2 is not null && ex is not OperationCanceledException)
        {
            throw PluginFailure.ForReport(config, table, ex);
        }
    }

    public async Task<PreviewReport> PreviewTableAsync(LetheWakeConfig config, TableSyncConfig table,
        int limit, CancellationToken ct)
    {
        try
        {
            return await PreviewCoreAsync(config, table, limit, ct);
        }
        catch (Exception ex) when (config.DocumentV2 is not null && ex is not OperationCanceledException)
        {
            throw PluginFailure.ForReport(config, table, ex);
        }
    }

    private async Task<PreviewReport> PreviewCoreAsync(LetheWakeConfig config, TableSyncConfig table,
        int limit, CancellationToken ct)
    {
        var count = Math.Clamp(limit, 1, 200);
        PlanCompiler.Require(config, table, _registry, "preview");
        await using var source = new SourceReader(config, table, _registry);
        var (input, schema) = await ResolveAndVerifySchemaAsync(source, table, null, ct);
        var provider = _registry.Resolve("sink", PlanCompiler.TargetId(config, table));
        using var transforms = PlanCompiler.CompileChain(input, schema, _registry, source.Provider, provider);
        var output = transforms?.OutputTable ?? input;
        await using var target = provider.Descriptor.Has("write") && provider.Descriptor.Has("verify")
            ? IBatchTarget.Open(config, output, provider) : null;
        using var encoder = target?.Encoder();
        await source.SetRangeAsync(input, null, ct);
        var rows = new List<PreviewRow>(count);
        var split = new PreviewLimitSplit("preview", count);
        await foreach (var row in source.Full(input, split, ct).WithCancellation(ct))
        {
            var result = transforms is null ? row : transforms.Apply(row, snapshot: true);
            if (result is null) continue;
            encoder?.AppendRow(result);
            using var bytes = encoder?.Detach();
            rows.Add(new PreviewRow(rows.Count + 1, result.Values,
                bytes is null ? string.Empty : Encoding.UTF8.GetString(bytes.Memory.Span)));
            if (rows.Count == count) break;
        }
        return new PreviewReport(output.Name, transforms?.OutputSchema.Fingerprint ?? schema?.Fingerprint ?? string.Empty,
            output.Columns, rows);
    }

    private IRecoveryStore Journal => _stateStore as IRecoveryStore
        ?? throw new InvalidOperationException("durable_state_required");

    private async Task<SyncWatermark?> CurrentAsync(TablePlan plan, TableSyncConfig table, CancellationToken ct,
        bool import = true)
    {
        if (await Journal.HasIncompatibleWorkAsync(plan.Identity, ct))
            throw new InvalidOperationException("mapping_has_unfinished_work");

        var current = await Journal.GetCheckpointAsync(plan.Identity, ct);
        if (import && current is null && !string.IsNullOrWhiteSpace(table.LegacyMappingHash))
        {
            if (!string.Equals(plan.MappingHash, table.LegacyMappingHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("legacy_mapping_mismatch");
            current = await Journal.GetLegacyCheckpointAsync(plan.Identity.ProjectName, table.Name, ct)
                ?? throw new InvalidOperationException("legacy_checkpoint_missing");
            await Journal.InitializeCheckpointAsync(plan.Identity, current, true, ct);
        }
        return current;
    }

    private static async Task<SyncWatermark> StartAsync(TableSyncConfig table, SourceReader source,
        CancellationToken ct) => table.Initialization switch
    {
        InitializationMode.FromTime => new SyncWatermark(table.InitialTime, null, DateTimeOffset.UtcNow),
        InitializationMode.FromSequence => new SyncWatermark(null, table.InitialSequence, DateTimeOffset.UtcNow),
        InitializationMode.FromNow when source.HasBoundary => await source.CaptureAsync(table, ct),
        _ => throw new InvalidOperationException("initialization_required")
    };

    private async Task CheckBindingsAsync(PipelineIdentity identity, string? binding, string sinkId, CancellationToken ct)
    {
        var pending = await Journal.GetPendingAsync(identity, ct);
        var batches = await Journal.GetOpenBatchesAsync(identity, ct);
        PipelineMetrics.Recovery(sinkId, batches.Count, pending);
        foreach (var op in pending)
        {
            if (op.FormatVersion != 1 || !Enum.IsDefined(op.Kind) || !Enum.IsDefined(op.State))
                throw new InvalidOperationException("recovery_format_unsupported");
            if (op.Binding != binding) throw new InvalidOperationException("recovery_binding_mismatch");
        }
        foreach (var batch in batches)
        {
            if (batch.FormatVersion != 1 || !Enum.IsDefined(batch.Stage) || batch.Evidence is { FormatVersion: not 1 })
                throw new InvalidOperationException("recovery_format_unsupported");
            if (batch.Binding != binding) throw new InvalidOperationException("recovery_binding_mismatch");
        }
    }

    public async Task<SyncRunReport> RunTableSyncAsync(
        LetheWakeConfig config, TableSyncConfig table, SyncMode mode, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var stats = new TransferStatistics();
        var committed = false;
        string sourceId = "unresolved", sinkId = "unresolved";
        await _stateStore.InitializeAsync(ct);
        try
        {
            if (mode is not (SyncMode.Full or SyncMode.Incremental)) throw new ArgumentOutOfRangeException(nameof(mode));
            PlanCompiler.Validate(config, table, _registry);
            sourceId = PlanCompiler.SourceId(config, table);
            sinkId = PlanCompiler.TargetId(config, table);
            PlanCompiler.Require(config, table, _registry, mode == SyncMode.Full ? "sync-full" : "sync-inc");
            var plan = TablePlan.Create(config, table);
            await using var lease = await ExecutionLease.AcquireAsync(_stateStore, config, table, plan, mode == SyncMode.Full, ct);
            var filtering = table.Transforms.Any(t => _registry.Resolve("transform", t.ProviderId).Descriptor.Has("filter"));
            if (filtering)
            {
                if (Journal is not ITargetHistory history) throw new InvalidOperationException("target_history_required");
                if (await history.HasOtherMappingAsync(plan.Identity, ct) || !string.IsNullOrEmpty(table.LegacyMappingHash))
                    throw new InvalidOperationException("filter_target_requires_rebuild");
            }
            var current = await CurrentAsync(plan, table, ct);
            await using var source = new SourceReader(config, table, _registry);
            source.ValidateCapabilities();
            var (input, schema) = await ResolveAndVerifySchemaAsync(source, table, current?.SchemaFingerprint, ct);
            var provider = _registry.Resolve("sink", PlanCompiler.TargetId(config, table));
            using var transforms = PlanCompiler.CompileChain(input, schema, _registry, source.Provider, provider);
            var output = transforms?.OutputTable ?? input;
            var outputSignature = transforms?.OutputSchema.Fingerprint;
            var fingerprint = schema is null ? null : SchemaFingerprint.ComputeProjection(schema, input);
            if (current?.OutputFingerprint is { } prior && prior != outputSignature)
                throw new InvalidOperationException("transform_schema_changed");
            var binding = PlanCompiler.Binding(config, input, _registry, outputSignature);
            await CheckBindingsAsync(plan.Identity, binding, sinkId, ct);
            await using var target = IBatchTarget.Open(config, output, provider);
            if (provider.Descriptor.Has("inspect") && target.Inspector is null ||
                provider.Descriptor.Has("repair") && target.Inspector is not IAtomicPartitionRepair)
                throw new InvalidOperationException("plugin_manifest_mismatch");
            var downstream = provider is BuiltInTarget builtIn ? new DorisDownstream(builtIn.Adapter, config.Doris) : null;
            var work = new DownstreamWork(_stateStore, Journal, downstream, downstream, plan.Identity, config, input, source,
                _progress, _diagnosticLog, binding);
            var repairs = new PartitionRepair(Journal, target, plan.Identity, input, source,
                work, _progress, _diagnosticLog, transforms, binding);
            await repairs.RecoverAsync(ct);
            await work.DrainAsync(ct);

            var resume = (await Journal.GetOpenBatchesAsync(plan.Identity, ct))
                .FirstOrDefault(b => b.TemporaryPartition is null && b.Mode == mode && b.Stage != BatchStage.Prepared);
            var mlog = input.IncrementalStrategy == IncrementalStrategy.OracleMlog;
            SyncWatermark next;
            if (mode == SyncMode.Full)
            {
                // Capture before any shard is read. A later shard's maximum is not a snapshot.
                var boundary = resume?.Boundary ?? (mlog
                    ? new SyncWatermark(null, current?.LastSequence ?? input.InitialSequence ?? 0, started)
                    : source.HasBoundary && (source.External || !string.IsNullOrWhiteSpace(input.UpdateTimeColumn))
                        ? await source.CaptureAsync(input, ct) : null);
                await source.SetRangeAsync(input, boundary?.Position, ct);
                var splits = await source.PlanFullAsync(input, ct);
                // Re-running the same full scan after a row leaves the predicate must erase
                // the old target row. A first load or a temporary partition starts empty.
                var reconcileExisting = filtering && current is not null && !source.Provider.Descriptor.Has("appendOnly");
                var pipeline = new TransferPipeline(target, Journal, plan.Identity, input, output, _progress,
                    transforms, binding, source.Through, reconcileExisting);
                await pipeline.RunAsync(mode, splits, (split, token) => source.Full(input, split, token),
                    boundary, null, stats, ct);
                next = boundary ?? stats.Observed ?? new SyncWatermark(null, null, started);
            }
            else
            {
                if (current is null)
                {
                    current = await StartAsync(input, source, ct);
                    current = current with { InitialFloor = current.LastUpdateTime };
                    await Journal.InitializeCheckpointAsync(plan.Identity, current, false, ct);
                }
                if (source.External && string.IsNullOrWhiteSpace(current.Position))
                    throw new InvalidOperationException("source_boundary_required");
                await source.SetRangeAsync(input, resume?.Through, ct);
                var pipeline = new TransferPipeline(target, Journal, plan.Identity, input, output, _progress,
                    transforms, binding, source.Through);
                await pipeline.RunAsync(mode, [new FullScanSplit("incremental")],
                    (_, token) => source.Incremental(input, current, token), current, null, stats, ct);
                next = source.External
                    ? current with { Position = stats.RowsRead == 0 ? current.Position : source.Through }
                    : MergeWatermark(current, stats.Observed)!;
            }

            next = next with
            {
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                SchemaFingerprint = fingerprint ?? next.SchemaFingerprint,
                OutputFingerprint = outputSignature,
                AcknowledgeAfterSequence = null,
                PreviousPosition = null
            };
            var changed = stats.RowsLoaded > 0 || stats.HasPriorWrites;
            // Input consumption and output mutation are independent when a transform filters rows.
            var consumed = stats.RowsRead > 0 && (!mlog || next.LastSequence > current?.LastSequence);
            var acknowledge = consumed && source.CanAcknowledge && mode == SyncMode.Incremental
                ? next with { AcknowledgeAfterSequence = current?.LastSequence, PreviousPosition = current?.Position } : null;
            var report = stats.Report(table.Name, mode, started);
            await Journal.CommitAsync(plan.Identity, new RunCommit(report, next, work.Plan(changed, acknowledge)), ct);
            committed = true;
            _progress?.Report(table.Name, "committed", stats.RowsLoaded);
            await work.DrainAsync(ct);
            PipelineMetrics.Observe(sourceId, sinkId, report);
            return report;
        }
        catch (Exception ex)
        {
            var failure = PluginFailure.ForReport(config, table, ex);
            var report = stats.Report(table.Name, mode, started, failure);
            PipelineMetrics.Observe(sourceId, sinkId, report);
            _diagnosticLog?.Error($"sync_failed: {table.Name}, {mode}, committed={committed}", failure);
            if (!committed) await _stateStore.SaveSyncReportAsync(report, CancellationToken.None);
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            await TryNotifySyncFailureAsync(config, report, ct);
            return report;
        }
    }

    private static async Task<(TableSyncConfig Resolved, TableSchema? Schema)> ResolveAndVerifySchemaAsync(
        SourceReader source, TableSyncConfig table, string? previousFingerprint, CancellationToken ct)
    {
        if (!source.HasBoundary && table.Columns.Count != 0 && table.Transforms.Count == 0 &&
            string.IsNullOrWhiteSpace(table.ExpectedSchemaFingerprint) && string.IsNullOrWhiteSpace(previousFingerprint))
        {
            return (table, null);
        }

        var schema = await source.DescribeAsync(table, ct);
        if (schema.Columns.Count == 0) throw new InvalidOperationException("source_schema_empty");
        foreach (var pinned in new[] { table.ExpectedSchemaFingerprint, previousFingerprint })
        {
            if (!string.IsNullOrWhiteSpace(pinned) && !SchemaFingerprint.Matches(pinned, schema, table))
                throw new InvalidOperationException($"source_schema_changed: {table.Name}");
        }

        var projected = SchemaFingerprint.Project(schema, table);
        var resolved = table with
        {
            Columns = projected.Select(c => c.Name).ToList(),
            PrimaryKeys = table.PrimaryKeys.Count == 0
                ? schema.Columns.Where(c => c.IsPrimaryKey).Select(c => c.Name).ToList() : table.PrimaryKeys,
            ResolvedSchema = schema
        };
        if (!source.External && resolved.UpdateTimeColumn is { Length: > 0 } column &&
            resolved.IncrementalStrategy == IncrementalStrategy.UpdateTime &&
            !resolved.Columns.Contains(column, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("update_column_missing");
        return (resolved, schema);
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

        return new SyncWatermark(maxTime, maxSeq, DateTimeOffset.UtcNow, observed.SchemaFingerprint ?? previous?.SchemaFingerprint,
            InitialFloor: previous?.InitialFloor);
    }
}
