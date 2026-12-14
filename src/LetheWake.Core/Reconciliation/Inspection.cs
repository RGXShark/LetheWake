using LetheWake.Contracts;
using LetheWake.Core.Pipeline;
using LetheWake.Core.Plugins;
using LetheWake.Core.Transforms;
using LetheWake.Core.Planning;
using LetheWake.Core.Reconciliation;
using LetheWake.Core.Recovery;

namespace LetheWake.Core;

public sealed partial class SyncEngineService
{
    private async Task<(PartitionRepair Repairs, DownstreamWork Work, IBatchTarget Target, TransformChain? Chain)> OpenRepairAsync(
        LetheWakeConfig config, TableSyncConfig table, TablePlan plan, SourceReader source, bool heal, CancellationToken ct)
    {
        var current = await CurrentAsync(plan, table, ct, import: heal);
        var (input, schema) = await ResolveAndVerifySchemaAsync(source, table, current?.SchemaFingerprint, ct);
        var target = _registry.Resolve("sink", PlanCompiler.TargetId(config, table));
        var chain = PlanCompiler.CompileChain(input, schema, _registry, source.Provider, target);
        try
        {
            if (current?.OutputFingerprint is { } saved && saved != chain?.OutputSchema.Fingerprint)
                throw new InvalidOperationException("transform_schema_changed");
            var binding = PlanCompiler.Binding(config, input, _registry, chain?.OutputSchema.Fingerprint);
            if (heal) await CheckBindingsAsync(plan.Identity, binding, target.Descriptor.Id, ct);
            var downstream = target is BuiltInTarget builtIn ? new DorisDownstream(builtIn.Adapter, config.Doris) : null;
            var work = new DownstreamWork(_stateStore, Journal, downstream, downstream, plan.Identity, config, input,
                source, _progress, _diagnosticLog, binding);
            var destination = IBatchTarget.Open(config, chain?.OutputTable ?? input, target);
            var repair = new PartitionRepair(Journal, destination, plan.Identity, input, source,
                work, _progress, _diagnosticLog, chain, binding);
            return (repair, work, destination, chain);
        }
        catch
        {
            chain?.Dispose();
            throw;
        }
    }

    public async Task<SyncRunReport> RebuildPartitionAsync(LetheWakeConfig config, TableSyncConfig table,
        DateOnly partitionDay, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var stats = new TransferStatistics();
        await _stateStore.InitializeAsync(ct);
        try
        {
            var plan = TablePlan.Create(config, table);
            await using var lease = await ExecutionLease.AcquireAsync(_stateStore, config, table, plan, false, ct);
            PlanCompiler.Require(config, table, _registry, "heal-partition");
            await using var source = new SourceReader(config, table, _registry);
            var (repairs, work, destination, chain) = await OpenRepairAsync(config, table, plan, source, true, ct);
            using var chainLease = chain;
            await using var targetLease = destination;
            var recovered = await repairs.RecoverAsync(ct);
            await work.DrainAsync(ct);
            if (recovered.Contains(partitionDay)) return stats.Report(table.Name, SyncMode.PartitionRebuild, started);
            var report = await repairs.RunAsync(partitionDay, true, stats, ct);
            await work.DrainAsync(ct);
            return report;
        }
        catch (Exception ex)
        {
            var failure = PluginFailure.ForReport(config, table, ex);
            var report = stats.Report(table.Name, SyncMode.PartitionRebuild, started, failure);
            _diagnosticLog?.Error($"partition_rebuild_failed: {table.Name}, {partitionDay}", failure);
            await _stateStore.SaveSyncReportAsync(report, CancellationToken.None);
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            await TryNotifySyncFailureAsync(config, report, ct);
            return report;
        }
    }

