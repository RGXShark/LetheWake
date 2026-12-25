using System.Collections.Concurrent;
using LetheWake.Contracts;
using LetheWake.Core.Pipeline;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// T21: the execution lease must stay held (and the buffer budget reserved) until every in-flight request
/// and every producer has exited; then it is released in strict reverse acquisition order.
/// </summary>
[Collection("W1C1-barrier")]
public sealed class W1C1LeaseOrderingTests
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(30);

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task LeaseIsReleasedOnlyAfterAllInFlightReads_ThenInReverseAcquisitionOrder()
    {
        await using var harness = W1C1Harness.Create(rows: 10, writeParallelism: 2, parallelism: 1);
        var trace = new TransferRunDiagnostics();
        using var scope = TransferRunOptions.Use(new TransferRunOptions
        {
            DrainBudget = TimeSpan.FromSeconds(30),
            Trace = trace
        });
        var recording = new W1C1RecordingStateStore(harness.Store, trace);
        var sink = new W1C1Sink(trace);
        var arrivedFail = NewGate();
        var arrivedPeer = NewGate();
        var gateFail = NewGate();
        var gatePeer = NewGate();
        var failedSignal = NewGate();

        sink.Handler = async (ordinal, payload, label, ct) =>
        {
            if (ordinal is 4 or 5)
            {
                (ordinal == 4 ? arrivedFail : arrivedPeer).TrySetResult();
                await (ordinal == 4 ? gateFail : gatePeer).Task.ConfigureAwait(false);
                sink.RecordRead(ordinal, payload);
                if (ordinal == 4)
                {
                    failedSignal.TrySetResult();
                    throw new InvalidOperationException("injected_batch_failure");
                }

                return W1C1Sink.Ok(label, payload.Length);
            }

            sink.RecordRead(ordinal, payload);
            return W1C1Sink.Ok(label, payload.Length);
        };

        var run = harness.Engine(sink, recording).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full,
            CancellationToken.None);
        await Task.WhenAll(arrivedFail.Task, arrivedPeer.Task).WaitAsync(s_wait);

        // All lease locks are held while the peer is still in flight.
        Assert.True(recording.AcquireOrder.Count > 0);
        Assert.Empty(recording.ReleaseOrder);

        gateFail.TrySetResult();
        await failedSignal.Task.WaitAsync(s_wait);
        await Task.Delay(100);
        Assert.Empty(recording.ReleaseOrder);
        Assert.False(run.IsCompleted);

        gatePeer.TrySetResult();
        var report = await run.WaitAsync(s_wait);
        Assert.False(report.Succeeded);

        // After the run: all fixed-order locks plus every resource slot were released, in reverse order.
        Assert.Equal(recording.AcquireOrder.Count, recording.ReleaseOrder.Count);
        Assert.Equal(recording.AcquireOrder.AsEnumerable().Reverse(), recording.ReleaseOrder);

        // Every lease lock release happened after the last in-flight payload read.
        var lastRead = sink.ReadDoneSequence.Values.Max();
        Assert.All(recording.ReleaseSequences, sequence => Assert.True(sequence > lastRead));

        // The table lock is really free again.
        var reacquired = await harness.Store.TryAcquireTableLockAsync(harness.Config.ProjectName,
            harness.Table.Name, CancellationToken.None);
        Assert.NotNull(reacquired);
        await reacquired!.DisposeAsync();
    }
}