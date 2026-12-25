using LetheWake.Contracts;
using LetheWake.Core.Plugins;
using LetheWake.Sink.Doris;
using Xunit;

namespace LetheWake.Tests;

public sealed class W1BCompressionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);

    private static readonly CompressionNegotiationRequest AutoRequest = new()
    {
        Mode = CompressionSelectionMode.Auto,
        TargetKey = "target-1",
        ProviderId = "lethewake.doris"
    };

    private static DorisCompressionNodeEvidence Node(
        string code = "be-1", bool alive = true, string version = "4.0.8-sim", bool gzip = true, bool zstd = true,
        bool verified = true) => new(code, alive, version, gzip, zstd, verified);

    private static DorisCompressionEvidence Evidence(DateTimeOffset? observed = null,
        params DorisCompressionNodeEvidence[] nodes) =>
        new("cluster-a", "topo-a", true, nodes, observed ?? Now);

    [Theory]
    [InlineData(CompressionKind.None)]
    [InlineData(CompressionKind.Gzip)]
    [InlineData(CompressionKind.Zstd)]
    public void T01_ExplicitLegacyValue_IsNeverSilentlyChanged(CompressionKind kind)
    {
        var request = new CompressionNegotiationRequest
        {
            Mode = CompressionSelectionMode.Explicit,
            ExplicitCompression = kind
        };
        // Even capability evidence that proves the algorithm unsupported must not rewrite an explicit value.
        var allNone = Evidence(nodes: [Node(gzip: false, zstd: false)]);
        var result = DorisCompressionNegotiation.Decide(request, allNone, Now);

        Assert.Equal(kind, result.Effective);
        Assert.Equal(CompressionSelectionMode.Explicit, result.Mode);
        Assert.True(result.IsVerified);
        Assert.False(result.Blocked);
        Assert.Equal(CompressionNegotiationCodes.Explicit, result.ReasonCode);
        Assert.True(CompressionNegotiationRules.CanCompress(result));
    }

    [Fact]
    public void T01_Auto_AllVerifiedBackendsSupportZstd_IsVerified()
    {
        var result = DorisCompressionNegotiation.Decide(AutoRequest,
            Evidence(nodes: [Node("be-1", version: "4.0.8-sim"), Node("be-2", version: "4.1.3-sim")]), Now);

        Assert.Equal(CompressionSelectionMode.Auto, result.Mode);
        Assert.Equal(CompressionKind.Zstd, result.Effective);
        Assert.True(result.IsVerified);
        Assert.False(result.Blocked);
        Assert.Equal(CompressionNegotiationCodes.AutoVerified, result.ReasonCode);
        Assert.True(CompressionNegotiationRules.CanCompress(result));
        Assert.DoesNotContain("be-1", result.EvidenceSummary);
    }

    [Fact]
    public void T01_Auto_AllBackendsOnlyGzip_SelectsGzip()
    {
        var result = DorisCompressionNegotiation.Decide(AutoRequest,
            Evidence(nodes: [Node(gzip: true, zstd: false), Node(gzip: true, zstd: false)]), Now);

        Assert.Equal(CompressionKind.Gzip, result.Effective);
        Assert.Equal(CompressionNegotiationCodes.AutoVerified, result.ReasonCode);
        Assert.True(CompressionNegotiationRules.CanCompress(result));
    }

    [Fact]
    public void T01_Auto_MixedWithoutCommonAlgorithm_IsBlockedWithNone()
    {
        // One mixed backend and one gzip-only backend share Gzip; a backend without Gzip breaks the intersection.
        var result = DorisCompressionNegotiation.Decide(AutoRequest,
            Evidence(nodes: [Node("be-1", gzip: true, zstd: false), Node("be-2", gzip: false, zstd: true)]), Now);

        Assert.Equal(CompressionKind.None, result.Effective);
        Assert.False(result.IsVerified);
        Assert.True(result.Blocked);
        Assert.Equal(CompressionNegotiationCodes.AutoMixedCapability, result.ReasonCode);
        Assert.False(CompressionNegotiationRules.CanCompress(result));
    }

    [Fact]
    public void T01_Auto_CommonGzipAmongMixedSupport_IsVerifiedGzip()
    {
        var result = DorisCompressionNegotiation.Decide(AutoRequest,
            Evidence(nodes: [Node("be-1", gzip: true, zstd: true), Node("be-2", gzip: true, zstd: false)]), Now);

        Assert.Equal(CompressionKind.Gzip, result.Effective);
        Assert.Equal(CompressionNegotiationCodes.AutoVerified, result.ReasonCode);
    }

    [Fact]
    public void T01_Auto_AllBackendsLackCompression_IsBlockedUnsupported()
    {
        var result = DorisCompressionNegotiation.Decide(AutoRequest,
            Evidence(nodes: [Node(gzip: false, zstd: false), Node(gzip: false, zstd: false)]), Now);

        Assert.True(result.Blocked);
        Assert.False(result.IsVerified);
        Assert.Equal(CompressionKind.None, result.Effective);
        Assert.Equal(CompressionNegotiationCodes.AutoUnsupported, result.ReasonCode);
    }

    [Fact]
    public void T01_Auto_NoEvidence_NoAliveBackend_OrUnverifiedNode_IsBlockedUnverified()
    {
        var noEvidence = DorisCompressionNegotiation.Decide(AutoRequest, null, Now);
        AssertBlocked(noEvidence, CompressionNegotiationCodes.AutoUnverified);

        var noAlive = DorisCompressionNegotiation.Decide(AutoRequest,
            Evidence(nodes: [Node(alive: false)]), Now);
        AssertBlocked(noAlive, CompressionNegotiationCodes.AutoUnverified);

        var unverified = DorisCompressionNegotiation.Decide(AutoRequest,
            Evidence(nodes: [Node("be-1"), Node("be-2", verified: false)]), Now);
        AssertBlocked(unverified, CompressionNegotiationCodes.AutoUnverified);
    }

    [Fact]
    public void T01_Auto_ProbePermissionDenied_IsBlockedWithDedicatedReason()
    {
        var denied = Evidence(nodes: [Node()]) with { ProbePermitted = false };
        var result = DorisCompressionNegotiation.Decide(AutoRequest, denied, Now);

        AssertBlocked(result, CompressionNegotiationCodes.AutoPermissionDenied);
    }

    [Fact]
    public void T01_Auto_StaleClusterOrTopologyMismatch_IsBlockedUnverified()
    {
        var stale = DorisCompressionNegotiation.Decide(AutoRequest,
            Evidence(observed: Now - TimeSpan.FromMinutes(31), nodes: [Node()]), Now);
        AssertBlocked(stale, CompressionNegotiationCodes.AutoUnverified);

        var cluster = DorisCompressionNegotiation.Decide(AutoRequest, Evidence(nodes: [Node()]), Now,
            expectedClusterKey: "other-cluster");
        AssertBlocked(cluster, CompressionNegotiationCodes.AutoUnverified);

        var topology = DorisCompressionNegotiation.Decide(AutoRequest, Evidence(nodes: [Node()]), Now,
            expectedTopologyFingerprint: "other-topology");
        AssertBlocked(topology, CompressionNegotiationCodes.AutoUnverified);
    }

    [Fact]
    public void T01_Auto_DeadBackendIsIgnored_AliveBackendStillNeedsFullSupport()
    {
        var ok = DorisCompressionNegotiation.Decide(AutoRequest,
            Evidence(nodes: [Node("be-1", zstd: true, gzip: true), Node("be-2", alive: false, gzip: false, zstd: false)]),
            Now);
        Assert.Equal(CompressionKind.Zstd, ok.Effective);
        Assert.Equal(CompressionNegotiationCodes.AutoVerified, ok.ReasonCode);
    }

    [Fact]
    public void T01_UnverifiedAuto_NeverPassesTheSingleCompressionGate()
    {
        var blocked = DorisCompressionNegotiation.Decide(AutoRequest,
            Evidence(nodes: [Node(verified: false)]), Now);

        Assert.False(CompressionNegotiationRules.CanCompress(blocked));
        Assert.Throws<InvalidOperationException>(() => DorisCompressionGate.RequireUsable(blocked));
        Assert.False(DorisCompressionGate.TryResolve(blocked, out var effective));
        Assert.Equal(CompressionKind.None, effective);

        // A forged "Auto + verified" result whose reason is not AutoVerified is still rejected by the frozen gate.
        var forged = new CompressionNegotiationResult
        {
            Mode = CompressionSelectionMode.Auto,
            Effective = CompressionKind.Zstd,
            IsVerified = true,
            Blocked = false,
            ReasonCode = CompressionNegotiationCodes.Explicit
        };
        Assert.False(CompressionNegotiationRules.CanCompress(forged));
        Assert.Throws<InvalidOperationException>(() => DorisCompressionGate.RequireUsable(forged));

        // Undefined numeric CompressionKind values (e.g. a future Auto smuggled through JSON) fail closed.
        Assert.Throws<InvalidOperationException>(() => DorisCompressionGate.ResolveExplicit((CompressionKind)3));
        Assert.Throws<InvalidOperationException>(() => DorisCompressionGate.ResolveExplicit((CompressionKind)999));
    }

    [Fact]
    public void T01_Probe_UsesBackendRowsAndFingerprintsTopologyWithoutAddresses()
    {
        var rows = new[]
        {
            W1BTestSupport.Row(("BackendId", "1"), ("Alive", "true"), ("Version", "4.0.8-sim"),
                ("Host", "10.0.0.9")),
            W1BTestSupport.Row(("BackendId", "2"), ("Alive", "true"), ("Version", "4.1.3-sim"),
                ("Host", "10.0.0.10"))
        };
        DorisCompressionNodeSupport Resolve(string? version) => version switch
        {
            "4.0.8-sim" or "4.1.3-sim" => new(true, true, true),
            "gzip-only-sim" => new(true, false, true),
            _ => DorisCompressionProbe.UnknownSupport
        };

        var evidence = DorisCompressionProbe.FromBackendRows("cluster-a", true, Now, rows, Resolve);

        Assert.Equal(new[] { "be-1", "be-2" }, evidence.Nodes.Select(n => n.NodeCode));
        Assert.All(evidence.Nodes, n => Assert.True(n.Verified));
        Assert.DoesNotContain("10.0.0.9", evidence.TopologyFingerprint);
        Assert.Equal(evidence.TopologyFingerprint,
            DorisCompressionProbe.FromBackendRows("cluster-a", true, Now, rows, Resolve).TopologyFingerprint);
        var changed = DorisCompressionProbe.FromBackendRows("cluster-a", true, Now,
            new[] { rows[0], W1BTestSupport.Row(("BackendId", "2"), ("Alive", "true"), ("Version", "4.1.4-sim")) }, Resolve);
        Assert.NotEqual(evidence.TopologyFingerprint, changed.TopologyFingerprint);

        // No support resolver -> every node is unverified evidence; Auto must not guess from the version text.
        var unknown = DorisCompressionProbe.FromBackendRows("cluster-a", true, Now, rows);
        Assert.All(unknown.Nodes, n => Assert.False(n.Verified));
        AssertBlocked(DorisCompressionNegotiation.Decide(AutoRequest, unknown, Now),
            CompressionNegotiationCodes.AutoUnverified);
    }

    [Fact]
    public async Task T01_AdapterNegotiator_ExplicitDoesNotProbe_AndAutoUsesShowBackends()
    {
        var sql = new W1BFakeSqlExecutor
        {
            Handler = _ => new DorisSqlQueryResult
            {
                Rows =
                [
                    W1BTestSupport.Row(("BackendId", "1"), ("Alive", "true"), ("Version", "4.0.8-sim")),
                    W1BTestSupport.Row(("BackendId", "2"), ("Alive", "true"), ("Version", "4.1.3-sim"))
                ]
            }
        };
        var cfg = W1BTestSupport.Sink("http://127.0.0.1:1");
        var negotiator = new DorisCompressionCapabilityNegotiator(cfg, sql,
            version => version is "4.0.8-sim" or "4.1.3-sim"
                ? new DorisCompressionNodeSupport(true, true, true)
                : DorisCompressionProbe.UnknownSupport,
            observedAtUtc: Now, now: Now);

        var explicitResult = await negotiator.NegotiateAsync(new CompressionNegotiationRequest
        {
            Mode = CompressionSelectionMode.Explicit,
            ExplicitCompression = CompressionKind.Gzip
        }, default);
        Assert.Equal(CompressionKind.Gzip, explicitResult.Effective);
        Assert.Empty(sql.Statements); // explicit path makes no probe call

        var autoResult = await negotiator.NegotiateAsync(AutoRequest, default);
        Assert.Equal(CompressionKind.Zstd, autoResult.Effective);
        Assert.Equal(CompressionNegotiationCodes.AutoVerified, autoResult.ReasonCode);
        Assert.True(CompressionNegotiationRules.CanCompress(autoResult));
        var statement = Assert.Single(sql.Statements);
        Assert.Equal("SHOW BACKENDS", statement.Sql);
    }

    [Fact]
    public async Task T01_AdapterNegotiator_PermissionDeniedAndUnknownAreBlocked()
    {
        var denied = new W1BFakeSqlExecutor
        {
            Handler = _ => new DorisSqlQueryResult
            {
                Failure = DorisSqlFailureKind.PermissionDenied,
                ErrorCode = "sql_permission_denied",
                MySqlErrorNumber = 1142
            }
        };
        var cfg = W1BTestSupport.Sink("http://127.0.0.1:1");
        var deniedNegotiator = new DorisCompressionCapabilityNegotiator(cfg, denied, observedAtUtc: Now, now: Now);
        var deniedResult = await deniedNegotiator.NegotiateAsync(AutoRequest, default);
        AssertBlocked(deniedResult, CompressionNegotiationCodes.AutoPermissionDenied);

        var unknownSql = new W1BFakeSqlExecutor
        {
            Handler = _ => new DorisSqlQueryResult
            {
                Rows = [W1BTestSupport.Row(("BackendId", "1"), ("Alive", "true"), ("Version", "9.9.9-unknown"))]
            }
        };
        var unknownNegotiator = new DorisCompressionCapabilityNegotiator(cfg, unknownSql, observedAtUtc: Now, now: Now);
        var unknownResult = await unknownNegotiator.NegotiateAsync(AutoRequest, default);
        AssertBlocked(unknownResult, CompressionNegotiationCodes.AutoUnverified);
        Assert.False(CompressionNegotiationRules.CanCompress(unknownResult));
    }

    [Theory]
    [InlineData(CompressionKind.None, null)]
    [InlineData(CompressionKind.Gzip, "gz")]
    [InlineData(CompressionKind.Zstd, "zstd")]
    public async Task T01_ExplicitCompressionHeader_MatchesConfiguredKind(
        CompressionKind kind, string? expectedHeader)
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200,
            """{"Label":"batch_1","Status":"Success","NumberLoadedRows":2,"NumberFilteredRows":0,"NumberTotalRows":2}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);
        var outcome = await sink.WriteStreamLoadDetailedAsync(
            W1BTestSupport.Sink(server.BaseUrl, compression: kind), W1BTestSupport.Table(),
            W1BTestSupport.Payload, "batch_1", kind, null, default);

        Assert.Equal(LoadState.Visible, outcome.Receipt.State);
        Assert.Equal(expectedHeader, server.Requests.Single().Header("compress_type"));
    }

    [Fact]
    public async Task T01_E1101_RecordsErrorAndNeverAutoSwitchesCompression()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1BResponse.FromJson(200,
            """{"Status":"Fail","ErrorCode":["E-1101"],"Message":"compressed format not supported"}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        var diagnostics = new W1BDiagnosticSink();
        using var sink = new DorisStreamLoadSink(http, diagnostics);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.Zstd, null, default);

        Assert.Equal(LoadState.Failed, outcome.Receipt.State);
        Assert.Equal("E-1101", outcome.ErrorCode);
        Assert.Equal("Fail", outcome.RemoteStateRaw);
        Assert.Equal(1, server.RequestCount);
        var only = server.Requests[0];
        Assert.Equal("zstd", only.Header("compress_type"));
        Assert.Equal(1, server.Requests.Count(r => r.Method == "PUT")); // no fallback PUT with gzip/none
        Assert.Contains(diagnostics.Events, e => e.ErrorCode == "E-1101" &&
            e.ErrorCategory == DiagnosticErrorCategory.RemoteRejected);
    }

    [Fact]
    public async Task T01_UnresolvedTransaction_IsNeverResentWithAnotherCompression()
    {
        using var server = new W1BLoopbackDorisServer(req => req.Method == "PUT"
            ? W1BResponse.FromJson(200, """{"Status":"UNKNOWN","Label":"batch_1"}""")
            : W1BResponse.FromJson(200, """{"code":0,"data":"UNKNOWN"}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        using var sink = new DorisStreamLoadSink(http);

        var outcome = await sink.WriteStreamLoadDetailedAsync(W1BTestSupport.Sink(server.BaseUrl),
            W1BTestSupport.Table(), W1BTestSupport.Payload, "batch_1", CompressionKind.Zstd, null, default);

        Assert.Equal(LoadState.Pending, outcome.Receipt.State);
        Assert.True(outcome.IsAmbiguous);
        var puts = server.Requests.Where(r => r.Method == "PUT").ToList();
        Assert.Single(puts);
        Assert.Equal("zstd", puts[0].Header("compress_type"));
        Assert.DoesNotContain(puts, r => r.Header("compress_type") == "gz");
        Assert.DoesNotContain(puts, r => r.Header("compress_type") is null);
    }

    private static void AssertBlocked(CompressionNegotiationResult result, string reason)
    {
        Assert.Equal(CompressionSelectionMode.Auto, result.Mode);
        Assert.Equal(CompressionKind.None, result.Effective);
        Assert.False(result.IsVerified);
        Assert.True(result.Blocked);
        Assert.Equal(reason, result.ReasonCode);
        Assert.False(CompressionNegotiationRules.CanCompress(result));
    }
}
