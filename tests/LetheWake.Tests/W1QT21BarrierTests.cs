using System.Buffers;
using System.Collections.Concurrent;
using LetheWake.Contracts;
using LetheWake.Core.Pipeline;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// 08-Q independent T21 dual-writer barrier probe. A TaskCompletionSource barrier sits inside the sink
/// (after the request body has reached transport), so both batches are genuinely in flight at once. The
/// failing ordinal is swapped between runs. The peer receipt must be drained rather than cancelled; no
/// extra PUT may happen; buffers must only be returned after the sink has finished reading them.
/// </summary>
[Collection("W1C1-barrier")]
public sealed class W1QT21BarrierTests
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(30);
    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public async Task W1Q_T21_BothWritersInFlight_OneFails_PeerReceiptDrained_BufferReturnedAfterRead(int failOrdinal)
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
                    throw new InvalidOperationException("w1q_injected_batch_failure");
                }

                return W1C1Sink.Ok(label, payload.Length);
            }

            sink.RecordRead(ordinal, payload);
            return W1C1Sink.Ok(label, payload.Length);
        };

        var run = harness.Engine(sink).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full,
            CancellationToken.None);
        await Task.WhenAll(arrivedFail.Task, arrivedPeer.Task).WaitAsync(s_wait);

        Assert.Equal(1, sink.Calls[failOrdinal]);
        Assert.Equal(1, sink.Calls[peerOrdinal]);
        Assert.True(trace.BuffersOutstanding >= 2);

        gateFail.TrySetResult();
        await failedSignal.Task.WaitAsync(s_wait);
        await Task.Delay(100);

        Assert.False(run.IsCompleted);
        Assert.True(trace.BuffersOutstanding >= 1);

        StressPool(lengths.Values.ToArray());

        gatePeer.TrySetResult();
        var report = await run.WaitAsync(s_wait);
        Assert.False(report.Succeeded);
        Assert.Contains("w1q_injected_batch_failure", report.ErrorMessage);

        Assert.Equal(6, sink.Calls.Count);
        Assert.All(sink.Calls, pair =>
        {
            Assert.Equal(1, pair.Value); // zero extra PUT: exactly one per dispatched ordinal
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

        Assert.NotNull(trace.FirstError);
        Assert.Contains("w1q_injected_batch_failure", trace.FirstError!.Message);
        Assert.Equal("failure", trace.StopReason);
        Assert.False(trace.DrainBudgetExceeded);
        Assert.Equal(1, trace.InFlightAtStop);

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

    private static void StressPool(params int[] lengths)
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