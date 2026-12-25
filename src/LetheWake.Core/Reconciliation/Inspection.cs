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
        LetheWakeConfig config, TableSyncConfig table, TablePlan plan, SourceReader source, bool heal,
        ExecutionPlanBinding trustedBinding, PreflightOperation? operation, CancellationToken ct)
    {
        // W2-04 R8: read-only inspection must be able to reconcile and report even when another
        // mapping/pipeline has unfinished work on the same target. CurrentAsync performs the
        // write-side incompatible-work guard and legacy checkpoint import; only the healing/rebuild
        // paths may consult it. The read-only path reads this identity's checkpoint and nothing else.
        var current = heal
            ? await CurrentAsync(plan, table, ct, import: true)
            : await Journal.GetCheckpointAsync(plan.Identity, ct);
        // W2-R1: heal=true is a dangerous target-mutating path. It resolves the real projected schema
        // (forceDescribe) so the unified gate probes the final output table with the complete column
        // types and keys; an empty schema stays a tolerated legacy shape. Read-only inspection keeps
        // its existing schema resolution and never caches target write readiness.
        var (input, schema) = heal
            ? await ResolveAndVerifySchemaAsync(source, table, current?.SchemaFingerprint, ct,
                forceDescribe: true, tolerateEmptySchema: true)
            : await ResolveAndVerifySchemaAsync(source, table, current?.SchemaFingerprint, ct);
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
            // W1-04: a real write path (heal=true) resolves the run-level compression once before the
            // target opens. The read-only inspection path (heal=false) only verifies existing state
            // and must never issue a capability probe or be blocked by an unknown compression answer.
            var negotiatedCompression = heal
                ? await RunCompressionResolver.ResolveAsync(config, chain?.OutputTable ?? input, target, ct)
                : RunCompressionResolver.RecoveryOnly(config);
            var destination = IBatchTarget.Open(config, chain?.OutputTable ?? input, target, negotiatedCompression);
            // W2-R1: the authority for every dangerous partition mutation is 01's unified gate, evaluated
            // against this frozen snapshot's final projected output table/schema and trusted binding.
            // Only heal=true constructs it; read-only inspection (heal=false, operation=null) never does.
            RepairExecutionGate? executionGate = null;
            if (heal)
            {
                if (!operation.HasValue) throw new InvalidOperationException("repair_operation_required");
                executionGate = new RepairExecutionGate(config, input, chain?.OutputTable ?? input, schema,
                    chain?.OutputSchema ?? schema, trustedBinding, binding, target, Journal, operation.Value);
            }
            // W2-04 R1: the trusted binding from this same frozen snapshot travels with the repair so
            // the recovery operation gate always adjudicates against the run's one trusted identity.
            var repair = new PartitionRepair(Journal, destination, plan.Identity, input, source,
                work, _progress, _diagnosticLog, chain, binding, trustedBinding, executionGate);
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
        using var runDiagnostics = BeginRunDiagnostics(config, table, SyncMode.PartitionRebuild, started);
        var stats = new TransferStatistics();

        // W2-04 R1: freeze the caller's config/table and derive the single trusted binding
        // synchronously, before any await or side effect. Every later stage (lease, source read,
        // transform, target, repair, recovery, report) consumes only these frozen copies.
        Exception? freezeFailure = null;
        LetheWakeConfig frozenConfig = config;
        TableSyncConfig frozenTable = table;
        ExecutionPlanBinding? trustedBinding = null;
        try
        {
            var context = ExecutionBindingFactory.CreateContext(config, table);
            frozenConfig = context.GetFrozenConfig();
            frozenTable = context.GetFrozenTable();
            trustedBinding = context.Binding;
        }
        catch (Exception ex)
        {
            freezeFailure = ex;
        }

        await _stateStore.InitializeAsync(ct);
        try
        {
            if (freezeFailure is not null) throw freezeFailure;
            var trusted = trustedBinding!;
            var plan = trusted.Plan;
            await using var lease = await ExecutionLease.AcquireAsync(_stateStore, frozenConfig, frozenTable, plan, false, ct);
            PlanCompiler.Require(frozenConfig, frozenTable, _registry, "heal-partition");
            await using var source = new SourceReader(frozenConfig, frozenTable, _registry);
            var (repairs, work, destination, chain) = await OpenRepairAsync(frozenConfig, frozenTable, plan, source,
                true, trusted, PreflightOperation.RebuildPartition, ct);
            using var chainLease = chain;
            await using var targetLease = destination;
            var recovered = await repairs.RecoverAsync(ct);
            await work.DrainAsync(ct);
            if (recovered.Contains(partitionDay))
            {
                // Already repaired by the recovered operation in this call: it is a recovery, not a
                // new write. The recovered report keeps RowsLoaded/RowsRead/BatchesSent at zero.
                _diagnosticLog?.Info($"partition_recovered_already_verified: {frozenTable.Name}, {partitionDay:yyyy-MM-dd}");
                var recoveredReport = stats.Report(frozenTable.Name, SyncMode.PartitionRebuild, started);
                runDiagnostics.Complete(CompleteSyncDiagnostics(runDiagnostics, recoveredReport));
                return recoveredReport;
            }

            var report = await repairs.RunAsync(partitionDay, true, stats, ct);
            await work.DrainAsync(ct);
            runDiagnostics.Complete(CompleteSyncDiagnostics(runDiagnostics, report));
            return report;
        }
        catch (Exception ex)
        {
            var failure = PluginFailure.ForReport(frozenConfig, frozenTable, ex);
            var report = stats.Report(frozenTable.Name, SyncMode.PartitionRebuild, started, failure);
            runDiagnostics.Complete(CompleteSyncDiagnostics(runDiagnostics, report));
            _diagnosticLog?.Error($"partition_rebuild_failed: {frozenTable.Name}, {partitionDay}", failure);
            await _stateStore.SaveSyncReportAsync(report, CancellationToken.None);
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            await TryNotifySyncFailureAsync(frozenConfig, report, ct);
            return report;
        }
    }

    public async Task<InspectionReport> RunInspectionAsync(LetheWakeConfig config, TableSyncConfig table,
        bool? autoHealOverride, CancellationToken ct)
    {
        var checkedAt = DateTimeOffset.UtcNow;
        using var runDiagnostics = BeginRunDiagnostics(config, table, null, checkedAt);
        var today = DateOnly.FromDateTime(DateTime.Now);

        // W2-04 R1: freeze first, synchronously, exactly like RunTableSyncAsync. A stale table is
        // rejected before any lease, source read, target write or state migration.
        Exception? freezeFailure = null;
        LetheWakeConfig frozenConfig = config;
        TableSyncConfig frozenTable = table;
        ExecutionPlanBinding? trustedBinding = null;
        try
        {
            var context = ExecutionBindingFactory.CreateContext(config, table);
            frozenConfig = context.GetFrozenConfig();
            frozenTable = context.GetFrozenTable();
            trustedBinding = context.Binding;
        }
        catch (Exception ex)
        {
            freezeFailure = ex;
        }

        var hotStart = today.AddDays(1 - Math.Max(1, frozenConfig.Inspection.HotWindowDays));
        var start = hotStart;
        var end = today;
        IReadOnlyList<PartitionDiff> differences = [];
        var healed = new List<DateOnly>();
        var heal = autoHealOverride ?? frozenConfig.Inspection.AutoHealOnMismatch;
        InspectionReport? coldReport = null;
        await _stateStore.InitializeAsync(ct);
        try
        {
            if (freezeFailure is not null)
            {
                // Legacy no-op compatibility: clearing PartitionColumn on an otherwise identical
                // frozen table has always meant "skip this unpartitioned table". Preserve
                // Skipped=true without using the caller table for any lease/read/write, while
                // still rejecting every other stale-table difference.
                if (string.IsNullOrWhiteSpace(table.PartitionColumn) &&
                    freezeFailure is InvalidOperationException &&
                    freezeFailure.Message.StartsWith("execution_binding_stale_table", StringComparison.Ordinal) &&
                    IsUnpartitionedSkipProjection(config, table))
                {
                    var skipped = new InspectionReport(table.Name, hotStart, today, checkedAt, [], [], true, Skipped: true);
                    await _stateStore.SaveInspectionReportAsync(skipped, ct);
                    runDiagnostics.Complete(CompleteInspectionDiagnostics(runDiagnostics, skipped));
                    return skipped;
                }

                throw freezeFailure;
            }

            var trusted = trustedBinding!;
            var plan = trusted.Plan;
            await using var lease = await ExecutionLease.AcquireAsync(_stateStore, frozenConfig, frozenTable, plan, false, ct);
            if (string.IsNullOrWhiteSpace(frozenTable.PartitionColumn))
            {
                var skipped = new InspectionReport(frozenTable.Name, hotStart, today, checkedAt, [], [], true, Skipped: true);
                await _stateStore.SaveInspectionReportAsync(skipped, ct);
                runDiagnostics.Complete(CompleteInspectionDiagnostics(runDiagnostics, skipped));
                return skipped;
            }

            PlanCompiler.Require(frozenConfig, frozenTable, _registry, heal ? "inspect-heal" : "inspect-readonly");
            await using var source = new SourceReader(frozenConfig, frozenTable, _registry);
            var (repairs, work, destination, chain) = await OpenRepairAsync(frozenConfig, frozenTable, plan, source,
                heal, trusted, heal ? PreflightOperation.InspectAutoHeal : null, ct);
            using var chainLease = chain;
            await using var targetLease = destination;
            if (heal)
            {
                await repairs.RecoverAsync(ct);
                await work.DrainAsync(ct);
            }

            DateOnly? nextColdCursor = null;
            // Tracks whether any inspected range needed a repair in this invocation. A pure no-mismatch
            // auto-heal run still performs one InspectAutoHeal admission check after the ranges complete.
            var sawDifference = false;

            async Task<InspectionReport> InspectRangeAsync(DateOnly from, DateOnly to)
            {
                start = from;
                end = to;
                differences = [];
                healed = [];
                _progress?.Report(frozenTable.Name, "inspect-source", 0);
                var left = await repairs.ExpectedAsync(from, to, ct);
                _progress?.Report(frozenTable.Name, "inspect-target", left.Count);
                var right = await repairs.FormalRangeAsync(from, to, ct);
                differences = PartitionDiffer.Diff(left, right, 0);
                if (differences.Count > 0) sawDifference = true;
                if (heal)
                {
                    foreach (var diff in differences)
                    {
                        await repairs.RunAsync(diff.PartitionDay, frozenConfig.Inspection.RefreshMvAfterHeal, new TransferStatistics(), ct);
                        healed.Add(diff.PartitionDay);
                    }
                    await work.DrainAsync(ct);
                }
                else if (differences.Count > 0)
                {
                    _diagnosticLog?.Info($"inspection_readonly_mismatch: {frozenTable.Name}, {from:yyyy-MM-dd}..{to:yyyy-MM-dd}, mismatches={differences.Count}, pending_review=true");
                }
                var report = new InspectionReport(frozenTable.Name, from, to, DateTimeOffset.UtcNow, differences, healed,
                    true, VerifiedPartitions: healed.ToArray(), IsCold: to < hotStart);
                await _stateStore.SaveInspectionReportAsync(report, ct);
                if (differences.Count > 0) await TryNotifyInspectionMismatchAsync(frozenConfig, report, ct);
                return report;
            }

            if (frozenConfig.Inspection.ColdStartDay is { } earliest && earliest < hotStart)
            {
                var next = await Journal.GetColdCursorAsync(plan.Identity, ct) ?? earliest;
                if (next < earliest || next >= hotStart) next = earliest;
                var last = next.AddDays(Math.Min(frozenConfig.Inspection.ColdDaysPerRun, hotStart.DayNumber - next.DayNumber) - 1);
                coldReport = await InspectRangeAsync(next, last);
                nextColdCursor = last.AddDays(1) >= hotStart ? earliest : last.AddDays(1);
            }

            var hot = await InspectRangeAsync(hotStart, today);
            if (heal && !sawDifference)
            {
                // W2-R1: even with zero mismatches, autoHeal=true must agree with the InspectAutoHeal
                // preflight verdict (denied/incompatible target or blocking ledger state fails before any
                // write). Legacy target doubles without ITargetReadinessProbe stay NotChecked. Runs before
                // the cold cursor is advanced so a refused heal never moves progress.
                await repairs.EnsureHealAdmittedAsync(ct);
            }
            // W2-04: advance the cold cursor only after the whole invocation completed. A blocked
            // or failed heal (cold or hot) never moves the cursor.
            if (nextColdCursor is { } cursor)
            {
                await Journal.SaveColdCursorAsync(plan.Identity, cursor, ct);
            }
            var result = hot with { ColdReport = coldReport };
            runDiagnostics.Complete(CompleteInspectionDiagnostics(runDiagnostics, result));
            return result;
        }
        catch (Exception ex)
        {
            var failure = PluginFailure.ForReport(frozenConfig, frozenTable, ex);
            var report = new InspectionReport(frozenTable.Name, start, end, checkedAt, differences, healed, false,
                failure.Message, VerifiedPartitions: healed.ToArray(), IsCold: end < hotStart, ColdReport: coldReport);
            runDiagnostics.Complete(CompleteInspectionDiagnostics(runDiagnostics, report));
            _diagnosticLog?.Error($"inspection_failed: {frozenTable.Name}", failure);
            await _stateStore.SaveInspectionReportAsync(report, CancellationToken.None);
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            await TryNotifyInspectionFailureAsync(frozenConfig, report, ct);
            return report;
        }
    }

    /// <summary>
    /// True for the historical no-op shape "same table as the frozen configuration, only
    /// PartitionColumn cleared to request an explicit skipped inspection". Every other stale-table
    /// difference is rejected by the frozen execution binding.
    /// </summary>
    private static bool IsUnpartitionedSkipProjection(LetheWakeConfig config, TableSyncConfig table)
    {
        var configured = config.Tables.FirstOrDefault(t => string.Equals(t.Name, table.Name, StringComparison.Ordinal));
        return configured is not null &&
            !string.IsNullOrWhiteSpace(configured.PartitionColumn) &&
            BoundExecutionTableEquivalence.ProtectedDifferences(configured with { PartitionColumn = null }, table).Count == 0;
    }
}
