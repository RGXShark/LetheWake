using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Plugins;
using LetheWake.Core.Transforms;
using LetheWake.Core.Pipeline;
using LetheWake.Core.Recovery;

namespace LetheWake.Core.Reconciliation;

internal sealed class PartitionRepair(IRecoveryStore journal, IBatchTarget target, PipelineIdentity identity,
    TableSyncConfig input, SourceReader source,
    DownstreamWork work, IProgressSink? progress, IDiagnosticLog? log, TransformChain? transforms, string? binding)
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

    private async Task CleanupAsync(PendingOperation op)
    {
        try
        {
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
        if (pending.Any(op => op.Kind == OperationKind.Repair))
        {
            await EnsureSafeToSwapAsync(ct);
        }
        foreach (var op in pending)
        {
            if (op.Kind == OperationKind.Cleanup)
            {
                await CleanupAsync(op);
                continue;
            }
            if (op.Kind != OperationKind.Repair) continue;
            var day = op.Day!.Value;
            var exists = await Sink.ExistsAsync(Scope, op.Name, ct);
            if (exists is null) throw new InvalidOperationException($"partition_outcome_unknown: {op.Name}");
            if (exists.Value)
            {
                await VerifyStagedAsync(op, ct);
                await Sink.ReplaceAsync(Scope, day, op.Name, ct);
            }
            // Never issue REPLACE again when the original temporary partition is gone.
            var now = DateTimeOffset.UtcNow;
            var report = new SyncRunReport(table.Name, SyncMode.PartitionRebuild, op.SubmittedAt ?? now, now,
                op.SourceRows ?? op.Expected!.RowCount, op.Expected!.RowCount, 0, 0, true)
            {
                RowsSkippedByTransform = (op.SourceRows ?? op.Expected.RowCount) - op.Expected.RowCount
            };
            await FinishAsync(op, report, ct);
            recovered.Add(day);
        }
        return recovered;
    }

    public async Task<SyncRunReport> RunAsync(DateOnly day, bool refresh, TransferStatistics stats, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        await EnsureSafeToSwapAsync(ct);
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
            var pipeline = new TransferPipeline(target, journal, identity, input, table, progress, transforms, binding);
            await pipeline.RunAsync(SyncMode.PartitionRebuild, [new FullScanSplit($"day_{day:yyyyMMdd}")],
                (_, token) => source.Partition(input, day, token), null, name, stats, ct);
            if (stats.RowsEmitted != expected.RowCount) throw new InvalidOperationException("partition_row_count_mismatch");
            await VerifyStagedAsync(op, ct);
            var replacing = op with { Kind = OperationKind.Repair, State = OperationState.Replacing, SourceRows = stats.RowsRead };
            await journal.SaveOperationAsync(identity, replacing, ct);
            op = replacing;
            await Sink.ReplaceAsync(Scope, day, name, ct);
            progress?.Report(table.Name, "partition-replaced", stats.RowsLoaded);
            var report = stats.Report(table.Name, SyncMode.PartitionRebuild, started);
            await FinishAsync(op, report, ct);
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
            }
            throw;
        }
    }

    private async Task EnsureSafeToSwapAsync(CancellationToken ct)
    {
        // A prior PUT to the formal table may still publish after a replacement.
        if ((await journal.GetOpenBatchesAsync(identity, ct)).Any(b => b.TemporaryPartition is null))
            throw new InvalidOperationException("resume_sync_before_repair");
    }
}
