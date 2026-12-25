using LetheWake.Sink.Doris;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W1 fix 03 (P0-3): redirect authorization must include the normalized effective port.
/// The first test is the verbatim Independent.cs:53-59 probe (P0-3 reproduction).
/// </summary>
public sealed class W1Fix03RedirectPolicyTests
{
    private const string StreamLoadPath = "/api/db/t/_stream_load";

    [Fact]
    public void W1Fix03_PortMustBeTrusted_Repro()
    {
        var fe = new Uri("http://127.0.0.1:8030/api/db/t/_stream_load");
        var hosts = DorisRedirectPolicy.TrustedHosts(["http://127.0.0.1:8030", "http://127.0.0.1:8040"]);
        Assert.True(DorisRedirectPolicy.Evaluate(fe, new UriBuilder(fe) { Port = 8040 }.Uri, hosts,
            new HashSet<string>(), 0).Allowed);
        Assert.False(DorisRedirectPolicy.Evaluate(fe, new UriBuilder(fe) { Port = 9999 }.Uri, hosts,
            new HashSet<string>(), 0).Allowed);
    }

    [Fact]
    public void W1Fix03_TrustedHosts_AreNormalizedEndpointKeys_NotBareHosts()
    {
        var hosts = DorisRedirectPolicy.TrustedHosts(
        [
            "HTTP://127.0.0.1:8030",
            "http://127.0.0.1:8040",
            "http://[::1]:8040",
            "http://[0:0:0:0:0:0:0:1]:8041",
            "https://DORIS.Example",
            "https://doris.example:443",
            "http://doris.example:80",
            "ftp://ignored.example:21",
            "not a uri"
        ]);

        Assert.Equal(6, hosts.Count);
        Assert.Contains("http://127.0.0.1:8030", hosts);
        Assert.Contains("http://127.0.0.1:8040", hosts);
        Assert.Contains("http://[::1]:8040", hosts);
        Assert.Contains("http://[::1]:8041", hosts);
        Assert.Contains("https://doris.example:443", hosts);
        Assert.Contains("http://doris.example:80", hosts);
        Assert.DoesNotContain("127.0.0.1", hosts);
        Assert.DoesNotContain("doris.example", hosts);
    }

    [Fact]
    public void W1Fix03_DefaultPorts_AreNormalizedForTrustAndEvaluation()
    {
        var trusted = DorisRedirectPolicy.TrustedHosts(["http://doris.example", "https://doris.example"]);
        Assert.Equal(2, trusted.Count);
        Assert.Contains("http://doris.example:80", trusted);
        Assert.Contains("https://doris.example:443", trusted);

        var httpFe = new Uri("http://doris.example" + StreamLoadPath);
        Assert.True(DorisRedirectPolicy.Evaluate(httpFe,
            new Uri("http://doris.example:80" + StreamLoadPath), trusted, new HashSet<string>(), 0).Allowed);
        Assert.True(DorisRedirectPolicy.Evaluate(new Uri("https://doris.example" + StreamLoadPath),
            new Uri("https://doris.example:443" + StreamLoadPath), trusted, new HashSet<string>(), 0).Allowed);
        Assert.Equal(DorisRedirectPolicy.UntrustedEndpointErrorCode,
            DorisRedirectPolicy.Evaluate(httpFe, new Uri("http://doris.example:81" + StreamLoadPath), trusted,
                new HashSet<string>(), 0, beEndpointsConfigured: true).ErrorCode);
        Assert.Equal(DorisRedirectPolicy.UntrustedEndpointErrorCode,
            DorisRedirectPolicy.Evaluate(httpFe, new Uri("https://doris.example:444" + StreamLoadPath), trusted,
                new HashSet<string>(), 0, beEndpointsConfigured: true).ErrorCode);
    }

