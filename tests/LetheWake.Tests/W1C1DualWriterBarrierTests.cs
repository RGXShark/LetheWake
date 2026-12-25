using System.Buffers;
using System.Collections.Concurrent;
using LetheWake.Contracts;
using LetheWake.Core.Pipeline;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// T21: two writers really enter the transport at the same time (the barrier is inside the sink, i.e. after the
/// request body reaches the transport). One batch fails; the already-dispatched peer must keep its payload and
/// its receipt, and the pipeline must stop dispatching new batches.
/// </summary>
[Collection("W1C1-barrier")]
public sealed class W1C1DualWriterBarrierTests
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(30);

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public async Task BothWritersInFlight_OneFails_PeerReceiptIsDrainedAndRecorded(int failOrdinal)
    {
        await using var harness = W1C1Harness.Create(rows: 10, writeParallelism: 2, parallelism: 1);
        var trace = new TransferRunDiagnostics();
        using var scope = TransferRunOptions.Use(new TransferRunOptions
        {
            DrainBudget = TimeSpan.FromSeconds(30),
            Trace = trace
        });
        var sink = new W1C1Sink(trace);
        var peerOrdinal = failOrdinal == 4 ? 5 : 4;

        var arrivedFail = NewGate();
        var arrivedPeer = NewGate();
        var gateFail = NewGate();
        var gatePeer = NewGate();
        var failedSignal = NewGate();
        var lengths = new ConcurrentDictionary<int, int>();

        sink.Handler = async (ordinal, payload, label, ct) =>
        {
            lengths[ordinal] = payload.Length;
            if (ordinal is 4 or 5)
            {
                (ordinal == failOrdinal ? arrivedFail : arrivedPeer).TrySetResult();
                await (ordinal == failOrdinal ? gateFail : gatePeer).Task.ConfigureAwait(false);
                sink.RecordRead(ordinal, payload);
                if (ordinal == failOrdinal)
                {
                    failedSignal.TrySetResult();
                    throw new InvalidOperationException("injected_batch_failure");
                }

                return W1C1Sink.Ok(label, payload.Length);
            }

            sink.RecordRead(ordinal, payload);
            return W1C1Sink.Ok(label, payload.Length);
        };

        var run = harness.Engine(sink).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full,
            CancellationToken.None);
        await Task.WhenAll(arrivedFail.Task, arrivedPeer.Task).WaitAsync(s_wait);

        // Precondition: both requests are inside the sink at the same time (not a single delayed writer).
        Assert.Equal(1, sink.Calls[failOrdinal]);
        Assert.Equal(1, sink.Calls[peerOrdinal]);
        Assert.True(trace.BuffersOutstanding >= 2);

        gateFail.TrySetResult();
        await failedSignal.Task.WaitAsync(s_wait);
        await Task.Delay(100);

        // The peer is still reading its payload; the pipeline must not have returned, nor returned its buffer.
        Assert.False(run.IsCompleted);
        Assert.True(trace.BuffersOutstanding >= 1);

        // ArrayPool pressure while the peer is in flight: if its buffer had been returned early, this recycles
        // and overwrites it and the SHA the peer records below would differ from the journal digest.
        StressPool(lengths.Values.ToArray());

        gatePeer.TrySetResult();
        var report = await run.WaitAsync(s_wait);
        Assert.False(report.Succeeded);
        Assert.Contains("injected_batch_failure", report.ErrorMessage);

        // Exactly one PUT per dispatched ordinal, and only ordinals 0..5 were ever dispatched.
        Assert.Equal(6, sink.Calls.Count);
        Assert.All(sink.Calls, pair =>
        {
            Assert.Equal(1, pair.Value);
            Assert.InRange(pair.Key, 0, 5);
        });

        var batches = (await harness.Store.GetOpenBatchesAsync(harness.Identity, CancellationToken.None))
            .OrderBy(b => b.Ordinal).ToList();
        Assert.Equal(6, batches.Count);
        foreach (var batch in batches)
        {
            Assert.Equal(sink.PayloadSha[batch.Ordinal], batch.Digest);
        }

        Assert.Equal(BatchStage.Dispatched, batches.Single(b => b.Ordinal == failOrdinal).Stage);
        var peer = batches.Single(b => b.Ordinal == peerOrdinal);
        Assert.Equal(BatchStage.Verified, peer.Stage);
        Assert.NotNull(peer.Receipt);
        Assert.Equal(1L, peer.Receipt!.LoadedRows);
        Assert.Null(batches.Single(b => b.Ordinal == failOrdinal).Receipt);

        // First error is preserved; the peer receipt was drained, not cancelled by the first failure.
        Assert.NotNull(trace.FirstError);
        Assert.Contains("injected_batch_failure", trace.FirstError!.Message);
        Assert.Equal("failure", trace.StopReason);
        Assert.False(trace.DrainBudgetExceeded);
        Assert.Equal(1, trace.InFlightAtStop);

        // Buffer ownership: every rented buffer was returned, only after the sink's last read of that buffer.
        Assert.Equal(trace.BuffersRented, trace.BuffersReturned);
        Assert.Equal(0, trace.BuffersOutstanding);
        Assert.Equal(0, trace.ReferencesOutstanding);
        Assert.Equal(6, trace.ReferencesAcquired);

        var rented = trace.BufferEvents.Where(e => e.Kind == TransferBufferEventKind.Rented)
            .OrderBy(e => e.Sequence).ToList();
        var returned = trace.BufferEvents.Where(e => e.Kind == TransferBufferEventKind.Returned)
            .GroupBy(e => e.BufferId).ToDictionary(g => g.Key, g => g.Max(e => e.Sequence));
        for (var ordinal = 0; ordinal < 6; ordinal++)
        {
            var bufferId = rented[ordinal].BufferId;
            Assert.Equal(lengths[ordinal], rented[ordinal].Length);
            Assert.True(returned.TryGetValue(bufferId, out var returnedSequence));
            Assert.True(returnedSequence > sink.ReadDoneSequence[ordinal],
                $"buffer {bufferId} for ordinal {ordinal} was returned before the sink finished reading it");
        }
    }

    internal static void StressPool(params int[] lengths)
    {
        var sizes = lengths.Where(l => l > 0).Distinct().ToArray();
        if (sizes.Length == 0) sizes = [64];
        for (var round = 0; round < 3; round++)
        {
            foreach (var size in sizes)
            {
                for (var i = 0; i < 128; i++)
                {
                    var array = ArrayPool<byte>.Shared.Rent(size);
                    array.AsSpan().Fill(0xEE);
                    ArrayPool<byte>.Shared.Return(array);
                }
            }
        }
    }
}