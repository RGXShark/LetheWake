using System.Reflection;
using LetheWake.Contracts;
using LetheWake.Core.Plugins;
using LetheWake.Sink.Doris;
using Xunit;

namespace LetheWake.Tests;

public sealed class W1BContractIntegrationTests
{
    private static object CreateDorisBatchTarget(
        IDorisSink sink, DorisSinkConfig config, TableSyncConfig table, CompressionNegotiationResult? negotiated = null)
    {
        var type = typeof(DorisCompressionNegotiation).Assembly.GetType("LetheWake.Core.Plugins.DorisBatchTarget")
            ?? throw new InvalidOperationException("DorisBatchTarget type not found");
        var constructor = type.GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            [typeof(IDorisSink), typeof(DorisSinkConfig), typeof(TableSyncConfig), typeof(CompressionNegotiationResult)],
            modifiers: null) ?? throw new InvalidOperationException("DorisBatchTarget constructor not found");
        try
        {
            return constructor.Invoke([sink, config, table, negotiated]);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static TransferBatch Batch(long expectedRows) =>
        new("batch_1", "run-1", SyncMode.Full, "split-1", 0, "digest-1", expectedRows, null, null,
            BatchStage.Dispatched);

    [Fact]
    public void BtoC1_DorisBatchTarget_ImplementsFrozenEvidenceAwareSink()
    {
        var type = typeof(DorisCompressionNegotiation).Assembly.GetType("LetheWake.Core.Plugins.DorisBatchTarget");
        Assert.NotNull(type);
        Assert.True(typeof(IEvidenceAwareBatchSink).IsAssignableFrom(type));
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public async Task BtoC1_SendWithEvidence_CountsVerifiedRequiresExpectedMatch(long expectedRows, bool expected)
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200,
            """{"Label":"batch_1","Status":"Success","NumberLoadedRows":2,"NumberFilteredRows":0,"NumberTotalRows":2,"NumberUnselectedRows":0}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);
        var config = W1BTestSupport.Sink(server.BaseUrl);
        var target = CreateDorisBatchTarget(sink, config, W1BTestSupport.Table());
        var aware = Assert.IsAssignableFrom<IEvidenceAwareBatchSink>(target);

        var outcome = await aware.SendWithEvidenceAsync(Batch(expectedRows), W1BTestSupport.Payload, default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.Equal(2L, outcome.Receipt.LoadedRows);
        Assert.Equal(expected, outcome.CountsVerified);
        Assert.Equal(BatchEvidenceSource.PutResponse, outcome.Source);
        Assert.Equal(200, outcome.HttpStatus);
        Assert.Equal("batch_1", outcome.Receipt.Label);
    }

    [Fact]
    public async Task BtoC1_SendWithEvidence_BlockedAutoIsRejectedBeforeCompression()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, "{}"));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);
        var config = W1BTestSupport.Sink(server.BaseUrl);
        var blocked = CompressionNegotiationRules.BlockedAuto(CompressionNegotiationCodes.AutoUnverified,
            "evidence_missing");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            CreateDorisBatchTarget(sink, config, W1BTestSupport.Table(), blocked));

        Assert.Equal("compression_not_negotiated", ex.Message);
        Assert.Equal(0, server.RequestCount);
    }

    [Fact]
    public async Task BtoC1_SendWithEvidence_VerifiedAutoUsesEffectiveCompression()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200,
            """{"Label":"batch_1","Status":"Success","NumberLoadedRows":2,"NumberFilteredRows":0}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);
        var config = W1BTestSupport.Sink(server.BaseUrl);
        var now = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
        var verifiedAuto = DorisCompressionNegotiation.Decide(new CompressionNegotiationRequest
            {
                Mode = CompressionSelectionMode.Auto
            },
            new DorisCompressionEvidence("cluster-a", "topo-a", true,
                [new DorisCompressionNodeEvidence("be-1", true, "4.0.8-sim", true, true, true)], now),
            now);
        Assert.True(CompressionNegotiationRules.CanCompress(verifiedAuto));

        var target = CreateDorisBatchTarget(sink, config, W1BTestSupport.Table(), verifiedAuto);
        var aware = Assert.IsAssignableFrom<IEvidenceAwareBatchSink>(target);
        var outcome = await aware.SendWithEvidenceAsync(Batch(2), W1BTestSupport.Payload, default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.True(outcome.CountsVerified);
        Assert.Equal("zstd", server.Requests.Single().Header("compress_type"));
    }

    [Fact]
    public async Task BtoC1_QueryWithEvidence_DelegatesToDetailedStateQuery()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200,
            """{"code":0,"data":"VISIBLE","NumberLoadedRows":2,"NumberFilteredRows":0,"NumberTotalRows":2}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);
        var config = W1BTestSupport.Sink(server.BaseUrl);
        var target = CreateDorisBatchTarget(sink, config, W1BTestSupport.Table());
        var aware = Assert.IsAssignableFrom<IEvidenceAwareBatchSink>(target);

        var outcome = await aware.QueryWithEvidenceAsync("batch_1", default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.True(outcome.CountsVerified);
        Assert.Equal(BatchEvidenceSource.LoadStateQuery, outcome.Source);
        Assert.Equal(0, server.Requests.Count(r => r.Method == "PUT"));
    }
}