    [Fact]
    public void W1Fix03_Ipv6Hosts_AreCompressedAndBracketed_AndPortIsEnforced()
    {
        var trusted = DorisRedirectPolicy.TrustedHosts(["http://[::1]:8040", "https://[0:0:0:0:0:0:0:1]:8443"]);
        Assert.Equal(2, trusted.Count);
        Assert.Contains("http://[::1]:8040", trusted);
        Assert.Contains("https://[::1]:8443", trusted);

        var fe = new Uri("http://[::1]:8030" + StreamLoadPath);
        Assert.True(DorisRedirectPolicy.Evaluate(fe,
            new Uri("http://[0:0:0:0:0:0:0:1]:8040" + StreamLoadPath), trusted,
            new HashSet<string>(), 0).Allowed);
        Assert.Equal(DorisRedirectPolicy.UntrustedEndpointErrorCode,
            DorisRedirectPolicy.Evaluate(fe, new Uri("http://[::1]:8041" + StreamLoadPath), trusted,
                new HashSet<string>(), 0, beEndpointsConfigured: true).ErrorCode);
    }

    [Fact]
    public void W1Fix03_SchemeIsPartOfTrust_NoImplicitUpgradeToSamePort()
    {
        var fe = new Uri("http://127.0.0.1:8040" + StreamLoadPath);
        var trusted = DorisRedirectPolicy.TrustedHosts(["http://127.0.0.1:8040"]);
        var decision = DorisRedirectPolicy.Evaluate(fe, new Uri("https://127.0.0.1:8040" + StreamLoadPath),
            trusted, new HashSet<string>(), 0, beEndpointsConfigured: true);
        Assert.False(decision.Allowed);
        Assert.Equal(DorisRedirectPolicy.UntrustedEndpointErrorCode, decision.ErrorCode);
        Assert.Null(decision.Target);
    }

    [Fact]
    public void W1Fix03_OnlyFeConfigured_SameHostOtherPort_IsDeniedWithBeHttpEndpointsHint()
    {
        var fe = new Uri("http://127.0.0.1:8030" + StreamLoadPath);
        var trusted = DorisRedirectPolicy.TrustedHosts(["http://127.0.0.1:8030"]);
        var decision = DorisRedirectPolicy.Evaluate(fe, new UriBuilder(fe) { Port = 9999 }.Uri, trusted,
            new HashSet<string>(), 0);

        Assert.False(decision.Allowed);
        Assert.Equal(DorisRedirectPolicy.ConfigureBeHttpEndpointsErrorCode, decision.ErrorCode);
        Assert.Contains("be_http_endpoints", decision.ErrorCode!, StringComparison.OrdinalIgnoreCase);
        Assert.Null(decision.Target);

        var beConfigured = DorisRedirectPolicy.Evaluate(fe, new UriBuilder(fe) { Port = 9999 }.Uri, trusted,
            new HashSet<string>(), 0, beEndpointsConfigured: true);
        Assert.False(beConfigured.Allowed);
        Assert.Equal(DorisRedirectPolicy.UntrustedEndpointErrorCode, beConfigured.ErrorCode);
    }

