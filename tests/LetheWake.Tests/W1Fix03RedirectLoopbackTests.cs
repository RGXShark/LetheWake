using System.Net;
using LetheWake.Contracts;
using LetheWake.Sink.Doris;
using LetheWake.Storage.Sqlite;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W1 fix 03 (P0-3): real DorisStreamLoadSink HTTP sending chain over loopback listener servers.
/// FE, authorized BE and an unauthorized same-host port are distinct dynamic loopback listeners.
/// Every credential is synthetic; diagnostics/outcome must never contain it.
/// </summary>
public sealed class W1Fix03RedirectLoopbackTests
{
    private const string StreamLoadPath = "/api/ods/demo/_stream_load";

    [Fact]
    public async Task W1Fix03_Authorized307_ReplaysExactAuthorizationCompressionAndBytes_AndReturnsVisible()
    {
        using var be = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, W1Fix03Support.SuccessBody));
        using var fe = new W1BLoopbackDorisServer();
        fe.Handler = req => req.Method == "PUT"
            ? W1BResponse.Redirect(be.BaseUrl + StreamLoadPath)
            : W1BResponse.FromJson(200, W1Fix03Support.UnknownJson);
        using var http = W1Fix03Support.Client();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(
            W1Fix03Support.Sink(fe.BaseUrl, be.BaseUrl),
            W1BTestSupport.Table(),
            W1BTestSupport.Payload,
            "batch_1",
            CompressionKind.Zstd,
            "tp_day",
            default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.True(outcome.CountsVerified);
        Assert.Equal(2L, outcome.Receipt.LoadedRows);
        Assert.Equal(200, outcome.HttpStatus);
        Assert.Null(outcome.ErrorCode);
        Assert.False(outcome.RedirectRejected);
        Assert.False(outcome.IsAmbiguous);
        Assert.False(outcome.RequestRejected);
        Assert.Single(fe.Requests);
        Assert.Single(be.Requests);

        var initial = fe.Requests[0];
        var redirected = be.Requests[0];
        Assert.Equal("PUT", initial.Method);
        Assert.Equal("PUT", redirected.Method);
        Assert.Equal(initial.Target, redirected.Target);
        Assert.Equal(W1BTestSupport.Payload, initial.Body);
        Assert.Equal(W1BTestSupport.Payload, redirected.Body);
        Assert.Equal("zstd", initial.Header("compress_type"));
        Assert.Equal("zstd", redirected.Header("compress_type"));
        Assert.Equal(W1Fix03Support.AuthorizationHeader, redirected.Header("Authorization"));
        Assert.Equal("batch_1", redirected.Header("label"));
        Assert.Equal("tp_day", redirected.Header("temporary_partitions"));
        Assert.Equal("csv", redirected.Header("format"));
        Assert.Equal("MERGE", redirected.Header("merge_type"));
        Assert.Equal("true", redirected.Header("strict_mode"));
        Assert.Equal("0", redirected.Header("max_filter_ratio"));

        foreach (var name in initial.Headers.Keys.Where(name =>
                     !string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase)))
        {
            Assert.Equal(initial.Header(name), redirected.Header(name));
        }

        Assert.Contains(diagnostics.Events, e =>
            e.Stage == DiagnosticStage.Redirect && e.ErrorCategory == DiagnosticErrorCategory.None);
        W1Fix03Support.AssertNoCredentialLeak(diagnostics.Events, outcome);
    }

    [Theory]
    [InlineData(false, DorisRedirectPolicy.ConfigureBeHttpEndpointsErrorCode)]
    [InlineData(true, DorisRedirectPolicy.UntrustedEndpointErrorCode)]
    public async Task W1Fix03_307ToSameHostUnconfiguredPort_IsRejected_AndTrapReceivesNothing(
        bool beConfigured, string expectedCode)
    {
        using var trap = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, W1Fix03Support.SuccessBody));
        using var configuredBe = new W1BLoopbackDorisServer(_ =>
            W1BResponse.FromJson(200, W1Fix03Support.SuccessBody));
        using var fe = new W1BLoopbackDorisServer();
        fe.Handler = req => req.Method == "PUT"
            ? W1BResponse.Redirect($"http://127.0.0.1:{trap.Port}" + StreamLoadPath)
            : W1BResponse.FromJson(200, W1Fix03Support.UnknownJson);
        using var http = W1Fix03Support.Client();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(
            W1Fix03Support.Sink(fe.BaseUrl, beConfigured ? configuredBe.BaseUrl : null),
            W1BTestSupport.Table(),
            W1BTestSupport.Payload,
            "batch_1",
            CompressionKind.Gzip,
            null,
            default);

        Assert.Equal(expectedCode, outcome.ErrorCode);
        Assert.True(outcome.RedirectRejected);
        Assert.True(outcome.IsAmbiguous);
        Assert.False(outcome.CountsVerified);
        Assert.Equal(LoadState.Pending, outcome.Receipt.State);
        Assert.Null(outcome.Receipt.LoadedRows);
        Assert.Equal(307, outcome.HttpStatus);

        W1Fix03Support.AssertListenerReceivedNothing(trap);
        Assert.Equal(0, configuredBe.RequestCount);
        Assert.Equal(1, fe.Requests.Count(r => r.Method == "PUT"));
        Assert.Contains(diagnostics.Events, e => e.ErrorCode == expectedCode);
        W1Fix03Support.AssertNoCredentialLeak(diagnostics.Events, outcome);
    }

    [Fact]
    public async Task W1Fix03_DirectToBe_UsesConfiguredBeEndpoint_AndNeverCallsFe()
    {
        using var be = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, W1Fix03Support.SuccessBody));
        using var fe = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, W1Fix03Support.UnknownJson));
        using var http = W1Fix03Support.Client();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(
            W1Fix03Support.Sink(fe.BaseUrl, be.BaseUrl, directToBe: true),
            W1BTestSupport.Table(),
            W1BTestSupport.Payload,
            "batch_1",
            CompressionKind.Gzip,
            null,
            default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.True(outcome.CountsVerified);
        Assert.Null(outcome.ErrorCode);
        Assert.Equal(0, fe.RequestCount);
        Assert.Single(be.Requests);

        var request = be.Requests[0];
        Assert.Equal(W1Fix03Support.AuthorizationHeader, request.Header("Authorization"));
        Assert.Equal("gz", request.Header("compress_type"));
        Assert.Equal(W1BTestSupport.Payload, request.Body);
        W1Fix03Support.AssertNoCredentialLeak(diagnostics.Events, outcome);
    }

    [Fact]
    public async Task W1Fix03_DirectToBe_RejectsRedirectToSameHostUnconfiguredPort()
    {
        using var trap = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, W1Fix03Support.SuccessBody));
        using var be = new W1BLoopbackDorisServer();
        using var fe = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, W1Fix03Support.UnknownJson));
        be.Handler = req => req.Method == "PUT"
            ? W1BResponse.Redirect($"http://127.0.0.1:{trap.Port}" + StreamLoadPath)
            : W1BResponse.FromJson(200, W1Fix03Support.UnknownJson);
        using var http = W1Fix03Support.Client();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(
            W1Fix03Support.Sink(fe.BaseUrl, be.BaseUrl, directToBe: true),
            W1BTestSupport.Table(),
            W1BTestSupport.Payload,
            "batch_1",
            CompressionKind.None,
            null,
            default);

        Assert.Equal(DorisRedirectPolicy.UntrustedEndpointErrorCode, outcome.ErrorCode);
        Assert.True(outcome.RedirectRejected);
        Assert.True(outcome.IsAmbiguous);
        Assert.False(outcome.CountsVerified);
        W1Fix03Support.AssertListenerReceivedNothing(trap);
        Assert.Equal(1, be.Requests.Count(r => r.Method == "PUT"));
        Assert.Equal(0, fe.Requests.Count(r => r.Method == "PUT"));
        W1Fix03Support.AssertNoCredentialLeak(diagnostics.Events, outcome);
    }

    [Fact]
    public async Task W1Fix03_Ipv6Loopback_Authorized307_ReplaysExactRequestAndSucceeds()
    {
        using var be = new W1BLoopbackDorisServer(IPAddress.IPv6Loopback,
            _ => W1BResponse.FromJson(200, W1Fix03Support.SuccessBody));
        using var fe = new W1BLoopbackDorisServer(IPAddress.IPv6Loopback);
        var feUrl = $"http://[::1]:{fe.Port}";
        var beUrl = $"http://[::1]:{be.Port}";
        fe.Handler = req => req.Method == "PUT"
            ? W1BResponse.Redirect(beUrl + StreamLoadPath)
            : W1BResponse.FromJson(200, W1Fix03Support.UnknownJson);
        using var http = W1Fix03Support.Client();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(
            W1Fix03Support.Sink(feUrl, beUrl),
            W1BTestSupport.Table(),
            W1BTestSupport.Payload,
            "batch_1",
            CompressionKind.Zstd,
            null,
            default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.True(outcome.CountsVerified);
        Assert.Null(outcome.ErrorCode);
        Assert.Equal(1, fe.Requests.Count(r => r.Method == "PUT"));
        Assert.Single(be.Requests);
        Assert.Equal(W1Fix03Support.AuthorizationHeader, be.Requests[0].Header("Authorization"));
        Assert.Equal("zstd", be.Requests[0].Header("compress_type"));
        Assert.Equal(W1BTestSupport.Payload, be.Requests[0].Body);
        W1Fix03Support.AssertNoCredentialLeak(diagnostics.Events, outcome);
    }

    [Fact]
    public async Task W1Fix03_Ipv6Loopback_UnconfiguredSameHostPort_IsRejected_AndTrapReceivesNothing()
    {
        using var trap = new W1BLoopbackDorisServer(IPAddress.IPv6Loopback,
            _ => W1BResponse.FromJson(200, W1Fix03Support.SuccessBody));
        using var fe = new W1BLoopbackDorisServer(IPAddress.IPv6Loopback);
        var feUrl = $"http://[::1]:{fe.Port}";
        fe.Handler = req => req.Method == "PUT"
            ? W1BResponse.Redirect($"http://[::1]:{trap.Port}" + StreamLoadPath)
            : W1BResponse.FromJson(200, W1Fix03Support.UnknownJson);
        using var http = W1Fix03Support.Client();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(
            W1Fix03Support.Sink(feUrl),
            W1BTestSupport.Table(),
            W1BTestSupport.Payload,
            "batch_1",
            CompressionKind.None,
            null,
            default);

        Assert.Equal(DorisRedirectPolicy.ConfigureBeHttpEndpointsErrorCode, outcome.ErrorCode);
        Assert.True(outcome.RedirectRejected);
        Assert.True(outcome.IsAmbiguous);
        Assert.False(outcome.CountsVerified);
        W1Fix03Support.AssertListenerReceivedNothing(trap);
        Assert.Equal(1, fe.Requests.Count(r => r.Method == "PUT"));
        W1Fix03Support.AssertNoCredentialLeak(diagnostics.Events, outcome);
    }

    [Fact]
    public async Task W1Fix03_HttpsToHttpDowngrade_IsRejected_AndTheHttpTrapReceivesNothing()
    {
        using var trap = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, W1Fix03Support.SuccessBody));
        var handler = new W1BStubHttpHandler((request, _) => request.Method == HttpMethod.Put
            ? W1BHttpResponses.Redirect(307, $"http://127.0.0.1:{trap.Port}" + StreamLoadPath)
            : W1BHttpResponses.Json(200, W1Fix03Support.UnknownJson));
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(
            W1Fix03Support.Sink("https://fe.example:8443", "https://be.example:8443"),
            W1BTestSupport.Table(),
            W1BTestSupport.Payload,
            "batch_1",
            CompressionKind.None,
            null,
            default);

        Assert.Equal("redirect_downgrade_rejected", outcome.ErrorCode);
        Assert.True(outcome.RedirectRejected);
        Assert.Equal(307, outcome.HttpStatus);
        Assert.NotEmpty(handler.Requests);
        Assert.All(handler.Requests, r => Assert.Equal("https", r.Uri.Scheme));
        W1Fix03Support.AssertListenerReceivedNothing(trap);
        Assert.Contains(diagnostics.Events, e => e.ErrorCode == "redirect_downgrade_rejected");
        W1Fix03Support.AssertNoCredentialLeak(diagnostics.Events, outcome);
    }

    [Fact]
    public async Task W1Fix03_307WithUserInfo_IsRejected_AndAuthorizedBeReceivesNothing()
    {
        using var be = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, W1Fix03Support.SuccessBody));
        using var fe = new W1BLoopbackDorisServer();
        fe.Handler = req => req.Method == "PUT"
            ? W1BResponse.Redirect(
                $"http://{W1Fix03Support.Username}:{W1Fix03Support.Password}@127.0.0.1:{be.Port}" + StreamLoadPath)
            : W1BResponse.FromJson(200, W1Fix03Support.UnknownJson);
        using var http = W1Fix03Support.Client();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(
            W1Fix03Support.Sink(fe.BaseUrl, be.BaseUrl),
            W1BTestSupport.Table(),
            W1BTestSupport.Payload,
            "batch_1",
            CompressionKind.None,
            null,
            default);

        Assert.Equal("redirect_userinfo_rejected", outcome.ErrorCode);
        Assert.True(outcome.RedirectRejected);
        Assert.True(outcome.IsAmbiguous);
        W1Fix03Support.AssertListenerReceivedNothing(be);
        Assert.Equal(1, fe.Requests.Count(r => r.Method == "PUT"));
        W1Fix03Support.AssertNoCredentialLeak(diagnostics.Events, outcome);
    }

    [Theory]
    [InlineData("/api/ods/other/_stream_load")]
    [InlineData("/api/ods/DEMO/_stream_load")]
    [InlineData("/api/ods/demo/_stream_load/extra")]
    [InlineData("/api/ods/demo/_stream_load?x=1")]
    public async Task W1Fix03_307WithChangedPathOrQuery_IsRejected_AndAuthorizedBeReceivesNothing(string suffix)
    {
        using var be = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, W1Fix03Support.SuccessBody));
        using var fe = new W1BLoopbackDorisServer();
        fe.Handler = req => req.Method == "PUT"
            ? W1BResponse.Redirect(be.BaseUrl + suffix)
            : W1BResponse.FromJson(200, W1Fix03Support.UnknownJson);
        using var http = W1Fix03Support.Client();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(
            W1Fix03Support.Sink(fe.BaseUrl, be.BaseUrl),
            W1BTestSupport.Table(),
            W1BTestSupport.Payload,
            "batch_1",
            CompressionKind.None,
            null,
            default);

        Assert.Equal("redirect_target_mismatch", outcome.ErrorCode);
        Assert.True(outcome.RedirectRejected);
        Assert.True(outcome.IsAmbiguous);
        W1Fix03Support.AssertListenerReceivedNothing(be);
        Assert.Equal(1, fe.Requests.Count(r => r.Method == "PUT"));
        W1Fix03Support.AssertNoCredentialLeak(diagnostics.Events, outcome);
    }

    [Fact]
    public async Task W1Fix03_RedirectLoopBetweenConfiguredEndpoints_StopsBeforeThirdPut()
    {
        using var fe = new W1BLoopbackDorisServer();
        using var be = new W1BLoopbackDorisServer();
        var feTarget = fe.BaseUrl + StreamLoadPath;
        var beTarget = be.BaseUrl + StreamLoadPath;
        fe.Handler = req => req.Method == "PUT"
            ? W1BResponse.Redirect(beTarget)
            : W1BResponse.FromJson(200, W1Fix03Support.UnknownJson);
        be.Handler = req => req.Method == "PUT"
            ? W1BResponse.Redirect(feTarget)
            : W1BResponse.FromJson(200, W1Fix03Support.UnknownJson);
        using var http = W1Fix03Support.Client();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(
            W1Fix03Support.Sink(fe.BaseUrl, be.BaseUrl),
            W1BTestSupport.Table(),
            W1BTestSupport.Payload,
            "batch_1",
            CompressionKind.None,
            null,
            default);

        Assert.Equal("redirect_loop_rejected", outcome.ErrorCode);
        Assert.True(outcome.RedirectRejected);
        Assert.Equal(1, fe.Requests.Count(r => r.Method == "PUT"));
        Assert.Equal(1, be.Requests.Count(r => r.Method == "PUT"));
        Assert.Contains(diagnostics.Events, e => e.ErrorCode == "redirect_loop_rejected");
        W1Fix03Support.AssertNoCredentialLeak(diagnostics.Events, outcome);
    }

    [Fact]
    public async Task W1Fix03_RedirectHopLimit_StopsAfterThreeAuthorizedRedirects()
    {
        using var fe = new W1BLoopbackDorisServer();
        using var be1 = new W1BLoopbackDorisServer();
        using var be2 = new W1BLoopbackDorisServer();
        using var be3 = new W1BLoopbackDorisServer();
        using var be4 = new W1BLoopbackDorisServer();
        fe.Handler = PutRedirect(be1.BaseUrl + StreamLoadPath);
        be1.Handler = PutRedirect(be2.BaseUrl + StreamLoadPath);
        be2.Handler = PutRedirect(be3.BaseUrl + StreamLoadPath);
        be3.Handler = PutRedirect(be4.BaseUrl + StreamLoadPath);
        be4.Handler = PutRedirect(be1.BaseUrl + StreamLoadPath);
        using var http = W1Fix03Support.Client();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(
            W1Fix03Support.Sink(fe.BaseUrl,
                $"{be1.BaseUrl},{be2.BaseUrl},{be3.BaseUrl},{be4.BaseUrl}"),
            W1BTestSupport.Table(),
            W1BTestSupport.Payload,
            "batch_1",
            CompressionKind.None,
            null,
            default);

        Assert.Equal("redirect_limit_exceeded", outcome.ErrorCode);
        Assert.True(outcome.RedirectRejected);
        Assert.True(outcome.IsAmbiguous);
        Assert.Equal(1, fe.Requests.Count(r => r.Method == "PUT"));
        Assert.Equal(1, be1.Requests.Count(r => r.Method == "PUT"));
        Assert.Equal(1, be2.Requests.Count(r => r.Method == "PUT"));
        Assert.Equal(1, be3.Requests.Count(r => r.Method == "PUT"));
        Assert.Equal(0, be4.RequestCount);
        Assert.Contains(diagnostics.Events, e => e.ErrorCode == "redirect_limit_exceeded");
        W1Fix03Support.AssertNoCredentialLeak(diagnostics.Events, outcome);

        static Func<W1BRecordedRequest, W1BResponse> PutRedirect(string location) => req =>
            req.Method == "PUT"
                ? W1BResponse.Redirect(location)
                : W1BResponse.FromJson(200, W1Fix03Support.UnknownJson);
    }

    [Fact]
    public async Task W1Fix03_RejectedRedirect_LeavesSqliteLedgerBatchUnconfirmed_AndWatermarkAbsent()
    {
        var dir = Directory.CreateTempSubdirectory("lw_w1fix03_ledger_");
        var db = Path.Combine(dir.FullName, "state.db");
        try
        {
            using var trap = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, W1Fix03Support.SuccessBody));
            using var fe = new W1BLoopbackDorisServer();
            fe.Handler = req => req.Method == "PUT"
                ? W1BResponse.Redirect($"http://127.0.0.1:{trap.Port}" + StreamLoadPath)
                : W1BResponse.FromJson(200, W1Fix03Support.UnknownJson);
            using var http = W1Fix03Support.Client();
            var diagnostics = new W1BDiagnosticSink();
            using var sink = new DorisStreamLoadSink(http, diagnostics);

            var outcome = await sink.WriteStreamLoadDetailedAsync(
                W1Fix03Support.Sink(fe.BaseUrl),
                W1BTestSupport.Table(),
                W1BTestSupport.Payload,
                "batch_1",
                CompressionKind.None,
                null,
                default);

            Assert.True(outcome.RedirectRejected);
            Assert.True(outcome.IsAmbiguous);
            Assert.Equal(LoadState.Pending, outcome.Receipt.State);
            Assert.False(outcome.CountsVerified);
            Assert.Null(outcome.Receipt.LoadedRows);
            W1Fix03Support.AssertListenerReceivedNothing(trap);

            var store = new SqliteStateStore(db);
            await store.InitializeAsync(default);
            var identity = new PipelineIdentity("w1fix03", "pipeline", "mapping", "target", "demo");
            var dispatched = new TransferBatch("batch_1", "run", SyncMode.Full, "split", 1, "digest", 2,
                null, null, BatchStage.Dispatched);
            await store.RecordBatchAsync(identity, dispatched, default);

            // TransferPipeline.ConfirmAsync keeps a Pending, ambiguous receipt at stage Dispatched:
            // it is NOT Verified, so the ledger still has one open (unconfirmed) batch.
            var observed = dispatched with { Receipt = outcome.Receipt };
            Assert.Equal(BatchStage.Dispatched, observed.Stage);
            await store.RecordBatchAsync(identity, observed, default);

            var stored = Assert.Single(await store.GetOpenBatchesAsync(identity, default));
            Assert.Equal("batch_1", stored.Label);
            Assert.Equal(BatchStage.Dispatched, stored.Stage);
            Assert.NotNull(stored.Receipt);
            Assert.Equal(LoadState.Pending, stored.Receipt!.State);
            Assert.Null(stored.Receipt.LoadedRows);

            Assert.Null(await store.GetCheckpointAsync(identity, default));
            Assert.Null(await store.GetWatermarkAsync("w1fix03", "demo", default));
        }
        finally
        {
            TestDatabase.Release(db);
            try
            {
                dir.Delete(true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}