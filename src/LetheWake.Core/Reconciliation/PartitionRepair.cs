using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Plugins;
using LetheWake.Core.Planning;
using LetheWake.Core.Transforms;
using LetheWake.Core.Pipeline;
using LetheWake.Core.Recovery;

namespace LetheWake.Core.Reconciliation;

internal sealed class PartitionRepair(IRecoveryStore journal, IBatchTarget target, PipelineIdentity identity,
    TableSyncConfig input, SourceReader source,
    DownstreamWork work, IProgressSink? progress, IDiagnosticLog? log, TransformChain? transforms, string? binding,
    ExecutionPlanBinding? trustedBinding = null, RepairExecutionGate? executionGate = null)
{
    private readonly TableSyncConfig table = transforms?.OutputTable ?? input;

    private PartitionScope Scope => PartitionScopes.For(table, table.TargetTable);
    private IAtomicPartitionRepair Sink => target.Inspector as IAtomicPartitionRepair
        ?? throw new InvalidOperationException("plugin_capability_unsupported: repair");

    public Task<IReadOnlyList<PartitionFingerprint>> FormalRangeAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
        target.Inspector?.InspectAsync(Scope, from, to, ct) ?? throw new InvalidOperationException("plugin_capability_unsupported: inspect");

    public async Task<IReadOnlyList<PartitionFingerprint>> ExpectedAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (transforms is null) return await source.FingerprintsAsync(input, from, to, ct);
        // Re-read independently. Never derive the expected fingerprint from the uploaded batch.
        var partitions = new List<PartitionFingerprint>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            var fingerprint = await transforms.FingerprintAsync(source.Partition(input, day, ct), day, ct);
            if (fingerprint.RowCount > 0) partitions.Add(fingerprint);
            if (day == to) break;
        }
        return partitions;
    }

    private static PartitionFingerprint Single(IReadOnlyList<PartitionFingerprint> values, DateOnly day)
    {
        if (values.Count == 0) return new PartitionFingerprint(day, 0, null);
        if (values.Count != 1 || values[0].PartitionDay != day) throw new InvalidOperationException("partition_range_invalid");
        return values[0];
    }

    private async Task<PartitionFingerprint> SourceAsync(DateOnly day, CancellationToken ct) =>
        Single(await ExpectedAsync(day, day, ct), day);

    private async Task<PartitionFingerprint> FormalAsync(DateOnly day, CancellationToken ct) =>
        Single(await FormalRangeAsync(day, day, ct), day);

    private async Task VerifyStagedAsync(PendingOperation op, CancellationToken ct)
    {
        var day = op.Day!.Value;
        var staged = Single(await Sink.InspectTemporaryAsync(Scope, day, op.Name, ct), day);
        if (staged != op.Expected) throw new InvalidOperationException($"temporary_partition_mismatch: {day}");
        if (await SourceAsync(day, ct) != op.Expected) throw new InvalidOperationException($"source_partition_changed: {day}");
    }

    private async Task FinishAsync(PendingOperation op, SyncRunReport report, CancellationToken ct)
    {
        var day = op.Day!.Value;
        if (await FormalAsync(day, ct) != op.Expected || await SourceAsync(day, ct) != op.Expected)
            throw new InvalidOperationException($"partition_recheck_failed: {day}");
        await journal.CommitAsync(identity, new RunCommit(report, null,
            work.Plan(op.DefinitionHash != "no-refresh"), op.Id, op.Name), ct);
    }

    // ----- W2-04: recovery operation gate (02's recovery ledger contract) ------------------------
    //
    // Every dangerous partition mutation (create temp/write, replace, drop, recover) is admitted
    // only by RecoveryOperationGate against the same trusted ExecutionPlanBinding and plan binding
    // hash as the current run. The active own operation is passed explicitly so the just-written,
    // fully verified temporary batch is an owned label (never self-locks), while unresolved/missing
    // count/foreign/stale-binding work always blocks with its precise machine reason code.

    private async Task<RecoveryOperationGateDecision?> EvaluateGateAsync(RecoveryOperationKind operation,
        string? activeTemporaryPartition, string? activeOperationId, DateOnly? targetPartitionDay, CancellationToken ct)
    {
        if (trustedBinding is null) return null;
        var request = new RecoveryOperationGateRequest
        {
            Identity = identity,
            TrustedBinding = trustedBinding,
            Operation = operation,
            ActiveTemporaryPartition = activeTemporaryPartition,
            ActiveOperationId = activeOperationId,
            TargetPartitionDay = targetPartitionDay,
            NowUtc = DateTimeOffset.UtcNow
        };
        return await RecoveryOperationGate.EvaluateAsync(journal, request, binding, ct);
    }

    private async Task EnsureAllowedAsync(RecoveryOperationKind operation, string? activeTemporaryPartition,
        string? activeOperationId, DateOnly? targetPartitionDay, CancellationToken ct)
    {
        var decision = await EvaluateGateAsync(operation, activeTemporaryPartition, activeOperationId, targetPartitionDay, ct);
        if (decision is null)
        {
            // Defensive legacy path for a directly constructed caller without a trusted binding; every
            // engine entry point now passes one. Keep the old formal-table guard for that path.
            var legacyOpen = await journal.GetOpenBatchesAsync(identity, ct);
            if (legacyOpen.Any(b => b.TemporaryPartition is null))
                throw new InvalidOperationException("resume_sync_before_repair");
            return;
        }

        if (decision.Allowed) return;

        var code = decision.BlockerCode ?? RecoveryOperationGateCodes.UnresolvedBatches;
        if (code == RecoveryOperationGateCodes.MappingHasUnfinishedWork &&
            decision.BlockingLabels.Count == 0 &&
            journal is IRecoveryInventory)
        {
            // The gate's ITargetHistory.HasOtherMappingAsync is a conservative signal over *closed*
            // committed checkpoints of another mapping on the same target (the inventory itself has
            // no open label to show). The engine explicitly supports switching a table between
            // compatible mapping strategies (e.g. UpdateTime -> ordered MLOG; see
            // RecoveryBindingAuditor.AuditOldWorkAsync) once no open work remains. Only the
            // label-less closed-history signal is admitted here: any real other-mapping/pipeline
            // open work contributes BlockingLabels and still blocks, and stores without inventory
            // keep the gate's conservative fallback without this exception.
            return;
        }

        if (operation == RecoveryOperationKind.PartitionRebuild &&
            code == RecoveryOperationGateCodes.UnresolvedBatches)
        {
            // Compatibility with the established repair contract (JournalRecoveryTests:
            // AWriteToTheFormalTableStillInFlightBlocksAllPartitionSwaps): when the unresolved
            // batches are all formal-table writes, a rebuild must first resume/finish sync. The
            // decision stays refused (zero writes); the gate's primary code remains the prefix and
            // the historical alias stays in the detail for existing consumers.
            var open = await journal.GetOpenBatchesAsync(identity, ct);
            if (open.Count > 0 && open.All(b => b.TemporaryPartition is null))
                code = $"{code}: {RecoveryOperationGateCodes.ResumeSyncBeforeRepair}";
        }

        throw new InvalidOperationException(code);
    }

    /// <summary>
    /// W2-R1: every dangerous partition mutation must pass the unified 01 gate (recovery ledger + target
    /// write privilege/structure on the final projected table) at the execution point. The engine always
    /// supplies a <see cref="RepairExecutionGate"/> for heal=true; only a directly constructed legacy
    /// caller without one falls back to the ledger-only gate.
    /// </summary>
    private async Task EnsureDangerousOperationAllowedAsync(RecoveryOperationKind operation,
        string? activeTemporaryPartition, string? activeOperationId, DateOnly? targetPartitionDay,
        CancellationToken ct)
    {
        if (executionGate is not null)
        {
            await executionGate.EvaluateAsync(operation, activeTemporaryPartition, activeOperationId,
                targetPartitionDay, ct).ConfigureAwait(false);
            return;
        }

        await EnsureAllowedAsync(operation, activeTemporaryPartition, activeOperationId, targetPartitionDay, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// W2-R1: an explicit auto-heal inspection that observed no mismatch still must agree with the
    /// InspectAutoHeal preflight verdict before it may succeed; denied/incompatible targets and blocking
    /// ledger state are refused with zero writes. A target without the optional probe stays NotChecked.
    /// </summary>
    public Task EnsureHealAdmittedAsync(CancellationToken ct) =>
        EnsureDangerousOperationAllowedAsync(RecoveryOperationKind.PartitionRebuild, null, null, null, ct);

    private async Task CleanupAsync(PendingOperation op, CancellationToken ct = default)
    {
        try
        {
            // W2-04: never drop through a stale/foreign ledger. Only this cleanup's own verified
            // temporary batches are exempt (OwnedLabels); an unresolved batch, a batch belonging to
            // another temporary partition/mapping, or another open repair/cleanup blocks the drop.
            await EnsureAllowedAsync(RecoveryOperationKind.PartitionRecover, op.Name, op.Id, op.Day, ct);
            await Sink.DropAsync(Scope, op.Name, CancellationToken.None);
            await journal.SaveOperationAsync(identity, op with
            {
                Kind = OperationKind.Cleanup, State = OperationState.Completed
            }, CancellationToken.None);
        }
        catch (Exception error)
        {
            log?.Error($"partition_cleanup_failed: {op.Name}", error);
            await journal.SaveOperationAsync(identity, op with
            {
                Kind = OperationKind.Cleanup, Error = error.GetType().Name
            }, CancellationToken.None);
            throw;
        }
    }

    public async Task<HashSet<DateOnly>> RecoverAsync(CancellationToken ct)
    {
        var recovered = new HashSet<DateOnly>();
        var pending = await journal.GetPendingAsync(identity, ct);

        // Cleanups first: a cleanup is proven safe by the gate before its DROP (unresolved or foreign
        // temporary/open work blocks it and leaves both the pending operation and the site intact).
        foreach (var cleanup in pending.Where(op => op.Kind == OperationKind.Cleanup).ToArray())
        {
            await CleanupAsync(cleanup, ct);
        }

        // Re-read: a completed cleanup is closed and no longer blocks the active repair.
        pending = await journal.GetPendingAsync(identity, ct);
        foreach (var op in pending)
        {
            ct.ThrowIfCancellationRequested();
            if (op.Kind != OperationKind.Repair) continue;
            if (op.Day is not { } day) throw new InvalidOperationException("partition_day_missing");
            var exists = await Sink.ExistsAsync(Scope, op.Name, ct);
            if (exists is null) throw new InvalidOperationException($"partition_outcome_unknown: {op.Name}");
            if (exists.Value)
            {
                // W2-04 R7 + W2-R1: the complete ledger AND final-target readiness gate runs before
                // staged verification and again before the swap. A revoked target permission/structure
                // or a Dispatched/UNKNOWN or VISIBLE-without-counts batch, a stale binding, or another
                // pending repair/cleanup blocks here: zero Replace, zero Refresh, site and pending preserved.
                await EnsureDangerousOperationAllowedAsync(RecoveryOperationKind.PartitionRecover,
                    op.Name, op.Id, day, ct);
                await VerifyStagedAsync(op, ct);
                // Re-evaluate right before the swap: the decision must still hold after the independent
                // staged/source fingerprint reads, including target write privilege and schema facts.
                await EnsureDangerousOperationAllowedAsync(RecoveryOperationKind.PartitionRecover,
                    op.Name, op.Id, day, ct);
                await Sink.ReplaceAsync(Scope, day, op.Name, ct);
                log?.Info($"partition_replaced_pending_verification: {table.Name}, {day:yyyy-MM-dd}, {op.Name}");
            }
            else
            {
                // The temporary partition is already gone: only a read-only FinishAsync (formal/source
                // fingerprint recheck + commit) remains, so the ledger ownership gate alone applies. A
                // denied/unknown write privilege must not block this post-replacement verification.
                await EnsureAllowedAsync(RecoveryOperationKind.PartitionRecover, op.Name, op.Id, day, ct);
            }
            // Never issue REPLACE again when the original temporary partition is gone. FinishAsync
            // still requires formal and source fingerprints to equal the persisted expectation; a
            // failed post-check leaves the pending operation in place (partition_recheck_failed).
            var now = DateTimeOffset.UtcNow;
            var report = new SyncRunReport(table.Name, SyncMode.PartitionRebuild, op.SubmittedAt ?? now, now,
                op.SourceRows ?? op.Expected!.RowCount, op.Expected!.RowCount, 0, 0, true)
            {
                RowsSkippedByTransform = (op.SourceRows ?? op.Expected.RowCount) - op.Expected.RowCount
            };
            await FinishAsync(op, report, ct);
            recovered.Add(day);
            log?.Info($"partition_recovered: {table.Name}, {day:yyyy-MM-dd}, {op.Name}");
        }
        return recovered;
    }

    public async Task<SyncRunReport> RunAsync(DateOnly day, bool refresh, TransferStatistics stats, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        // W2-04 R5/R6 + W2-R1: before ANY temporary allocation/create/write, the complete ledger AND
        // final-target readiness gate must allow this rebuild. Any existing formal-table or
        // temporary-partition unresolved/visible-count-missing/foreign/mapping work, denied target
        // permission or incompatible target structure blocks with zero writes.
        await EnsureDangerousOperationAllowedAsync(RecoveryOperationKind.PartitionRebuild, null, null, day, ct);
        if (string.IsNullOrWhiteSpace(table.PartitionColumn)) throw new InvalidOperationException("partition_required");
        var expected = await SourceAsync(day, ct);
        if (expected.RowCount > 0 && expected.HashChecksum is null && expected.NumericChecksum is null)
            throw new InvalidOperationException("partition_checksum_required");

        var legacy = Sink as ILegacyTemporaryName;
        var name = legacy?.RequiresAllocation == true
            ? await legacy.AllocateAsync(day, ct) : $"tp_{day:yyyyMMdd}_{Guid.NewGuid():N}";
        var op = new PendingOperation(Guid.NewGuid().ToString("N"), OperationKind.Cleanup, name,
            Day: day, Expected: expected, SubmittedAt: started, DefinitionHash: refresh ? "refresh" : "no-refresh") { Binding = binding };
        await journal.SaveOperationAsync(identity, op, ct);
        try
        {
            if (legacy?.RequiresAllocation != true) await Sink.CreateAsync(Scope, day, name, ct);
            // W1-01/05-C2 wiring for partition rebuild too, when a trusted binding was supplied.
            var pipelineOptions = trustedBinding is null
                ? null
                : RecoveryRunOptionsBuilder.Build(trustedBinding, journal, target);
            var pipeline = new TransferPipeline(target, journal, identity, input, table, progress, transforms, binding,
                options: pipelineOptions);
            await pipeline.RunAsync(SyncMode.PartitionRebuild, [new FullScanSplit($"day_{day:yyyyMMdd}")],
                (_, token) => source.Partition(input, day, token), null, name, stats, ct);
            if (stats.RowsEmitted != expected.RowCount) throw new InvalidOperationException("partition_row_count_mismatch");
            await VerifyStagedAsync(op, ct);
            var replacing = op with { Kind = OperationKind.Repair, State = OperationState.Replacing, SourceRows = stats.RowsRead };
            await journal.SaveOperationAsync(identity, replacing, ct);
            op = replacing;
            // W2-04 R5/R6 + W2-R1 second gate: this operation's own just-written, verified temporary
            // batches are owned labels (never self-lock). Unresolved/missing-counts/stale-binding/foreign
            // or newly appeared conflicting work, and target permission/structure revoked mid-write,
            // still stop before REPLACE with the temporary site and pending evidence preserved.
            await EnsureDangerousOperationAllowedAsync(RecoveryOperationKind.PartitionRebuild, name, op.Id, day, ct);
            await Sink.ReplaceAsync(Scope, day, name, ct);
            progress?.Report(table.Name, "partition-replaced", stats.RowsLoaded);
            log?.Info($"partition_replaced_pending_verification: {table.Name}, {day:yyyy-MM-dd}, {name}");
            var report = stats.Report(table.Name, SyncMode.PartitionRebuild, started);
            await FinishAsync(op, report, ct);
            log?.Info($"partition_repaired: {table.Name}, {day:yyyy-MM-dd}, {name}");
            return report;
        }
        catch (Exception failure)
        {
            if (op.Kind == OperationKind.Cleanup)
            {
                try { await CleanupAsync(op); }
                catch (Exception cleanupError) { throw new AggregateException(failure, cleanupError); }
            }
            else
            {
                // Preserve the swap evidence and temp name even when the network reply was lost.
                await journal.SaveOperationAsync(identity, op with { Error = failure.Message }, CancellationToken.None);
                log?.Info($"partition_pending_review: {table.Name}, {day:yyyy-MM-dd}, {op.Name}, code={PluginFailure.SafeCode(failure.Message)}");
            }
            throw;
        }
    }
}
