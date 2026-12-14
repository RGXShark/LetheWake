using System.Net;
using LetheWake.Contracts;
using LetheWake.Core.Translation;
using LetheWake.Sink.Doris;
using Xunit;

namespace LetheWake.Tests;

public sealed class DorisProtocolTests
{
    private static readonly DorisSinkConfig s_sink = new()
    {
        Database = "ods",
        FeHttpEndpoints = "http://fe.invalid:8030",
        MaxRetries = 0,
        HttpTimeoutSeconds = 2
    };

    private static readonly TableSyncConfig s_table = new() { TargetTable = "demo", Columns = ["ID", "QTY"] };

    private static Task<StreamLoadResult> SendAsync(
        DorisStreamLoadSink sink, DorisSinkConfig? settings = null, TableSyncConfig? table = null,
        CancellationToken ct = default) =>
        sink.WriteStreamLoadAsync(settings ?? s_sink, table ?? s_table, new byte[] { 1, 2 }, "batch_1",
            CompressionKind.None, "tp_day", ct);

    [Fact]
    public async Task ConflictingEvidenceCannotBeCombinedIntoSuccess()
    {
        using var handler = new Replies(
            """{"Status":"Publish Timeout","NumberLoadedRows":2,"NumberFilteredRows":0}""",
            """{"state":"VISIBLE","NumberLoadedRows":1,"NumberFilteredRows":1,"NumberTotalRows":2}""");
        using var http = new HttpClient(handler);
        using var sink = new DorisStreamLoadSink(http);
        var result = await SendAsync(sink);
        Assert.Equal(LoadState.Pending, result.State);
        Assert.Equal("load_evidence_conflict", result.Message);
    }

    [Fact]
    public async Task PendingPutCannotSupplyUnverifiedRowCounts()
    {
        using var handler = new Replies(
            """{"Status":"UNKNOWN","NumberLoadedRows":2,"NumberFilteredRows":0}""",
            """{"state":"VISIBLE"}""");
        using var http = new HttpClient(handler);
        using var sink = new DorisStreamLoadSink(http);
        var result = await SendAsync(sink);
        Assert.Null(result.LoadedRows);
        Assert.Null(result.FilteredRows);
    }

    [Fact]
    public async Task RunningDuplicate_QueriesOriginalLabelWithoutResending()
    {
        using var handler = new Replies(
            """{"Status":"Label Already Exists","ExistingJobStatus":"RUNNING","Label":"batch_1"}""",
            """{"code":0,"data":"PREPARE"}""");
        using var http = new HttpClient(handler);
        using var sink = new DorisStreamLoadSink(http);

        var result = await SendAsync(sink);

        Assert.Equal(1, handler.Gets);
        Assert.Equal(1, handler.Puts);
        Assert.Equal("batch_1", result.Label);
        Assert.Null(result.LoadedRows);
        Assert.Equal(LoadState.Pending, result.State);
        Assert.Equal("RUNNING", result.ExistingJobStatus);
    }

    [Fact]
    public async Task LostResponse_StateOnlyDoesNotInventCounts()
    {
        using var handler = new Replies("timeout", """{"code":0,"data":"VISIBLE"}""");
        using var http = new HttpClient(handler);
        using var sink = new DorisStreamLoadSink(http);
        var result = await SendAsync(sink);
        Assert.Equal(1, handler.Puts);
        Assert.Equal(1, handler.Gets);
        Assert.Null(result.LoadedRows);
        Assert.Null(result.FilteredRows);
        Assert.Equal(LoadState.Visible, result.State);
        Assert.Equal("get_load_state", result.ConfirmedBy);
    }

