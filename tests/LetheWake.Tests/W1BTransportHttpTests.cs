using System.Net;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Sink.Doris;
using Xunit;

namespace LetheWake.Tests;

public sealed class W1BTransportHttpTests
{
    private const string SuccessBody =
        """{"Label":"batch_1","Status":"Success","NumberLoadedRows":2,"NumberFilteredRows":0,"NumberTotalRows":2,"NumberUnselectedRows":0}""";

    private const string VisibleJson =
        """{"code":0,"data":"VISIBLE","NumberLoadedRows":2,"NumberFilteredRows":0,"NumberTotalRows":2,"NumberUnselectedRows":0}""";

    private const string UnknownJson = """{"code":0,"data":"UNKNOWN"}""";

    [Theory]
    [InlineData(400, "doris_put_http_400")]
    [InlineData(401, "doris_put_http_401")]
    [InlineData(403, "doris_put_http_403")]
    [InlineData(404, "doris_put_http_404")]
    public async Task T22_Put4xx_IsAmbiguousRejectedThisRequest(int status, string expectedCode)
    {
        using var server = new W1BLoopbackDorisServer(req => req.Method == "PUT"
            ? W1BResponse.FromJson(status, """{"Status":"Fail","Message":"decoy"}""")
            : W1BResponse.FromJson(200, UnknownJson));
        using var http = W1BTestSupport.NoRedirectClient();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.None, "tp_day", default);

        Assert.Equal(status, outcome.HttpStatus);
        Assert.True(outcome.RequestRejected);
        Assert.True(outcome.IsAmbiguous);
        Assert.Equal(expectedCode, outcome.ErrorCode);
        Assert.Equal(LoadState.Pending, outcome.Receipt.State);
        Assert.Equal("Fail", outcome.RemoteStateRaw); // the primary PUT raw state is kept on the outcome
        Assert.Equal("UNKNOWN", outcome.Receipt.Status); // combined legacy receipt text comes from the later state query
        Assert.Null(outcome.Rows);
        Assert.False(outcome.CountsVerified);
        Assert.NotNull(outcome.FirstErrorRef);
        // The 4xx (and the fail body) belongs to this PUT response; the state query is a later observation.
        Assert.Contains(diagnostics.Events, e => e.HttpStatus == status && e.RemoteState == "Fail" &&
            e.EventId == outcome.FirstErrorRef);
        Assert.Equal(1, server.Requests.Count(r => r.Method == "PUT"));
        Assert.Equal(1, server.Requests.Count(r => r.Method == "GET"));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    public async Task T22_Put5xx_IsAmbiguousPending_NotRequestRejected(int status)
    {
        using var server = new W1BLoopbackDorisServer(req => req.Method == "PUT"
            ? W1BResponse.FromJson(status, """{"Status":"Fail","Message":"boom"}""")
            : W1BResponse.FromJson(200, UnknownJson));
        using var http = W1BTestSupport.NoRedirectClient();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.None, null, default);