    public async Task<InspectionReport> RunInspectionAsync(LetheWakeConfig config, TableSyncConfig table,
        bool? autoHealOverride, CancellationToken ct)
    {
        var checkedAt = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(DateTime.Now);
        var hotStart = today.AddDays(1 - Math.Max(1, config.Inspection.HotWindowDays));
        var start = hotStart;
        var end = today;
        IReadOnlyList<PartitionDiff> differences = [];
        var healed = new List<DateOnly>();
        var heal = autoHealOverride ?? config.Inspection.AutoHealOnMismatch;
        InspectionReport? coldReport = null;
        await _stateStore.InitializeAsync(ct);
        try
        {
            var plan = TablePlan.Create(config, table);
            await using var lease = await ExecutionLease.AcquireAsync(_stateStore, config, table, plan, false, ct);
            if (string.IsNullOrWhiteSpace(table.PartitionColumn))
            {
                var skipped = new InspectionReport(table.Name, hotStart, today, checkedAt, [], [], true, Skipped: true);
                await _stateStore.SaveInspectionReportAsync(skipped, ct);
                return skipped;
            }
            PlanCompiler.Require(config, table, _registry, heal ? "inspect-heal" : "inspect-readonly");
            await using var source = new SourceReader(config, table, _registry);
            var (repairs, work, destination, chain) = await OpenRepairAsync(config, table, plan, source, heal, ct);
            using var chainLease = chain;
            await using var targetLease = destination;
            if (heal)
            {
                await repairs.RecoverAsync(ct);
                await work.DrainAsync(ct);
            }

            async Task<InspectionReport> InspectRangeAsync(DateOnly from, DateOnly to)
            {
                start = from;
                end = to;
                differences = [];
                healed = [];
                _progress?.Report(table.Name, "inspect-source", 0);
                var left = await repairs.ExpectedAsync(from, to, ct);
                _progress?.Report(table.Name, "inspect-target", left.Count);
                var right = await repairs.FormalRangeAsync(from, to, ct);
                differences = PartitionDiffer.Diff(left, right, 0);
                if (heal)
                {
                    foreach (var diff in differences)
                    {
                        await repairs.RunAsync(diff.PartitionDay, config.Inspection.RefreshMvAfterHeal, new TransferStatistics(), ct);
                        healed.Add(diff.PartitionDay);
                    }
                    await work.DrainAsync(ct);
                }
                var report = new InspectionReport(table.Name, from, to, DateTimeOffset.UtcNow, differences, healed,
                    true, VerifiedPartitions: healed.ToArray(), IsCold: to < hotStart);
                await _stateStore.SaveInspectionReportAsync(report, ct);
                if (differences.Count > 0) await TryNotifyInspectionMismatchAsync(config, report, ct);
                return report;
            }

            if (config.Inspection.ColdStartDay is { } earliest && earliest < hotStart)
            {
                var next = await Journal.GetColdCursorAsync(plan.Identity, ct) ?? earliest;
                if (next < earliest || next >= hotStart) next = earliest;
                var last = next.AddDays(Math.Min(config.Inspection.ColdDaysPerRun, hotStart.DayNumber - next.DayNumber) - 1);
                coldReport = await InspectRangeAsync(next, last);
                await Journal.SaveColdCursorAsync(plan.Identity, last.AddDays(1) >= hotStart ? earliest : last.AddDays(1), ct);
            }

            var hot = await InspectRangeAsync(hotStart, today);
            return hot with { ColdReport = coldReport };
        }
        catch (Exception ex)
        {
            var failure = PluginFailure.ForReport(config, table, ex);
            var report = new InspectionReport(table.Name, start, end, checkedAt, differences, healed, false,
                failure.Message, VerifiedPartitions: healed.ToArray(), IsCold: end < hotStart, ColdReport: coldReport);
            _diagnosticLog?.Error($"inspection_failed: {table.Name}", failure);
            await _stateStore.SaveInspectionReportAsync(report, CancellationToken.None);
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            await TryNotifyInspectionFailureAsync(config, report, ct);
            return report;
        }
    }
}
