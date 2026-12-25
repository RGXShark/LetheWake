using System.Collections.Concurrent;
using System.Diagnostics;
using LetheWake.Contracts;
using LetheWake.Core.Pipeline;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// T21/T10: the bounded drain budget only *requests* cancellation of in-flight requests. Buffers stay owned
/// (and the lease stays held) until every in-flight holder has actually exited; receipts are still recorded.
/// User cancellation is classified separately from a remote/local batch failure and keeps the CLI contract
/// (OperationCanceledException / exit 130).
/// </summary>
[Collection("W1C1-barrier")]
public sealed class W1C1DrainAndCancelTests
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(30);

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > timeout) throw new TimeoutException("condition was not met in time");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task DrainBudgetExpiry_CancelsInFlightTracked_FirstErrorPreserved_SecondaryCancellationRecorded()
    {
        await using var harness = W1C1Harness.Create(rows: 10, writeParallelism: 2, parallelism: 1);
        var trace = new TransferRunDiagnostics();
        using var scope = TransferRunOptions.Use(new TransferRunOptions
        {
            DrainBudget = TimeSpan.FromMilliseconds(200),
            Trace = trace
        });
        var sink = new W1C1Sink(trace);
        var arrivedFail = NewGate();
        var arrivedPeer = NewGate();
        var gateFail = NewGate();
        var failedSignal = NewGate();
        var lengths = new ConcurrentDictionary<int, int>();

        sink.Handler = async (ordinal, payload, label, ct) =>
        {
            lengths[ordinal] = payload.Length;
            if (ordinal is 4 or 5)
            {
                (ordinal == 4 ? arrivedFail : arrivedPeer).TrySetResult();
                if (ordinal == 4)
                {
                    await gateFail.Task.ConfigureAwait(false);
                    sink.RecordRead(ordinal, payload);
                    failedSignal.TrySetResult();
                    throw new InvalidOperationException("injected_batch_failure");
                }

                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                    throw new InvalidOperationException("peer_should_have_been_cancelled_by_drain_budget");
                }
                catch (OperationCanceledException)
                {
                    // The payload was still owned here; verify its bytes survived the wait before unwinding.
                    sink.RecordRead(ordinal, payload);
                    throw;
                }
            }

            sink.RecordRead(ordinal, payload);
            return W1C1Sink.Ok(label, payload.Length);
        };

        var run = harness.Engine(sink).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full,
            CancellationToken.None);
        await Task.WhenAll(arrivedFail.Task, arrivedPeer.Task).WaitAsync(s_wait);
        gateFail.TrySetResult();
        await failedSignal.Task.WaitAsync(s_wait);

        await WaitUntilAsync(() => trace.DrainBudgetExceeded, s_wait);
        W1C1DualWriterBarrierTests.StressPool(lengths.Values.ToArray());

        var report = await run.WaitAsync(s_wait);
        Assert.False(report.Succeeded);
        Assert.Contains("injected_batch_failure", report.ErrorMessage);

        // The drain budget only cancels the in-flight token; the request is still awaited and accounted for.
        Assert.True(trace.DrainBudgetExceeded);
        Assert.Single(trace.DrainTimedOutLabels);
        Assert.Equal("failure", trace.StopReason);
        Assert.NotNull(trace.FirstError);
        Assert.Contains("injected_batch_failure", trace.FirstError!.Message);
        Assert.True(trace.Errors.Count >= 2);
        Assert.Contains(trace.Errors, e => e is OperationCanceledException);

        Assert.Equal(6, sink.Calls.Count);
        Assert.All(sink.Calls, pair => Assert.Equal(1, pair.Value));
        Assert.Equal(0, trace.BuffersOutstanding);
        Assert.Equal(0, trace.ReferencesOutstanding);
        Assert.Equal(trace.BuffersRented, trace.BuffersReturned);

        var batches = (await harness.Store.GetOpenBatchesAsync(harness.Identity, CancellationToken.None))
            .OrderBy(b => b.Ordinal).ToList();
        Assert.Equal(6, batches.Count);
        foreach (var batch in batches)
        {
            Assert.Equal(sink.PayloadSha[batch.Ordinal], batch.Digest);
        }

        // Neither in-flight batch was confirmed after the drain timeout: both stay Dispatched for recovery.
        Assert.Equal(BatchStage.Dispatched, batches.Single(b => b.Ordinal == 4).Stage);
        Assert.Equal(BatchStage.Dispatched, batches.Single(b => b.Ordinal == 5).Stage);
        Assert.Null(batches.Single(b => b.Ordinal == 4).Receipt);
        Assert.Null(batches.Single(b => b.Ordinal == 5).Receipt);
        Assert.All(batches.Where(b => b.Ordinal < 4), b => Assert.Equal(BatchStage.Verified, b.Stage));
    }

    [Fact]
    public async Task DrainBudgetExpiry_DoesNotAbandonHolderThatIgnoresCancellation_ReceiptStillRecorded()
    {
        await using var harness = W1C1Harness.Create(rows: 10, writeParallelism: 2, parallelism: 1);
        var trace = new TransferRunDiagnostics();
        using var scope = TransferRunOptions.Use(new TransferRunOptions
        {
            DrainBudget = TimeSpan.FromMilliseconds(100),
            Trace = trace
        });
        var sink = new W1C1Sink(trace);
        var arrivedFail = NewGate();
        var arrivedPeer = NewGate();
        var gateFail = NewGate();
        var failedSignal = NewGate();

        sink.Handler = async (ordinal, payload, label, ct) =>
        {
            if (ordinal is 4 or 5)
            {
                (ordinal == 4 ? arrivedFail : arrivedPeer).TrySetResult();
                if (ordinal == 4)
                {
                    await gateFail.Task.ConfigureAwait(false);
                    sink.RecordRead(ordinal, payload);
                    failedSignal.TrySetResult();
                    throw new InvalidOperationException("injected_batch_failure");
                }

                // Deliberately ignores ct: the budget expiry must not let the pipeline walk away from the
                // still-running holder or recycle its payload.
                await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                sink.RecordRead(ordinal, payload);
                return W1C1Sink.Ok(label, payload.Length);
            }

            sink.RecordRead(ordinal, payload);
            return W1C1Sink.Ok(label, payload.Length);
        };

        var run = harness.Engine(sink).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full,
            CancellationToken.None);
        await Task.WhenAll(arrivedFail.Task, arrivedPeer.Task).WaitAsync(s_wait);
        gateFail.TrySetResult();
        await failedSignal.Task.WaitAsync(s_wait);
        await WaitUntilAsync(() => trace.DrainBudgetExceeded, s_wait);
        await Task.Delay(50);

        // Budget expired but the peer is still alive: the run must still be pending and the buffer outstanding.
        Assert.False(run.IsCompleted);
        Assert.True(trace.BuffersOutstanding >= 1);

        var report = await run.WaitAsync(s_wait);
        Assert.False(report.Succeeded);
        Assert.Contains("injected_batch_failure", report.ErrorMessage);
        Assert.True(trace.DrainBudgetExceeded);

        // The holder came back with a valid visible receipt after the budget expired; that receipt is not lost.
        var batches = (await harness.Store.GetOpenBatchesAsync(harness.Identity, CancellationToken.None))
            .OrderBy(b => b.Ordinal).ToList();
        var peer = batches.Single(b => b.Ordinal == 5);
        Assert.Equal(BatchStage.Verified, peer.Stage);
        Assert.NotNull(peer.Receipt);
        Assert.Equal(sink.PayloadSha[5], peer.Digest);
        Assert.Equal(0, trace.BuffersOutstanding);
        Assert.Equal(0, trace.ReferencesOutstanding);
    }

    [Fact]
    public async Task UserCancellation_StopsDispatch_DrainsThenThrowsOperationCanceledException()
    {
        await using var harness = W1C1Harness.Create(rows: 10, writeParallelism: 2, parallelism: 1);
        var trace = new TransferRunDiagnostics();
        using var scope = TransferRunOptions.Use(new TransferRunOptions
        {
            DrainBudget = TimeSpan.FromMilliseconds(250),
            Trace = trace
        });
        using var cts = new CancellationTokenSource();
        var sink = new W1C1Sink(trace);
        var arrivedFail = NewGate();
        var arrivedPeer = NewGate();

        sink.Handler = async (ordinal, payload, label, ct) =>
        {
            if (ordinal is 4 or 5)
            {
                (ordinal == 4 ? arrivedFail : arrivedPeer).TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                    throw new InvalidOperationException("peer_should_have_observed_cancellation");
                }
                catch (OperationCanceledException)
                {
                    sink.RecordRead(ordinal, payload);
                    throw;
                }
            }

            sink.RecordRead(ordinal, payload);
            return W1C1Sink.Ok(label, payload.Length);
        };

        var run = harness.Engine(sink).RunTableSyncAsync(harness.Config, harness.Table, SyncMode.Full, cts.Token);
        await Task.WhenAll(arrivedFail.Task, arrivedPeer.Task).WaitAsync(s_wait);

        cts.Cancel();

        Assert.Equal("user_cancelled", trace.StopReason);
        await Task.Delay(50);
        Assert.False(run.IsCompleted);
        Assert.True(trace.BuffersOutstanding >= 2);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await run.WaitAsync(s_wait));

        Assert.True(trace.DrainBudgetExceeded);
        Assert.Null(trace.FirstError); // user cancellation is not a batch failure
        Assert.True(trace.Errors.Count > 0);
        Assert.All(trace.Errors, e => Assert.IsAssignableFrom<OperationCanceledException>(e));

        // No new batch may be dispatched after the cancellation; every PUT happened exactly once.
        Assert.Equal(6, sink.Calls.Count);
        Assert.All(sink.Calls, pair => Assert.Equal(1, pair.Value));
        Assert.Equal(0, trace.BuffersOutstanding);
        Assert.Equal(0, trace.ReferencesOutstanding);
        Assert.Equal(trace.BuffersRented, trace.BuffersReturned);

        // No progress was committed and the in-flight batches remain Dispatched for recovery.
        Assert.Null(await harness.Store.GetCheckpointAsync(harness.Identity, CancellationToken.None));
        var batches = await harness.Store.GetOpenBatchesAsync(harness.Identity, CancellationToken.None);
        Assert.Equal(6, batches.Count);
        Assert.Equal(BatchStage.Dispatched, batches.Single(b => b.Ordinal == 4).Stage);
        Assert.Equal(BatchStage.Dispatched, batches.Single(b => b.Ordinal == 5).Stage);
        Assert.All(batches.Where(b => b.Ordinal < 4), b => Assert.Equal(BatchStage.Verified, b.Stage));
        foreach (var batch in batches)
        {
            Assert.Equal(sink.PayloadSha[batch.Ordinal], batch.Digest);
        }
    }
}