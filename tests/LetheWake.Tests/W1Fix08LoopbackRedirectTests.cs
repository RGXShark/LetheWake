using LetheWake.Contracts;
using LetheWake.Sink.Doris;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// 08 independent cross-package counter-proof for P0-3 (03 fix): real DorisStreamLoadSink HTTP
/// path over three distinct dynamic loopback listeners (FE, trusted BE, unauthorized same-host
/// port). The trap must receive zero requests, zero Authorization headers and zero body bytes.
/// </summary>
public sealed class W1Fix08LoopbackRedirectTests
{
    private const string StreamLoadPath = "/api/ods/demo/_stream_load";

    [Fact]
    public async Task W1Fix08_UnlistedSameHostPort_IsRejected_AndTrapReceivesZeroRequestsAuthAndBytes()
    {
        using var trap = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, W1Fix03Support.SuccessBody));
        using var configuredBe = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200, W1Fix03Support.SuccessBody));
        using var fe = new W1BLoopbackDorisServer();
        fe.Handler = req => req.Method == "PUT"
            ? W1BResponse.Redirect($"http://127.0.0.1:{trap.Port}" + StreamLoadPath)
            : W1BResponse.FromJson(200, W1Fix03Support.UnknownJson);
        using var http = W1Fix03Support.Client();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(
            W1Fix03Support.Sink(fe.BaseUrl, configuredBe.BaseUrl),
            W1BTestSupport.Table(),
            W1BTestSupport.Payload,
            "w1fix08_batch_1",
            CompressionKind.Gzip,
            null,
            default);

        Assert.True(outcome.RedirectRejected);
        Assert.Equal(DorisRedirectPolicy.UntrustedEndpointErrorCode, outcome.ErrorCode);
        Assert.True(outcome.IsAmbiguous);
        Assert.False(outcome.CountsVerified);
        Assert.Equal(LoadState.Pending, outcome.Receipt.State);
        Assert.Null(outcome.Receipt.LoadedRows);
        Assert.Equal(307, outcome.HttpStatus);

        // The real unauthorized listener must see nothing: not even a TCP-level HTTP request.
        W1Fix03Support.AssertListenerReceivedNothing(trap);
        Assert.Equal(0, trap.RequestCount);
        Assert.Empty(trap.Requests);
        Assert.Equal(0, trap.Requests.Sum(r => r.Body.Length));
        Assert.Equal(0, trap.Requests.Count(r => r.Header("Authorization") is not null));
        Assert.Equal(0, configuredBe.RequestCount);
        Assert.Equal(1, fe.Requests.Count(r => r.Method == "PUT"));
        Assert.Contains(diagnostics.Events, e => e.ErrorCode == DorisRedirectPolicy.UntrustedEndpointErrorCode);
        W1Fix03Support.AssertNoCredentialLeak(diagnostics.Events, outcome);
    }

    [Fact]
    public async Task W1Fix08_TrustedBe307_ReplaysExactAuthBodyHeadersAndSucceeds()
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
            CompressionKind.Gzip,
            "w1fix08_tp",
            default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.True(outcome.CountsVerified);
        Assert.Null(outcome.ErrorCode);
        Assert.False(outcome.RedirectRejected);
        Assert.Single(fe.Requests);
        Assert.Single(be.Requests);

        var initial = fe.Requests[0];
        var redirected = be.Requests[0];
        Assert.Equal("PUT", initial.Method);
        Assert.Equal("PUT", redirected.Method);
        Assert.Equal(initial.Target, redirected.Target);
        Assert.Equal(W1BTestSupport.Payload, initial.Body);
        Assert.Equal(W1BTestSupport.Payload, redirected.Body);
        Assert.Equal("gz", initial.Header("compress_type"));
        Assert.Equal("gz", redirected.Header("compress_type"));
        Assert.Equal(W1Fix03Support.AuthorizationHeader, redirected.Header("Authorization"));
        Assert.Equal("batch_1", redirected.Header("label"));
        Assert.Equal("w1fix08_tp", redirected.Header("temporary_partitions"));
        W1Fix03Support.AssertNoCredentialLeak(diagnostics.Events, outcome);
    }

    [Fact]
    public void W1Fix08_DefaultPortAndIpv6EndpointKeys_AreExactAndNeverWildcard()
    {
        var hosts = DorisRedirectPolicy.TrustedHosts(
            ["http://example.test", "http://[::1]:8030", "http://[::1]:8040"]);
        var request = new Uri("http://example.test/api/ods/demo/_stream_load");
        var defaultPortTarget = new Uri("http://example.test:80/api/ods/demo/_stream_load");
        var wrongPortTarget = new Uri("http://example.test:8080/api/ods/demo/_stream_load");

        Assert.True(DorisRedirectPolicy.Evaluate(request, defaultPortTarget, hosts, new HashSet<string>(), 0).Allowed);
        Assert.False(DorisRedirectPolicy.Evaluate(request, wrongPortTarget, hosts, new HashSet<string>(), 0).Allowed);

        var v6Request = new Uri("http://[::1]:8030/api/ods/demo/_stream_load");
        var v6Allowed = new Uri("http://[::1]:8040/api/ods/demo/_stream_load");
        var v6Trap = new Uri("http://[::1]:9999/api/ods/demo/_stream_load");
        Assert.True(DorisRedirectPolicy.Evaluate(v6Request, v6Allowed, hosts, new HashSet<string>(), 0).Allowed);
        Assert.False(DorisRedirectPolicy.Evaluate(v6Request, v6Trap, hosts, new HashSet<string>(), 0).Allowed);

        var userInfo = new Uri("http://user:pw@127.0.0.1:8040/api/ods/demo/_stream_load");
        var loopbackHosts = DorisRedirectPolicy.TrustedHosts(["http://127.0.0.1:8030", "http://127.0.0.1:8040"]);
        Assert.False(DorisRedirectPolicy.Evaluate(
            new Uri("http://127.0.0.1:8030/api/ods/demo/_stream_load"), userInfo, loopbackHosts,
            new HashSet<string>(), 0).Allowed);
    }
}