    [Fact]
    public void W1Fix03_EndpointTrust_StillRejectsUntrustedHostUserInfoDowngradePathQueryFragmentAndScheme()
    {
        var fe = new Uri("http://127.0.0.1:8030" + StreamLoadPath + "?token=keep");
        var trusted = DorisRedirectPolicy.TrustedHosts(
            ["http://127.0.0.1:8030", "http://127.0.0.1:8040", "https://127.0.0.1:8040"]);
        var visited = new HashSet<string>(StringComparer.Ordinal) { DorisRedirectPolicy.Normalize(fe) };

        Assert.True(DorisRedirectPolicy.Evaluate(fe, new Uri("http://127.0.0.1:8040" + StreamLoadPath + "?token=keep"),
            trusted, visited, 0).Allowed);
        Assert.Equal("redirect_untrusted_host", Eval(new Uri("http://127.0.0.2:8040" + StreamLoadPath)).ErrorCode);
        Assert.Equal("redirect_target_mismatch",
            Eval(new Uri("http://127.0.0.1:8040/api/db/t/other/_stream_load?token=keep")).ErrorCode);
        Assert.Equal("redirect_target_mismatch",
            Eval(new Uri("http://127.0.0.1:8040" + StreamLoadPath + "?token=other")).ErrorCode);
        Assert.Equal("redirect_target_mismatch",
            Eval(new Uri("http://127.0.0.1:8040" + StreamLoadPath + "?token=keep&extra=1")).ErrorCode);
        Assert.Equal("redirect_target_mismatch",
            Eval(new Uri("http://127.0.0.1:8040/api/bd/t/_stream_load?token=keep")).ErrorCode);
        Assert.Equal("redirect_userinfo_rejected",
            Eval(new Uri("http://user:pass@127.0.0.1:8040" + StreamLoadPath + "?token=keep")).ErrorCode);
        Assert.Equal("redirect_fragment_rejected",
            Eval(new Uri("http://127.0.0.1:8040" + StreamLoadPath + "?token=keep#frag")).ErrorCode);
        Assert.Equal("redirect_scheme_unsupported",
            Eval(new Uri("ftp://127.0.0.1:8040" + StreamLoadPath + "?token=keep")).ErrorCode);
        Assert.Equal("redirect_missing_location",
            DorisRedirectPolicy.Evaluate(fe, null, trusted, visited, 0).ErrorCode);

        var https = new Uri("https://127.0.0.1:8030" + StreamLoadPath);
        Assert.Equal("redirect_downgrade_rejected", DorisRedirectPolicy.Evaluate(https,
            new Uri("http://127.0.0.1:8040" + StreamLoadPath), new HashSet<string>(trusted),
            new HashSet<string> { DorisRedirectPolicy.Normalize(https) }, 0).ErrorCode);

        DorisRedirectDecision Eval(Uri target) => DorisRedirectPolicy.Evaluate(fe, target, trusted, visited, 0);
    }

    [Fact]
    public void W1Fix03_LoopAndHopLimit_StillFailClosed()
    {
        var fe = new Uri("http://127.0.0.1:8030" + StreamLoadPath);
        var target = new Uri("http://127.0.0.1:8040" + StreamLoadPath);
        var trusted = DorisRedirectPolicy.TrustedHosts(["http://127.0.0.1:8030", "http://127.0.0.1:8040"]);
        var onlyFe = new HashSet<string>(StringComparer.Ordinal) { DorisRedirectPolicy.Normalize(fe) };

        var loopVisited = new HashSet<string>(StringComparer.Ordinal) { DorisRedirectPolicy.Normalize(target) };
        Assert.Equal("redirect_loop_rejected",
            DorisRedirectPolicy.Evaluate(fe, target, trusted, loopVisited, 0).ErrorCode);
        Assert.Equal("redirect_limit_exceeded",
            DorisRedirectPolicy.Evaluate(fe, target, trusted, onlyFe, 3).ErrorCode);
        Assert.Equal("redirect_limit_exceeded",
            DorisRedirectPolicy.Evaluate(fe, target, trusted, onlyFe, 2, maxRedirects: 2).ErrorCode);
        Assert.True(DorisRedirectPolicy.Evaluate(fe, target, trusted, onlyFe, 2).Allowed);
    }

    [Fact]
    public void W1Fix03_LegacyBareHostEntries_OnlyAuthorizeDefaultPorts()
    {
        var fe = new Uri("http://fe.example" + StreamLoadPath);
        var legacy = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "fe.example" };
        Assert.True(DorisRedirectPolicy.Evaluate(fe, new Uri("https://fe.example" + StreamLoadPath), legacy,
            new HashSet<string>(), 0).Allowed);
        Assert.Equal(DorisRedirectPolicy.UntrustedEndpointErrorCode, DorisRedirectPolicy.Evaluate(fe,
            new Uri("http://fe.example:9999" + StreamLoadPath), legacy, new HashSet<string>(), 0,
            beEndpointsConfigured: true).ErrorCode);
    }
}