    [Fact]
    public async Task StrictMerge_UsesConditionAndTemporaryPartition()
    {
        using var handler = new Replies("""{"Label":"batch_1","Status":"Success","NumberLoadedRows":2,"NumberFilteredRows":0}""");
        using var http = new HttpClient(handler);
        using var sink = new DorisStreamLoadSink(http);
        var result = await SendAsync(sink);
        Assert.Equal(2L, result.LoadedRows);
        Assert.Equal(LoadState.Visible, result.State);
        Assert.Equal("stream_load", result.ConfirmedBy);
        Assert.Equal(0, handler.Gets);
        Assert.Equal("MERGE", handler.Headers["merge_type"]);
        Assert.Equal("tp_day", handler.Headers["temporary_partitions"]);
        Assert.Equal("true", handler.Headers["strict_mode"]);
        Assert.Equal("0", handler.Headers["max_filter_ratio"]);
        Assert.Equal("ID,QTY,_lw_delete_flag", handler.Headers["columns"]);
        Assert.Equal("_lw_delete_flag=1", handler.Headers["delete"]);
    }

    [Fact]
    public async Task PublishTimeout_WaitsForVisibilityRetainingOriginalCounters()
    {
        using var handler = new Replies(
            """{"Label":"batch_1","Status":"Publish Timeout","NumberLoadedRows":2,"NumberFilteredRows":0}""",
            """{"code":0,"data":"COMMITTED"}""",
            """{"code":0,"data":"VISIBLE"}""");
        using var http = new HttpClient(handler);
        using var sink = new DorisStreamLoadSink(http);
        var result = await SendAsync(sink, s_sink with { MaxRetries = 1 });
        Assert.Equal(LoadState.Visible, result.State);
        Assert.Equal(2L, result.LoadedRows);
        Assert.Equal(0L, result.FilteredRows);
        Assert.Equal(1, handler.Puts);
        Assert.Equal(2, handler.Gets);
    }

    [Fact]
    public async Task PublishTimeout_DoesNotResendIfVisibilityIsUnknown()
    {
        using var handler = new Replies(
            """{"Status":"Publish Timeout","NumberLoadedRows":2,"NumberFilteredRows":0}""",
            """{"state":"UNKNOWN"}""");
        using var http = new HttpClient(handler);
        using var sink = new DorisStreamLoadSink(http);
        var result = await SendAsync(sink);
        Assert.Equal(LoadState.Committed, result.State);
        Assert.Equal(1, handler.Puts);
        Assert.Equal(1, handler.Gets);
    }

    [Fact]
    public async Task FailedReply_StopsWithoutRetryOrFallback()
    {
        using var handler = new Replies("""{"Status":"Fail","Message":"invalid input"}""");
        using var http = new HttpClient(handler);
        using var sink = new DorisStreamLoadSink(http);
        var result = await SendAsync(sink, s_sink with { MaxRetries = 2 });
        Assert.Equal(LoadState.Failed, result.State);
        Assert.Equal("invalid input", result.Message);
        Assert.Equal(1, handler.Puts);
        Assert.Equal(0, handler.Gets);
    }

    [Fact]
    public async Task DuplicateEvenFinished_DisregardsCountersOfTheRejectedPut()
    {
        using var handler = new Replies(
            """{"Status":"Label Already Exists","ExistingJobStatus":"FINISHED","NumberLoadedRows":0,"NumberFilteredRows":0}""",
            """{"code":0,"data":"VISIBLE"}""");
        using var http = new HttpClient(handler);
        using var sink = new DorisStreamLoadSink(http);
        var result = await SendAsync(sink);
        Assert.Equal(LoadState.Visible, result.State);
        Assert.Null(result.LoadedRows);
        Assert.Null(result.FilteredRows);
        Assert.Equal("FINISHED", result.ExistingJobStatus);
        Assert.Equal(1, handler.Puts);
        Assert.Equal(1, handler.Gets);
    }

