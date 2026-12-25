using LetheWake.Contracts;
using LetheWake.Core.Recovery;
using LetheWake.Sources.Oracle;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// 06 fix02 (B group): cancellation is never swallowed into a successful probe result. A
/// commit-time second probe that is cancelled must surface OperationCanceledException; if its
/// failure is represented as facts=null + ProbeFailureCode instead, revalidation blocks.
/// </summary>
public sealed class W1Fix02A06ProbeCancellationTests
{
    private sealed class CancelsWhenTokenIsCancelled : IOracleCapabilityQuery
    {
        public Task<OracleCapabilityQueryResult> QueryAsync(SqlStatement statement, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(OracleCapabilityQueryResult.FromRows());
        }
    }

    private sealed class CancelAtCall(int call) : IOracleCapabilityQuery
    {
        private int _calls;

        public int Calls => _calls;

        public Task<OracleCapabilityQueryResult> QueryAsync(SqlStatement statement, CancellationToken ct)
        {
            _calls++;
            if (_calls >= call)
            {
                throw new OperationCanceledException("simulated cancelled probe", ct);
            }

            return Task.FromResult(OracleCapabilityQueryResult.FromRows());
        }
    }

    [Fact]
    public async Task ProbeCapabilityFactsAsync_WithCancelledToken_ThrowsOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
                new CancelsWhenTokenIsCancelled(), W1EFixtures.OracleMlogTable(), cts.Token));
    }

    [Fact]
    public async Task ProbeAsync_WithCancelledToken_ThrowsOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OracleSourceCapabilityProbe.ProbeAsync(
                new CancelsWhenTokenIsCancelled(), "MES", W1EFixtures.TableName,
                W1EFixtures.MlogTableName, cts.Token));
    }

    [Fact]
    public async Task ProbeCancelledMidway_Surfaces_DoesNotReturnPartialFacts()
    {
        // The cancellation happens after the first read-only query; the partial capabilities must
        // not be returned as a successful facts record.
        var query = new CancelAtCall(2);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
                query, W1EFixtures.OracleMlogTable(), CancellationToken.None));
        Assert.Equal(2, query.Calls);
    }

    [Fact]
    public async Task SecondProbeCancelled_ExceptionSurfaces_AndFactsNullCannotCommit()
    {
        var request = W1Fix02A06.Request(W1Fix06Facts.KnownSafeStart(9000, 9010));
        var admitted = MlogBoundaryAdjudicator.EvaluateBeforeFull(request);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OracleSourceCapabilityProbe.ProbeCapabilityFactsAsync(
                new CancelsWhenTokenIsCancelled(), W1EFixtures.OracleMlogTable(), cts.Token));

        // If the caller instead represents the aborted probe as facts=null + a failure code, the
        // adjudicator blocks; there is no path that turns cancelled evidence into a commit.
        W1Fix02A06.AssertBlocked(
            MlogBoundaryAdjudicator.RevalidateBeforeCommit(
                admitted, W1Fix02A06.FailedProbe(request, "mlog_probe_cancelled"), 9000),
            "mlog_probe_cancelled");
    }
}