        Assert.Equal(status, outcome.HttpStatus);
        Assert.True(outcome.IsAmbiguous);
        Assert.False(outcome.RequestRejected);
        Assert.Equal($"doris_put_http_{status}", outcome.ErrorCode);
        Assert.Equal(LoadState.Pending, outcome.Receipt.State);
        Assert.Equal("Fail", outcome.RemoteStateRaw); // the primary PUT raw state is kept on the outcome
        Assert.Contains(diagnostics.Events, e => e.HttpStatus == status && e.RemoteState == "Fail");
        Assert.False(outcome.CountsVerified);
        Assert.Equal(1, server.Requests.Count(r => r.Method == "PUT"));
    }

    [Theory]
    [InlineData(401, "load_state_query_unauthorized", DiagnosticErrorCategory.Authentication)]
    [InlineData(403, "load_state_query_unauthorized", DiagnosticErrorCategory.Permission)]
    [InlineData(404, "load_state_query_not_found", DiagnosticErrorCategory.HttpStatus)]
    [InlineData(500, "load_state_query_http_500", DiagnosticErrorCategory.HttpStatus)]
    [InlineData(503, "load_state_query_http_503", DiagnosticErrorCategory.HttpStatus)]
    public async Task T22_QueryHttpFailures_NeverBecomeWriteFailures(
        int status, string expectedCode, DiagnosticErrorCategory expectedCategory)
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(status, "{}"));
        using var http = W1BTestSupport.NoRedirectClient();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.QueryLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl), "batch_1", default);

        Assert.Equal(status, outcome.HttpStatus);
        Assert.Equal(LoadState.Pending, outcome.Receipt.State);
        Assert.Equal(expectedCode, outcome.ErrorCode);
        Assert.True(outcome.IsAmbiguous);
        Assert.Equal(0, server.Requests.Count(r => r.Method == "PUT"));
        Assert.Equal(1, server.Requests.Count(r => r.Method == "GET"));
        var error = Assert.Single(diagnostics.Events, e => e.ErrorCode == expectedCode);
        Assert.Equal(expectedCategory, error.ErrorCategory);
    }

    [Fact]
    public async Task T22_Query403_PreservesPriorStrongEvidence_AndDoesNotBecomeWriteFailure()
    {
        using var server = new W1BLoopbackDorisServer(req => req.Method == "PUT"
            ? W1BResponse.FromJson(200, """{"Status":"Publish Timeout","NumberLoadedRows":2,"NumberFilteredRows":0}""")
            : W1BResponse.FromJson(403, "{}"));
        using var http = W1BTestSupport.NoRedirectClient();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.None, null, default);

        Assert.Equal(LoadState.Committed, outcome.Receipt.State);
        Assert.Equal(2L, outcome.Receipt.LoadedRows);
        Assert.Equal(0L, outcome.Receipt.FilteredRows);
        Assert.NotEqual(LoadState.Failed, outcome.Receipt.State);
        Assert.Equal("load_state_query_unauthorized", outcome.ErrorCode);
        Assert.True(outcome.IsAmbiguous);
        Assert.False(outcome.CountsVerified);
        Assert.Equal(1, server.Requests.Count(r => r.Method == "PUT"));
        Assert.Contains(diagnostics.Events, e => e.ErrorCategory == DiagnosticErrorCategory.Permission);
    }

    [Fact]
    public async Task T12_FirstErrorSurvivesLaterSuccess_AndDiagnosticsAreRedacted()
    {
        using var server = new W1BLoopbackDorisServer();
        var errorUrl = $"http://127.0.0.1:{server.Port}/err?token=DECOY-TOKEN";
        server.Handler = req => req.Method == "PUT"
            ? W1BResponse.FromJson(503, JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["Status"] = "Fail",
                ["Message"] = "password=DECOY-PASSWORD Authorization: Basic DEC0Y",
                ["ErrorURL"] = errorUrl
            }))
            : W1BResponse.FromJson(200, VisibleJson);
        using var http = W1BTestSupport.NoRedirectClient();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.None, null, default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.Equal(2L, outcome.Receipt.LoadedRows);
        Assert.Equal(0L, outcome.Receipt.FilteredRows);
        Assert.True(outcome.CountsVerified);
        Assert.Equal("doris_put_http_503", outcome.ErrorCode);
        Assert.NotNull(outcome.FirstErrorRef);

        var events = diagnostics.Events;
        Assert.Contains(events, e => e.EventId == outcome.FirstErrorRef &&
            e.ErrorCategory == DiagnosticErrorCategory.HttpStatus && e.ErrorCode == "doris_put_http_503");
        Assert.Contains(events, e => e.ErrorCategory == DiagnosticErrorCategory.None &&
            e.Stage == DiagnosticStage.QueryState && e.HttpStatus == 200);
        Assert.Contains(events, e => e.ErrorCode == "load_error_url_present");

        var dump = JsonSerializer.Serialize(events);
        Assert.DoesNotContain("DECOY-PASSWORD", dump);
        Assert.DoesNotContain("DECOY-TOKEN", dump);
        Assert.DoesNotContain("Authorization", dump);
        Assert.DoesNotContain("Basic", dump);
        Assert.DoesNotContain("/err", dump);
        Assert.DoesNotContain("/err", JsonSerializer.Serialize(outcome));
        // The first error event id stays pinned even though a later observation was a success.
        Assert.Equal(outcome.FirstErrorRef, events.First(e => e.ErrorCategory != DiagnosticErrorCategory.None).EventId);
        Assert.Equal(1, server.Requests.Count(r => r.Method == "PUT"));
        Assert.Equal(1, server.Requests.Count(r => r.Method == "GET"));
        Assert.DoesNotContain(server.Requests, r => r.Target.Contains("/err", StringComparison.Ordinal));
    }

    [Fact]
    public async Task T22_307Redirect_ReplaysByteIdenticalPayloadAndCompressionHeader()
    {
        using var be = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, SuccessBody));
        using var fe = new W1BLoopbackDorisServer();
        fe.Handler = req => req.Method == "PUT"
            ? W1BResponse.Redirect(be.BaseUrl + "/api/ods/demo/_stream_load")
            : W1BResponse.FromJson(200, UnknownJson);
        using var http = W1BTestSupport.NoRedirectClient();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var payload = W1BTestSupport.Payload;
        var outcome = await sink.WriteStreamLoadDetailedAsync(
            W1BTestSupport.Sink(fe.BaseUrl, be.BaseUrl), W1BTestSupport.Table(), payload, "batch_1",
            CompressionKind.Zstd, "tp_day", default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.Equal(2L, outcome.Receipt.LoadedRows);
        Assert.True(outcome.CountsVerified);
        Assert.Equal(200, outcome.HttpStatus);
        Assert.False(outcome.RedirectRejected);
        Assert.Equal(1, fe.Requests.Count);
        Assert.Equal(1, be.Requests.Count);

        var initial = fe.Requests[0];
        var redirected = be.Requests[0];
        Assert.Equal("PUT", initial.Method);
        Assert.Equal("PUT", redirected.Method);
        Assert.Equal(initial.Target, redirected.Target);
        Assert.Equal(payload, initial.Body);
        Assert.Equal(initial.Body, redirected.Body);
        Assert.Equal("zstd", initial.Header("compress_type"));
        Assert.Equal("zstd", redirected.Header("compress_type"));
        var auth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("root:pw-03b"));
        Assert.Equal(auth, redirected.Header("Authorization"));
        foreach (var name in initial.Headers.Keys.Where(name => !string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase)))
        {
            Assert.Equal(initial.Header(name), redirected.Header(name));
        }

        Assert.Contains(diagnostics.Events, e => e.Stage == DiagnosticStage.Redirect &&
            e.ErrorCategory == DiagnosticErrorCategory.None);
    }

    [Fact]
    public async Task T22_307UntrustedHost_IsRejectedWithoutLeakingCredentialsOrBody()
    {
        using var trap = new W1BLoopbackDorisServer(IPAddress.Parse("127.0.0.2"),
            _ => W1BResponse.FromJson(200, SuccessBody));
        using var fe = new W1BLoopbackDorisServer();
        fe.Handler = req => req.Method == "PUT"
            ? W1BResponse.Redirect($"http://127.0.0.2:{trap.Port}/api/ods/demo/_stream_load")
            : W1BResponse.FromJson(200, UnknownJson);
        using var http = W1BTestSupport.NoRedirectClient();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(fe.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.None, null, default);

        Assert.Equal("redirect_untrusted_host", outcome.ErrorCode);
        Assert.True(outcome.RedirectRejected);
        Assert.True(outcome.IsAmbiguous);
        Assert.Equal(307, outcome.HttpStatus);
        Assert.Equal(LoadState.Pending, outcome.Receipt.State);
        Assert.Equal(0, trap.RequestCount);
        Assert.Equal(1, fe.Requests.Count(r => r.Method == "PUT"));
        Assert.Contains(diagnostics.Events, e => e.ErrorCode == "redirect_untrusted_host");
        var dump = JsonSerializer.Serialize(diagnostics.Events);
        Assert.DoesNotContain("127.0.0.2", dump);
        Assert.DoesNotContain("Authorization", dump);
    }

    [Fact]
    public async Task T22_HttpsToHttpDowngrade_IsRejected_NoHttpRequest()
    {
        var handler = new W1BStubHttpHandler((request, _) => request.Method == HttpMethod.Put
            ? W1BHttpResponses.Redirect(307, "http://fe.example:8443/api/ods/demo/_stream_load")
            : W1BHttpResponses.Json(200, UnknownJson));
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var sink = new DorisStreamLoadSink(http);

        var outcome = await sink.WriteStreamLoadDetailedAsync(
            W1BTestSupport.Sink("https://fe.example:8443"), W1BTestSupport.Table(), W1BTestSupport.Payload,
            "batch_1", CompressionKind.None, null, default);

        Assert.Equal("redirect_downgrade_rejected", outcome.ErrorCode);
        Assert.True(outcome.RedirectRejected);
        Assert.Equal(307, outcome.HttpStatus);
        Assert.NotEmpty(handler.Requests);
        Assert.All(handler.Requests, r => Assert.Equal("https", r.Uri.Scheme));
        Assert.DoesNotContain(handler.Requests, r => r.Uri.Scheme == "http");
    }

    [Fact]
    public async Task T22_RedirectLoop_IsRejectedBeforeSecondPut()
    {
        using var server = new W1BLoopbackDorisServer();
        var self = server.BaseUrl + "/api/ods/demo/_stream_load";
        server.Handler = req => req.Method == "PUT"
            ? W1BResponse.Redirect(self)
            : W1BResponse.FromJson(200, UnknownJson);
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.None, null, default);

        Assert.Equal("redirect_loop_rejected", outcome.ErrorCode);
        Assert.True(outcome.RedirectRejected);
        Assert.Equal(1, server.Requests.Count(r => r.Method == "PUT"));
    }

    [Fact]
    public void T22_RedirectPolicy_FailsClosedOnUntrustedDowngradeLoopHopAndPath()
    {
        var initial = new Uri("http://fe.example/api/ods/demo/_stream_load");
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "fe.example", "be.example" };
        var visited = new HashSet<string>(StringComparer.Ordinal) { DorisRedirectPolicy.Normalize(initial) };

        Assert.Equal("redirect_untrusted_host", DorisRedirectPolicy.Evaluate(initial,
            new Uri("http://evil.example/api/ods/demo/_stream_load"), hosts, visited, 0).ErrorCode);
        Assert.Equal("redirect_target_mismatch", DorisRedirectPolicy.Evaluate(initial,
            new Uri("http://fe.example/api/ods/other/_stream_load"), hosts, visited, 0).ErrorCode);
        Assert.Equal("redirect_userinfo_rejected", DorisRedirectPolicy.Evaluate(initial,
            new Uri("http://user:pw@fe.example/api/ods/demo/_stream_load"), hosts, visited, 0).ErrorCode);
        Assert.Equal("redirect_loop_rejected", DorisRedirectPolicy.Evaluate(initial, initial, hosts, visited, 0).ErrorCode);
        Assert.Equal("redirect_limit_exceeded", DorisRedirectPolicy.Evaluate(initial,
            new Uri("http://be.example/api/ods/demo/_stream_load"), hosts, visited, 3).ErrorCode);
        Assert.Equal("redirect_scheme_unsupported", DorisRedirectPolicy.Evaluate(initial,
            new Uri("ftp://fe.example/api/ods/demo/_stream_load"), hosts, visited, 0).ErrorCode);
        Assert.Equal("redirect_fragment_rejected", DorisRedirectPolicy.Evaluate(initial,
            new Uri("http://fe.example/api/ods/demo/_stream_load#frag"), hosts, visited, 0).ErrorCode);
        Assert.Equal("redirect_missing_location",
            DorisRedirectPolicy.Evaluate(initial, null, hosts, visited, 0).ErrorCode);

        var https = new Uri("https://fe.example/api/ods/demo/_stream_load");
        Assert.Equal("redirect_downgrade_rejected", DorisRedirectPolicy.Evaluate(https,
            new Uri("http://fe.example/api/ods/demo/_stream_load"), hosts,
            new HashSet<string>(StringComparer.Ordinal) { DorisRedirectPolicy.Normalize(https) }, 0).ErrorCode);
        Assert.True(DorisRedirectPolicy.Evaluate(initial,
            new Uri("https://fe.example/api/ods/demo/_stream_load"), hosts, visited, 0).Allowed);
    }

    [Fact]
    public async Task T22_ErrorUrl_IsNeverFetched_AndItsValueIsNotLogged()
    {
        using var trap = new W1BLoopbackDorisServer(IPAddress.Parse("127.0.0.2"),
            _ => W1BResponse.FromJson(200, SuccessBody));
        using var server = new W1BLoopbackDorisServer();
        server.Handler = _ => W1BResponse.FromJson(200, JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["Status"] = "Fail",
            ["ErrorCode"] = "E-7777",
            ["Message"] = "see ErrorURL",
            ["ErrorURL"] = $"http://127.0.0.2:{trap.Port}/err?token=ERR-TOKEN"
        }));
        using var http = W1BTestSupport.NoRedirectClient();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.None, null, default);

        Assert.Equal(LoadState.Failed, outcome.Receipt.State);
        Assert.Equal("E-7777", outcome.ErrorCode);
        Assert.True(diagnostics.Events.Any(e => e.ErrorCode == "load_error_url_present"));
        Assert.Equal(0, trap.RequestCount);
        var dump = JsonSerializer.Serialize(diagnostics.Events);
        Assert.DoesNotContain("ERR-TOKEN", dump);
        Assert.DoesNotContain("127.0.0.2", dump);
        Assert.DoesNotContain("ErrorURL", dump);
        Assert.DoesNotContain("127.0.0.2", JsonSerializer.Serialize(outcome));
    }

    [Fact]
    public async Task T09_MsgSuccessWithStatusNotSuccess_IsNotASuccessfulLoad()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200,
            """{"Status":"Fail","msg":"success","code":0,"Message":"bad rows"}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.None, null, default);

        Assert.Equal(LoadState.Failed, outcome.Receipt.State);
        Assert.Equal("load_status_failed", outcome.ErrorCode);
        Assert.Equal("bad rows", outcome.Receipt.Message);
        Assert.Equal(1, server.RequestCount); // failed early: no state query, no resend
        Assert.False(outcome.CountsVerified);
    }

    [Fact]
    public async Task T09_MsgSuccessWithUnknownStatus_StaysPending()
    {
        using var server = new W1BLoopbackDorisServer(req => req.Method == "PUT"
            ? W1BResponse.FromJson(200, """{"Status":"UNKNOWN","msg":"success","code":0,"TxnId":264}""")
            : W1BResponse.FromJson(200, """{"code":0,"msg":"success","data":"UNKNOWN"}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.None, null, default);

        Assert.Equal(LoadState.Pending, outcome.Receipt.State);
        Assert.Equal("UNKNOWN", outcome.RemoteStateRaw);
        Assert.True(outcome.IsAmbiguous);
        Assert.Equal("264", outcome.TransactionId);
        Assert.Equal(1, server.Requests.Count(r => r.Method == "PUT"));
    }

    [Fact]
    public async Task T09_LabelAlreadyExists_RunningNeverResendsAndQueriesStateOnly()
    {
        using var server = new W1BLoopbackDorisServer(req => req.Method == "PUT"
            ? W1BResponse.FromJson(200,
                """{"Status":"Label Already Exists","ExistingJobStatus":"RUNNING","Label":"batch_1","NumberLoadedRows":999,"NumberFilteredRows":7,"TxnId":264}""")
            : W1BResponse.FromJson(200, """{"code":0,"data":"PREPARE"}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.None, null, default);

        Assert.Equal(LoadState.Pending, outcome.Receipt.State);
        Assert.Equal("RUNNING", outcome.Receipt.ExistingJobStatus);
        Assert.Null(outcome.Receipt.LoadedRows);
        Assert.Null(outcome.Receipt.FilteredRows);
        Assert.Null(outcome.Rows);
        Assert.Equal("264", outcome.TransactionId);
        Assert.Equal(1, server.Requests.Count(r => r.Method == "PUT"));
        Assert.Equal(1, server.Requests.Count(r => r.Method == "GET"));
    }

    [Fact]
    public async Task T09_LabelAlreadyExists_FinishedDuplicateCountersAreIgnored()
    {
        using var server = new W1BLoopbackDorisServer(req => req.Method == "PUT"
            ? W1BResponse.FromJson(200,
                """{"Status":"Label Already Exists","ExistingJobStatus":"FINISHED","NumberLoadedRows":0,"NumberFilteredRows":0}""")
            : W1BResponse.FromJson(200, """{"code":0,"data":"VISIBLE"}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.None, null, default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.Equal("FINISHED", outcome.Receipt.ExistingJobStatus);
        Assert.Null(outcome.Receipt.LoadedRows);
        Assert.Null(outcome.Receipt.FilteredRows);
        Assert.False(outcome.CountsVerified);
        Assert.Equal(1, server.Requests.Count(r => r.Method == "PUT"));
    }

    [Theory]
    [InlineData("""{"code":0,"data":"UNKNOWN"}""", LoadState.Pending, "UNKNOWN", true)]
    [InlineData("""{"code":0,"data":"PREPARE"}""", LoadState.Pending, "PREPARE", true)]
    [InlineData("""{"code":0,"data":"PRECOMMITTED"}""", LoadState.Pending, "PRECOMMITTED", true)]
    [InlineData("""{"code":0,"data":"COMMITTED"}""", LoadState.Committed, "COMMITTED", true)]
    [InlineData("""{"code":0,"data":"VISIBLE"}""", LoadState.Visible, "VISIBLE", false)]
    [InlineData("""{"code":0,"data":"ABORTED"}""", LoadState.Failed, "ABORTED", false)]
    [InlineData("""{"code":0,"data":"visible"}""", LoadState.Visible, "visible", false)]
    [InlineData("""{"msg":"success","code":0,"data":"UNKNOWN"}""", LoadState.Pending, "UNKNOWN", true)]
    public async Task T09_RemoteStatesAreMappedWithoutLosingRawText(
        string json, LoadState expectedState, string expectedRaw, bool expectedAmbiguous)
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, json));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);

        var outcome = await sink.QueryLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl), "batch_1", default);

        Assert.Equal(expectedState, outcome.Receipt.State);
        Assert.Equal(expectedState, outcome.Receipt.State);
        Assert.Equal(expectedRaw, outcome.RemoteStateRaw);
        Assert.Equal(expectedAmbiguous, outcome.IsAmbiguous);
        Assert.False(outcome.CountsVerified);
        Assert.Null(outcome.Rows);
        Assert.Equal(BatchEvidenceSource.LoadStateQuery, outcome.Source);
    }

    [Theory]
    [InlineData("""{"code":1,"data":"VISIBLE"}""", LoadState.Pending, "load_state_business_error")]
    [InlineData("""{"code":0,"data":"VISIBLE","Label":"other_batch"}""", LoadState.Pending, "load_state_label_mismatch")]
    [InlineData("{}", LoadState.Pending, "load_state_unavailable")]
    [InlineData("<invalid>", LoadState.Pending, "load_state_parse_error")]
    [InlineData("""{"code":0,"data":123}""", LoadState.Pending, "load_state_unavailable")]
    public async Task T09_InvalidEnvelopeOrWrongLabel_IsNeverTrusted(
        string json, LoadState expectedState, string expectedCode)
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, json));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);

        var outcome = await sink.QueryLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl), "batch_1", default);

        Assert.Equal(expectedState, outcome.Receipt.State);
        Assert.Equal(expectedCode, outcome.ErrorCode);
        Assert.True(outcome.IsAmbiguous);
    }

    [Fact]
    public async Task T07_VisibleWithoutCounts_IsNotVerified_AndSaysHistoryDisabled()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200,
            """{"code":0,"data":"VISIBLE"}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = new W1BFakeSqlExecutor();
        using var sink = new DorisStreamLoadSink(http, sqlQuery: sql);

        var outcome = await sink.QueryLoadDetailedAsync(
            W1BTestSupport.Sink(server.BaseUrl, readStreamLoadHistory: false), "batch_1", default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.False(outcome.CountsVerified);
        Assert.Null(outcome.Receipt.LoadedRows);
        Assert.Null(outcome.Receipt.FilteredRows);
        Assert.Null(outcome.Rows);
        Assert.Equal("load_history_disabled", outcome.Receipt.Message);
        Assert.Empty(sql.Statements);
        Assert.False(outcome.IsAmbiguous);
    }

    [Fact]
    public async Task T07_ZeroIsAnObservedCount_AndNullIsNotZero()
    {
        using (var zero = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200,
                   """{"code":0,"data":"VISIBLE","NumberLoadedRows":0,"NumberFilteredRows":0,"NumberTotalRows":0,"NumberUnselectedRows":0}""")))
        using (var http = W1BTestSupport.NoRedirectClient())
        using (var sink = new DorisStreamLoadSink(http))
        {
            var outcome = await sink.QueryLoadDetailedAsync(W1BTestSupport.Sink(zero.BaseUrl), "batch_1", default);
            Assert.Equal(0L, outcome.Receipt.LoadedRows);
            Assert.Equal(0L, outcome.Receipt.FilteredRows);
            Assert.NotNull(outcome.Rows);
            Assert.Equal(0L, outcome.Rows.LoadedRows);
            Assert.True(outcome.CountsVerified);
        }

        using (var nulls = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200,
                   """{"code":0,"data":"VISIBLE","NumberLoadedRows":null,"NumberFilteredRows":0}""")))
        using (var http = W1BTestSupport.NoRedirectClient())
        using (var sink = new DorisStreamLoadSink(http))
        {
            var outcome = await sink.QueryLoadDetailedAsync(W1BTestSupport.Sink(nulls.BaseUrl), "batch_1", default);
            Assert.Null(outcome.Receipt.LoadedRows);
            Assert.Equal(0L, outcome.Receipt.FilteredRows);
            Assert.Null(outcome.Rows!.LoadedRows);
            Assert.False(outcome.CountsVerified);
        }
    }

    [Theory]
    [InlineData("""{"code":0,"data":"VISIBLE","NumberLoadedRows":2,"NumberFilteredRows":0,"NumberTotalRows":2}""", true)]
    [InlineData("""{"code":0,"data":"VISIBLE","NumberLoadedRows":"2","NumberFilteredRows":"0"}""", true)]
    [InlineData("""{"code":0,"data":"VISIBLE","NumberLoadedRows":2,"NumberFilteredRows":1,"NumberTotalRows":3}""", false)]
    [InlineData("""{"code":0,"data":"VISIBLE","NumberLoadedRows":2,"NumberFilteredRows":0,"NumberTotalRows":5}""", false)]
    [InlineData("""{"code":0,"data":"VISIBLE","NumberLoadedRows":2}""", false)]
    [InlineData("""{"code":0,"data":"VISIBLE","NumberLoadedRows":2,"NumberFilteredRows":0,"NumberUnselectedRows":1,"NumberTotalRows":3}""", false)]
    public async Task T09_CountsVerified_RequiresCompleteConsistentZeroFilterCounts(string json, bool expected)
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, json));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);

        var outcome = await sink.QueryLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl), "batch_1", default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.Equal(expected, outcome.CountsVerified);
    }

    [Fact]
    public void T09_TransactionId_IsParsedAndInvalidValuesBecomeNull()
    {
        var valid = DorisResponseParser.ParseStreamLoad("batch_1",
            """{"Status":"Success","TxnId":264,"NumberLoadedRows":1,"NumberFilteredRows":0}""");
        Assert.Equal("264", valid.TransactionId);
        Assert.False(valid.TransactionIdInvalid);

        var text = DorisResponseParser.ParseStreamLoad("batch_1", """{"Status":"Success","TransactionId":"000264"}""");
        Assert.Equal("000264", text.TransactionId);
        Assert.False(text.TransactionIdInvalid);

        var zero = DorisResponseParser.ParseStreamLoad("batch_1", """{"Status":"Success","TxnId":0}""");
        Assert.Null(zero.TransactionId);
        Assert.True(zero.TransactionIdInvalid);

        var garbage = DorisResponseParser.ParseStreamLoad("batch_1", """{"Status":"Success","TxnId":"abc"}""");
        Assert.Null(garbage.TransactionId);
        Assert.True(garbage.TransactionIdInvalid);

        var missing = DorisResponseParser.ParseStreamLoad("batch_1", """{"Status":"Success"}""");
        Assert.Null(missing.TransactionId);
        Assert.False(missing.TransactionIdInvalid);
    }

    [Fact]
    public async Task T09_TxnIdConflict_EntersConflictWithoutOverwritingEvidence()
    {
        using var server = new W1BLoopbackDorisServer(req => req.Method == "PUT"
            ? W1BResponse.FromJson(200, """{"Status":"UNKNOWN","TxnId":264}""")
            : W1BResponse.FromJson(200,
                """{"code":0,"data":"VISIBLE","TxnId":999,"NumberLoadedRows":2,"NumberFilteredRows":0,"NumberTotalRows":2}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.None, null, default);

        Assert.Equal(LoadState.Pending, outcome.Receipt.State);
        Assert.Equal("load_txn_id_conflict", outcome.Receipt.Message);
        Assert.Equal("load_txn_id_conflict", outcome.ErrorCode);
        Assert.True(outcome.IsAmbiguous);
        Assert.False(outcome.CountsVerified);
        Assert.Equal("264", outcome.TransactionId);
        Assert.Contains(diagnostics.Events, e => e.ErrorCode == "load_txn_id_conflict");
    }

    [Fact]
    public async Task T09_SameTxnIdDoesNotConflict()
    {
        using var server = new W1BLoopbackDorisServer(req => req.Method == "PUT"
            ? W1BResponse.FromJson(200, """{"Status":"UNKNOWN","TxnId":264}""")
            : W1BResponse.FromJson(200,
                """{"code":0,"data":"VISIBLE","TxnId":264,"NumberLoadedRows":2,"NumberFilteredRows":0,"NumberTotalRows":2}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.None, null, default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.True(outcome.CountsVerified);
        Assert.Equal("264", outcome.TransactionId);
    }

    [Fact]
    public async Task T09_ConflictBetweenPutAndState_IsPreservedAsConflict()
    {
        using var server = new W1BLoopbackDorisServer(req => req.Method == "PUT"
            ? W1BResponse.FromJson(200, """{"Status":"Publish Timeout","NumberLoadedRows":2,"NumberFilteredRows":0}""")
            : W1BResponse.FromJson(200,
                """{"code":0,"data":"VISIBLE","NumberLoadedRows":1,"NumberFilteredRows":1,"NumberTotalRows":2}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.None, null, default);

        Assert.Equal(LoadState.Pending, outcome.Receipt.State);
        Assert.Equal("load_evidence_conflict", outcome.Receipt.Message);
        Assert.Equal("load_evidence_conflict", outcome.ErrorCode);
        Assert.True(outcome.IsAmbiguous);
    }

    [Fact]
    public async Task T11_LostResponse_IsAmbiguousAndQueryRecoversStateWithoutInventingCounts()
    {
        using var server = new W1BLoopbackDorisServer(req => req.Method == "PUT"
            ? new W1BResponse { DropWithoutResponse = true }
            : W1BResponse.FromJson(200, """{"code":0,"data":"VISIBLE"}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.None, null, default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.Equal("load_response_unavailable", outcome.ErrorCode);
        Assert.Null(outcome.HttpStatus); // no HTTP response for the PUT
        Assert.Null(outcome.Receipt.LoadedRows);
        Assert.False(outcome.CountsVerified);
        Assert.Equal(1, server.Requests.Count(r => r.Method == "PUT"));
        Assert.Equal(1, server.Requests.Count(r => r.Method == "GET"));
        Assert.NotNull(outcome.FirstErrorRef);
    }

    [Fact]
    public async Task T11_Timeout_OnPut_IsAmbiguousAndDoesNotResend()
    {
        using var server = new W1BLoopbackDorisServer(req => req.Method == "PUT"
            ? new W1BResponse { HoldOpen = true }
            : W1BResponse.FromJson(200, UnknownJson));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);

        var started = DateTime.UtcNow;
        var outcome = await sink.WriteStreamLoadDetailedAsync(
            W1BTestSupport.Sink(server.BaseUrl, timeoutSeconds: 1), W1BTestSupport.Table(),
            W1BTestSupport.Payload, "batch_1", CompressionKind.None, null, default);
        var elapsed = DateTime.UtcNow - started;

        Assert.Equal("load_response_timeout", outcome.ErrorCode);
        Assert.Equal(LoadState.Pending, outcome.Receipt.State);
        Assert.True(outcome.IsAmbiguous);
        Assert.Equal(1, server.Requests.Count(r => r.Method == "PUT"));
        Assert.True(elapsed < TimeSpan.FromSeconds(20), $"elapsed={elapsed}");
    }

    [Fact]
    public async Task T11_TruncatedResponse_IsAmbiguousAndDoesNotResend()
    {
        using var server = new W1BLoopbackDorisServer(req => req.Method == "PUT"
            ? new W1BResponse { BodyText = SuccessBody, TruncateBody = true }
            : W1BResponse.FromJson(200, UnknownJson));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.None, null, default);

        Assert.Equal(LoadState.Pending, outcome.Receipt.State);
        Assert.True(outcome.IsAmbiguous);
        Assert.Equal("load_response_unavailable", outcome.ErrorCode);
        Assert.Equal(1, server.Requests.Count(r => r.Method == "PUT"));
    }

    [Fact]
    public async Task T23_HistoryPermissionDenied_StaysVisibleAndNotCountsVerified()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200,
            """{"code":0,"data":"VISIBLE"}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = new W1BFakeSqlExecutor
        {
            Handler = _ => new DorisSqlQueryResult
            {
                Failure = DorisSqlFailureKind.PermissionDenied,
                ErrorCode = "sql_permission_denied",
                MySqlErrorNumber = 1142
            }
        };
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics, sql);

        var outcome = await sink.QueryLoadDetailedAsync(
            W1BTestSupport.Sink(server.BaseUrl, readStreamLoadHistory: true), "batch_1", default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.Equal("load_history_permission_denied", outcome.Receipt.Message);
        Assert.Equal("load_history_permission_denied", outcome.ErrorCode);
        Assert.False(outcome.CountsVerified);
        Assert.NotEqual(LoadState.Failed, outcome.Receipt.State);
        Assert.Contains(diagnostics.Events, e => e.ErrorCategory == DiagnosticErrorCategory.Permission);
        var statement = Assert.Single(sql.Statements);
        Assert.Contains("SHOW STREAM LOAD FROM `ods` WHERE LABEL = @label", statement.Sql, StringComparison.Ordinal);
        Assert.Equal("batch_1", Assert.Single(statement.Parameters).Value);
        Assert.DoesNotContain("batch_1", statement.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task T23_HistoryEnabled_FillsCountsFromMatchingSuccessRow()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200,
            """{"code":0,"data":"VISIBLE"}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = new W1BFakeSqlExecutor
        {
            Handler = _ => new DorisSqlQueryResult
            {
                Rows =
                [
                    W1BTestSupport.Row(
                        ("Label", "batch_1"), ("Db", "ods"), ("Table", "demo"), ("Status", "SUCCESS"),
                        ("LoadedRows", "2"), ("FilteredRows", "0"), ("TotalRows", "2"),
                        ("UnselectedRows", "0"), ("LoadBytes", "123"), ("TxnId", "264"))
                ]
            }
        };
        using var sink = new DorisStreamLoadSink(http, sqlQuery: sql);

        var outcome = await sink.QueryLoadDetailedAsync(
            W1BTestSupport.Sink(server.BaseUrl, readStreamLoadHistory: true), "batch_1", default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.True(outcome.CountsVerified);
        Assert.Equal(2L, outcome.Receipt.LoadedRows);
        Assert.Equal(0L, outcome.Receipt.FilteredRows);
        Assert.Equal(123L, outcome.Receipt.LoadBytes);
        Assert.Equal("show_stream_load", outcome.Receipt.ConfirmedBy);
        Assert.Equal("264", outcome.TransactionId);
        Assert.Equal(BatchEvidenceSource.StreamLoadHistoryQuery, outcome.Source);
        Assert.Null(outcome.ErrorCode);
    }

    [Fact]
    public async Task T23_HistoryRowWithoutCounts_DoesNotVerifyVisibleState()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200,
            """{"code":0,"data":"VISIBLE"}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = new W1BFakeSqlExecutor
        {
            Handler = _ => new DorisSqlQueryResult
            {
                Rows =
                [
                    W1BTestSupport.Row(("Label", "batch_1"), ("Db", "ods"), ("Table", "demo"),
                        ("Status", "SUCCESS"), ("LoadedRows", null), ("FilteredRows", null))
                ]
            }
        };
        using var sink = new DorisStreamLoadSink(http, sqlQuery: sql);

        var outcome = await sink.QueryLoadDetailedAsync(
            W1BTestSupport.Sink(server.BaseUrl, readStreamLoadHistory: true), "batch_1", default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.False(outcome.CountsVerified);
        Assert.Null(outcome.Receipt.LoadedRows);
        Assert.Equal("load_history_counts_missing", outcome.Receipt.Message);
    }

    [Fact]
    public async Task T23_HistoryRowWithOtherLabel_IsIgnored()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200,
            """{"code":0,"data":"VISIBLE"}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = new W1BFakeSqlExecutor
        {
            Handler = _ => new DorisSqlQueryResult
            {
                Rows =
                [
                    W1BTestSupport.Row(("Label", "batch_10"), ("Db", "ods"), ("Table", "demo"),
                        ("Status", "SUCCESS"), ("LoadedRows", "2"), ("FilteredRows", "0"))
                ]
            }
        };
        using var sink = new DorisStreamLoadSink(http, sqlQuery: sql);

        var outcome = await sink.QueryLoadDetailedAsync(
            W1BTestSupport.Sink(server.BaseUrl, readStreamLoadHistory: true), "batch_1", default);

        Assert.Equal("load_history_missing", outcome.Receipt.Message);
        Assert.False(outcome.CountsVerified);
        Assert.Null(outcome.Receipt.LoadedRows);
    }

    [Theory]
    [InlineData("PREPARE", LoadState.Pending, true)]
    [InlineData("COMMITTED", LoadState.Committed, true)]
    [InlineData("VISIBLE", LoadState.Visible, false)]
    [InlineData("ABORTED", LoadState.Failed, false)]
    public async Task T23_TransactionLookup_MapsExactLabelStatusWithoutInventingCounts(
        string status, LoadState expectedState, bool expectedAmbiguous)
    {
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = new W1BFakeSqlExecutor
        {
            Handler = _ => new DorisSqlQueryResult
            {
                Rows =
                [
                    W1BTestSupport.Row(("TransactionId", "264"), ("Label", "batch_1"), ("Status", status))
                ]
            }
        };
        using var sink = new DorisStreamLoadSink(http, sqlQuery: sql);

        var outcome = await sink.QueryTransactionDetailedAsync(W1BTestSupport.Sink("http://127.0.0.1:1"),
            "batch_1", default);

        Assert.Equal(expectedState, outcome.Receipt.State);
        Assert.Equal(status, outcome.RemoteStateRaw);
        Assert.Equal("264", outcome.TransactionId);
        Assert.Equal(expectedAmbiguous, outcome.IsAmbiguous);
        Assert.False(outcome.CountsVerified);
        Assert.Null(outcome.Rows);
        Assert.Equal(BatchEvidenceSource.TransactionQuery, outcome.Source);
        Assert.Equal("show_transaction", outcome.Receipt.ConfirmedBy);
        var statement = Assert.Single(sql.Statements);
        Assert.Contains("SHOW TRANSACTION FROM `ods` WHERE LABEL = @label", statement.Sql, StringComparison.Ordinal);
        Assert.Equal("batch_1", Assert.Single(statement.Parameters).Value);
    }

    [Fact]
    public async Task T23_TransactionLookup_PermissionDenied_IsUnavailablePendingNotWriteFailure()
    {
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = new W1BFakeSqlExecutor
        {
            Handler = _ => new DorisSqlQueryResult
            {
                Failure = DorisSqlFailureKind.PermissionDenied,
                ErrorCode = "sql_permission_denied",
                MySqlErrorNumber = 1142
            }
        };
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics, sql);

        var outcome = await sink.QueryTransactionDetailedAsync(W1BTestSupport.Sink("http://127.0.0.1:1"),
            "batch_1", default);

        Assert.Equal(LoadState.Pending, outcome.Receipt.State);
        Assert.Equal("transaction_lookup_unavailable", outcome.Receipt.Message);
        Assert.Equal("transaction_lookup_unavailable", outcome.ErrorCode);
        Assert.True(outcome.IsAmbiguous);
        Assert.NotEqual(LoadState.Failed, outcome.Receipt.State);
        Assert.Contains(diagnostics.Events, e => e.ErrorCategory == DiagnosticErrorCategory.Permission);
    }

    [Fact]
    public async Task T23_TransactionLookup_ExactLabel_RejectsSuffixCollisionAndAmbiguity()
    {
        using var http = W1BTestSupport.NoRedirectClient();
        var suffix = new W1BFakeSqlExecutor
        {
            Handler = _ => new DorisSqlQueryResult
            {
                Rows = [W1BTestSupport.Row(("TransactionId", "264"), ("Label", "batch_10"), ("Status", "VISIBLE"))]
            }
        };
        using (var sink = new DorisStreamLoadSink(http, sqlQuery: suffix))
        {
            var outcome = await sink.QueryTransactionDetailedAsync(W1BTestSupport.Sink("http://127.0.0.1:1"),
                "batch_1", default);
            Assert.Equal("transaction_not_found", outcome.ErrorCode);
            Assert.Equal(LoadState.Pending, outcome.Receipt.State);
        }

        var ambiguous = new W1BFakeSqlExecutor
        {
            Handler = _ => new DorisSqlQueryResult
            {
                Rows =
                [
                    W1BTestSupport.Row(("TransactionId", "264"), ("Label", "batch_1"), ("Status", "VISIBLE")),
                    W1BTestSupport.Row(("TransactionId", "999"), ("Label", "batch_1"), ("Status", "ABORTED"))
                ]
            }
        };
        using (var sink = new DorisStreamLoadSink(http, sqlQuery: ambiguous))
        {
            var outcome = await sink.QueryTransactionDetailedAsync(W1BTestSupport.Sink("http://127.0.0.1:1"),
                "batch_1", default);
            Assert.Equal("transaction_lookup_ambiguous", outcome.ErrorCode);
            Assert.Equal(LoadState.Pending, outcome.Receipt.State);
            Assert.True(outcome.IsAmbiguous);
            Assert.Null(outcome.TransactionId);
        }
    }

    [Fact]
    public async Task T23_FiveBatchTransportLedger_OnlyCountsVerifiedVisibleRowsToward150000()
    {
        using var server = new W1BLoopbackDorisServer();
        server.Handler = req =>
        {
            var label = LabelOf(req.Target);
            return label switch
            {
                "f3-4" => W1BResponse.FromJson(200, """{"code":0,"data":"VISIBLE"}"""),
                "f3-5" => W1BResponse.FromJson(200, UnknownJson),
                _ => W1BResponse.FromJson(200,
                    """{"code":0,"data":"VISIBLE","NumberLoadedRows":50000,"NumberFilteredRows":0,"NumberTotalRows":50000,"NumberUnselectedRows":0}""")
            };
        };
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);
        var cfg = W1BTestSupport.Sink(server.BaseUrl);

        var outcomes = new List<BatchTransportOutcome>();
        foreach (var label in new[] { "f3-1", "f3-2", "f3-3", "f3-4", "f3-5" })
        {
            outcomes.Add(await sink.QueryLoadDetailedAsync(cfg, label, default));
        }

        var verified = outcomes.Where(o => o.CountsVerified && o.Receipt.LoadedRows == 50000 &&
            o.Receipt.FilteredRows == 0).ToList();
        Assert.Equal(3, verified.Count);
        Assert.Equal(150000L, verified.Sum(o => o.Receipt.LoadedRows!.Value));
        Assert.Equal(4, outcomes.Count(o => o.Receipt.State == LoadState.Visible));
        var visibleMissingCounts = outcomes.Single(o => o.Receipt.State == LoadState.Visible && !o.CountsVerified);
        Assert.Null(visibleMissingCounts.Receipt.LoadedRows);
        var unknown = outcomes.Single(o => o.Receipt.State == LoadState.Pending);
        Assert.True(unknown.IsAmbiguous);
        Assert.False(unknown.CountsVerified);
    }

    private static string LabelOf(string target)
    {
        var query = target.Split('?', 2)[1];
        var part = query.Split('&').First(p => p.StartsWith("label=", StringComparison.Ordinal));
        return Uri.UnescapeDataString(part["label=".Length..]);
    }
}