    [Theory]
    [InlineData("""{"code":0,"data":"VISIBLE"}""", LoadState.Visible)]
    [InlineData("""{"code":0,"data":"COMMITTED"}""", LoadState.Committed)]
    [InlineData("""{"code":0,"data":"ABORTED"}""", LoadState.Failed)]
    [InlineData("""{"state":"PREPARE"}""", LoadState.Pending)]
    [InlineData("""{"code":1,"data":"VISIBLE"}""", LoadState.Pending)]
    [InlineData("""{"data":"VISIBLE","Label":"not_my_batch"}""", LoadState.Pending)]
    [InlineData("{}", LoadState.Pending)]
    [InlineData("<invalid>", LoadState.Pending)]
    [InlineData("timeout", LoadState.Pending)]
    public async Task Recovery_BoundedLookupNeverSendsData(string response, LoadState expected)
    {
        using var handler = new Replies(response);
        using var http = new HttpClient(handler);
        using var sink = new DorisStreamLoadSink(http);
        var result = await sink.QueryLoadAsync(s_sink, "batch_1", CancellationToken.None);
        Assert.Equal(expected, result.State);
        Assert.Null(result.LoadedRows);
        Assert.Null(result.FilteredRows);
        Assert.Equal(0, handler.Puts);
        Assert.Equal(1, handler.Gets);
    }

    [Fact]
    public async Task Recovery_DoesNotSwallowCallerCancellation()
    {
        using var handler = new Replies();
        using var http = new HttpClient(handler);
        using var sink = new DorisStreamLoadSink(http);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sink.QueryLoadAsync(s_sink, "batch_1", cancellation.Token));
        Assert.Equal(0, handler.Gets);
    }

    [Fact]
    public void Receipt_KeepsFilteredAndUnselectedRowsSeparateFromLoadedRows()
    {
        var result = DorisStreamLoadSink.ParseStreamLoadResponse("batch_1",
            """{"Status":"Success","NumberLoadedRows":"2","NumberFilteredRows":1,"NumberUnselectedRows":1,"NumberTotalRows":4}""");
        Assert.Equal(2L, result.LoadedRows);
        Assert.Equal(1L, result.FilteredRows);
        Assert.Equal(1L, result.UnselectedRows);
        Assert.Equal(4L, result.TotalRows);
        var mismatch = DorisStreamLoadSink.ParseStreamLoadResponse("batch_1",
            """{"Status":"Success","Label":"other","NumberLoadedRows":2,"NumberFilteredRows":0}""");
        Assert.Equal(LoadState.Pending, mismatch.State);
        Assert.Equal("load_label_mismatch", mismatch.Message);
    }

    [Fact]
    public void LoadHeaders_RemainDistinctFromUserColumnsAndSelectsUseParameters()
    {
        var conflict = DorisLoadSqlWriter.WriteMergeHeaders(["id", "_LW_DELETE_FLAG"]);
        Assert.Equal("id,_LW_DELETE_FLAG,_lw_delete_flag_1", conflict.Columns);
        Assert.Equal("_lw_delete_flag_1=1", conflict.DeleteCondition);
        Assert.Throws<NameGuardException>(() => DorisLoadSqlWriter.WriteMergeHeaders(["bad-name"]));
        var history = DorisLoadSqlWriter.WriteLoadHistory("ods", "a_label");
        Assert.DoesNotContain("a_label", history.Sql, StringComparison.Ordinal);
        Assert.Equal("a_label", Assert.Single(history.Parameters).Value);
        Assert.Throws<NameGuardException>(() => DorisLoadSqlWriter.WriteLoadHistory("bad-name", "label"));
    }

    private sealed class Replies(params string[] responses) : HttpMessageHandler
    {
        private int _index;
        public int Puts { get; private set; }
        public int Gets { get; private set; }
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (request.Method == HttpMethod.Get)
            {
                Gets++;
                Assert.Equal("/api/ods/get_load_state?label=batch_1", request.RequestUri!.PathAndQuery);
            }
            else
            {
                Puts++;
                Assert.Equal(HttpMethod.Put, request.Method);
                foreach (var header in request.Headers) Headers[header.Key] = string.Join(",", header.Value);
                Assert.Equal("batch_1", Headers["label"]);
            }

            string payload = responses[_index++];
            if (payload == "timeout") throw new HttpRequestException("simulated response lost");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
        }
    }
}
