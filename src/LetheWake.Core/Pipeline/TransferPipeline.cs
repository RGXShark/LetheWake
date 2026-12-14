using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using LetheWake.Core.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Plugins;
using LetheWake.Core.Transforms;
using LetheWake.Core.Planning;
using LetheWake.Core.Translation;

namespace LetheWake.Core.Pipeline;

internal sealed class TransferStatistics
{
    public long RowsRead;
    public long RowsLoaded;
    public long RowsSkipped;
    public long RowsEmitted;
    public readonly ConcurrentDictionary<string, string> Decisions = new();
    public long BytesSent;
    public int BatchesSent;
    public bool HasPriorWrites;
    public SyncWatermark? Observed;

    public SyncRunReport Report(string table, SyncMode mode, DateTimeOffset started, Exception? error = null) =>
        new(table, mode, started, DateTimeOffset.UtcNow, RowsRead, RowsLoaded, BatchesSent, BytesSent,
            error is null, error?.Message)
        {
            RowsSkippedByTransform = RowsSkipped, RowsEmitted = RowsEmitted,
            DecisionDigest = Decisions.IsEmpty ? null : TablePlan.Hash(Decisions.OrderBy(p => p.Key, StringComparer.Ordinal))
        };
}

internal sealed class TransferPipeline(
    IBatchTarget sink,
    IRecoveryStore journal,
    PipelineIdentity identity,
    TableSyncConfig input,
    TableSyncConfig table,
    IProgressSink? progress, TransformChain? transforms = null, string? binding = null, string? through = null,
    bool reconcileExisting = false)
{
    private sealed record RawBatch(string Split, int Ordinal, long Rows, IEncodedBatch Buffer,
        long SourceRowEnd, string? Decisions);
    private readonly string _layout = TablePlan.Hash(new
    {
        Encoding = 1, input.BatchRowCount, input.MaxBatchBytes, input.Parallelism, input.WriteParallelism,
        Input = input.Columns, Output = table.Columns, ReconcileExisting = reconcileExisting
    });
    private readonly ConcurrentDictionary<(string, int), TransferBatch> _verified = new();
    private readonly string _runId = Guid.NewGuid().ToString("N");

    private static bool Valid(TransferBatch batch, StreamLoadResult receipt, TableSyncConfig target) =>
        receipt.State == LoadState.Visible && receipt.Label == batch.Label &&
        (receipt.TargetTable is null || receipt.TargetTable == target.TargetTable) &&
        receipt.LoadedRows == batch.ExpectedRows && receipt.FilteredRows == 0 &&
        (receipt.TotalRows is null || receipt.TotalRows == batch.ExpectedRows) &&
        receipt.UnselectedRows is null or 0;

    private async Task ConfirmAsync(TransferBatch batch, BatchResponse response)
    {
        var receipt = response.Receipt;
        if (batch.Receipt is { } prior) receipt = LoadEvidence.Combine(prior, receipt);
        if (batch.Evidence?.TransactionId is { } oldId && response.Evidence?.TransactionId is { } newId && oldId != newId)
            receipt = receipt with { Confirmation = LoadState.Pending, Message = LoadEvidence.Conflict };
        var accepted = Valid(batch, receipt, table);
        var failed = receipt.State == LoadState.Failed && receipt.Label == batch.Label &&
            (receipt.TargetTable is null || receipt.TargetTable == table.TargetTable);
        var stage = accepted ? BatchStage.Verified : failed ? BatchStage.Failed : BatchStage.Dispatched;
        // The remote call may have succeeded even if the caller cancelled in the meantime.
        await journal.RecordBatchAsync(identity, batch with { Receipt = receipt, Evidence = response.Evidence ?? batch.Evidence, Stage = stage }, CancellationToken.None);
        if (!accepted)
        {
            var code = failed ? "load_failed" : receipt.State == LoadState.Visible ? "load_count_unverified" : "load_pending";
            throw new InvalidOperationException(
                $"{code}: {batch.Label}, state={receipt.State}, expected={batch.ExpectedRows}, loaded={receipt.LoadedRows}, filtered={receipt.FilteredRows}, {receipt.Message}");
        }
    }

    private async Task ReconcileAsync(SyncMode mode, SyncWatermark? boundary, string? temporary,
        TransferStatistics stats, CancellationToken ct)
    {
        foreach (var batch in await journal.GetOpenBatchesAsync(identity, ct))
        {
            if (batch.TemporaryPartition != temporary) continue;
            if (batch.FormatVersion != 1 || !Enum.IsDefined(batch.Stage) || batch.Evidence is { FormatVersion: not 1 })
                throw new InvalidOperationException("recovery_format_unsupported");
            if (batch.Binding != binding || batch.LayoutHash is { } layout && layout != _layout ||
                batch.Through != through && batch.Stage != BatchStage.Prepared)
                throw new InvalidOperationException("recovery_binding_mismatch");
            if (batch.Stage == BatchStage.Prepared)
            {
                // No request is issued until the Dispatched transition is durable.
                await journal.RecordBatchAsync(identity, batch with { Stage = BatchStage.Failed }, ct);
                continue;
            }
            if (batch.Mode != mode) throw new InvalidOperationException($"recovery_mode_required: {batch.Mode}");

            if (batch.Stage == BatchStage.Dispatched)
            {
                await ConfirmAsync(batch, await sink.QueryAsync(batch.Label, ct));
            }

            else if (batch.Stage != BatchStage.Verified || batch.Receipt is null || !Valid(batch, batch.Receipt, table))
                throw new InvalidOperationException("recovery_receipt_invalid");

            stats.HasPriorWrites = true;
            if (boundary?.LastUpdateTime == batch.Boundary?.LastUpdateTime &&
                boundary?.LastSequence == batch.Boundary?.LastSequence && boundary?.Position == batch.Boundary?.Position)
            {
                if (!_verified.TryAdd((batch.Split, batch.Ordinal), batch))
                    throw new InvalidOperationException("duplicate_recovery_position");
            }
            else
            {
                throw new InvalidOperationException("recovery_boundary_changed");
            }
        }
    }

    public async Task RunAsync(SyncMode mode, IReadOnlyList<SplitSpec> splits,
        Func<SplitSpec, CancellationToken, IAsyncEnumerable<RowRecord>> read,
        SyncWatermark? boundary, string? temporary, TransferStatistics stats, CancellationToken ct)
    {
        await ReconcileAsync(mode, boundary, temporary, stats, ct);
        if (splits.Count == 0) throw new InvalidOperationException("empty_split_plan");
        var writers = !sink.Concurrent || mode != SyncMode.Full && table.IncrementalStrategy == IncrementalStrategy.OracleMlog
            ? 1 : table.WriteParallelism;
        var channel = Channel.CreateBounded<RawBatch>(new BoundedChannelOptions(Math.Max(2, writers))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = writers == 1,
            SingleWriter = splits.Count == 1
        });
        var validate = TargetKey.CreateValidator(input);
        var validateOutput = transforms is null ? null : TargetKey.CreateValidator(table);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ExceptionDispatchInfo? cause = null;
        var watermarkLock = new Lock();

        void Fail(Exception e)
        {
            if (Interlocked.CompareExchange(ref cause, ExceptionDispatchInfo.Capture(e), null) is null)
            {
                channel.Writer.TryComplete(e);
                stop.Cancel();
            }
        }

        async ValueTask Produce(SplitSpec split, CancellationToken token)
        {
            // Never contend on a shared counter for every row. Publish deltas before dispatch,
            // at progress intervals, and on every exit (including cancellation and source errors).
            int readDelta = 0, emittedDelta = 0, skippedDelta = 0;
            void PublishCounters(bool report)
            {
                if (readDelta == 0 && emittedDelta == 0 && skippedDelta == 0) return;
                var rows = Interlocked.Add(ref stats.RowsRead, readDelta);
                Interlocked.Add(ref stats.RowsEmitted, emittedDelta);
                if (skippedDelta > 0) Interlocked.Add(ref stats.RowsSkipped, skippedDelta);
                readDelta = emittedDelta = skippedDelta = 0;
                if (report) progress?.Report(table.Name, "read", rows);
            }
            try
            {
                using var encoder = sink.Encoder();
                using var decisions = transforms is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var decisionBuffer = decisions is null ? null : new ArrayBufferWriter<byte>();
                using var decisionWriter = decisionBuffer is null ? null : new Utf8JsonWriter(decisionBuffer);
                var splitKey = JsonSerializer.Serialize(split, split.GetType());
                int count = 0, ordinal = 0;
                long inputOffset = 0;
                DateTimeOffset? time = null;
                long? sequence = null;
                async Task Flush()
                {
                    PublishCounters(false);
                    if (count == 0) return;
                    var raw = new RawBatch(splitKey, ordinal++, count, encoder.Detach(), inputOffset,
                        decisions is null ? null : Convert.ToHexStringLower(decisions.GetCurrentHash()));
                    count = 0;
                    try
                    {
                        await channel.Writer.WriteAsync(raw, token);
                    }
                    catch
                    {
                        raw.Buffer.Dispose();
                        throw;
                    }
                }

                await foreach (var row in read(split, token).WithCancellation(token))
                {
                    token.ThrowIfCancellationRequested();
                    if (++readDelta == 4096) PublishCounters(true);
                    inputOffset++;
                    validate(row);
                    if (row.Values.Length != input.Columns.Count) throw new InvalidOperationException("projection_mismatch");
                    if (row.WatermarkTime.HasValue && (!time.HasValue || row.WatermarkTime > time)) time = row.WatermarkTime;
                    if (row.WatermarkSequence.HasValue && (!sequence.HasValue || row.WatermarkSequence > sequence)) sequence = row.WatermarkSequence;
                    var projected = transforms is null ? row : transforms.Apply(row,
                        snapshot: mode != SyncMode.Incremental && !reconcileExisting);
                    if (decisions is not null)
                    {
                        decisionBuffer!.ResetWrittenCount();
                        decisionWriter!.Reset(decisionBuffer);
                        JsonSerializer.Serialize(decisionWriter, row.Values);
                        decisionWriter.Flush();
                        decisions.AppendData(decisionBuffer.WrittenSpan);
                        decisions.AppendData(projected is null ? "skip"u8 : projected.Operation == RowOperation.Delete ? "delete"u8 : "emit"u8);
                    }
                    if (projected is null)
                    {
                        skippedDelta++;
                        continue;
                    }
                    validateOutput?.Invoke(projected);
                    var before = encoder.WrittenBytes;
                    encoder.AppendRow(projected);
                    if (encoder.WrittenBytes - before > table.MaxBatchBytes) throw new InvalidOperationException("row_too_large");
                    emittedDelta++;
                    if (++count >= table.BatchRowCount || encoder.WrittenBytes >= table.MaxBatchBytes) await Flush();
                }
                await Flush();
                if (decisions is not null) stats.Decisions[splitKey] = Convert.ToHexStringLower(decisions.GetHashAndReset());
                lock (watermarkLock)
                {
                    var current = stats.Observed;
                    if (current?.LastUpdateTime is { } t && (time is null || t > time)) time = t;
                    if (current?.LastSequence is { } s && (sequence is null || s > sequence)) sequence = s;
                    if (time.HasValue || sequence.HasValue)
                    {
                        stats.Observed = new SyncWatermark(time, sequence, DateTimeOffset.UtcNow);
                    }
                }
            }
            catch (Exception ex)
            {
                Fail(ex);
                throw;
            }
            finally
            {
                PublishCounters(false);
            }
        }

        async Task ProduceAll()
        {
            try
            {
                await Parallel.ForEachAsync(splits, new ParallelOptions
                {
                    MaxDegreeOfParallelism = table.Parallelism,
                    CancellationToken = stop.Token
                }, Produce);
                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        async Task WriteAll()
        {
            try
            {
                await foreach (var raw in channel.Reader.ReadAllAsync(stop.Token))
                {
                    using var buffer = raw.Buffer;
                    stop.Token.ThrowIfCancellationRequested();
                    var digest = Convert.ToHexStringLower(SHA256.HashData(buffer.Memory.Span));
                    if (_verified.TryRemove((raw.Split, raw.Ordinal), out var replay))
                    {
                        if (replay.Digest != digest || replay.ExpectedRows != raw.Rows ||
                            replay.SourceRowEnd is { } end && raw.SourceRowEnd != end ||
                            replay.DecisionDigest != raw.Decisions)
                            throw new InvalidOperationException($"recovery_content_changed: {replay.Label}");
                        Interlocked.Add(ref stats.RowsLoaded, raw.Rows);
                        continue;
                    }

                    using var compressed = sink.Prepare(buffer);
                    var payload = (compressed ?? buffer).Memory;
                    var label = $"lw_{_runId}_{TablePlan.Hash(raw.Split)[..16]}_{raw.Ordinal}_{digest[..16]}";
                    var batch = new TransferBatch(label, _runId, mode, raw.Split, raw.Ordinal, digest, raw.Rows,
                        temporary, boundary, BatchStage.Prepared)
                    {
                        Binding = binding, Through = through, LayoutHash = _layout,
                        DecisionDigest = raw.Decisions, SourceRowEnd = raw.SourceRowEnd
                    };
                    await journal.RecordBatchAsync(identity, batch, stop.Token);
                    progress?.Report(table.Name, "prepared", Interlocked.Read(ref stats.RowsRead));
                    batch = batch with { Stage = BatchStage.Dispatched };
                    await journal.RecordBatchAsync(identity, batch, stop.Token);
                    Interlocked.Increment(ref stats.BatchesSent);
                    Interlocked.Add(ref stats.BytesSent, payload.Length);
                    var started = Stopwatch.GetTimestamp();
                    BatchResponse result;
                    try
                    {
                        result = await sink.SendAsync(batch, payload, stop.Token);
                    }
                    finally
                    {
                        PipelineMetrics.Batch(sink.ProviderId, started);
                    }
                    progress?.Report(table.Name, "remote", Interlocked.Read(ref stats.RowsRead));
                    await ConfirmAsync(batch, result);
                    var loaded = Interlocked.Add(ref stats.RowsLoaded, raw.Rows);
                    progress?.Report(table.Name, "visible", loaded);
                }
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        var consumers = Enumerable.Range(0, writers).Select(_ => WriteAll()).ToArray();
        try
        {
            await Task.WhenAll([ProduceAll(), .. consumers]);
        }
        finally
        {
            while (channel.Reader.TryRead(out var pending)) pending.Buffer.Dispose();
        }
        cause?.Throw();
        ct.ThrowIfCancellationRequested();
        if (stats.RowsRead != stats.RowsEmitted + stats.RowsSkipped || stats.RowsLoaded != stats.RowsEmitted)
            throw new InvalidOperationException("load_count_unverified");
        if (!_verified.IsEmpty) throw new InvalidOperationException("recovery_batches_missing");
    }
}
