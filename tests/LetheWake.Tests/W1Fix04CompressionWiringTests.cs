using System.IO.Compression;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Plugins;
using LetheWake.Sink.Doris;
using Xunit;

namespace LetheWake.Tests;

internal static class W1Fix04Harness
{
    public const int ExpectedRows = 2;

    public static DorisSinkConfig Sink(
        string feEndpoint,
        string? beEndpoint = null,
        CompressionKind compression = CompressionKind.Zstd,
        CompressionSelectionMode? mode = null) => new()
    {
        Database = "ods",
        FeHttpEndpoints = feEndpoint,
        BeHttpEndpoints = beEndpoint,
        Username = W1BTestSupport.Username,
        Password = W1BTestSupport.Password,
        MaxRetries = 0,
        HttpTimeoutSeconds = 5,
        Compression = compression,
        CompressionMode = mode
    };

    public static LetheWakeConfig Config(DorisSinkConfig doris) => new()
    {
        ProjectName = "w1fix04",
        Doris = doris
    };

    public static TableSyncConfig Table(string targetTable = "demo") => new()
    {
        Name = "w1fix04_sync",
        TargetTable = targetTable,
        Columns = ["ID", "QTY"]
    };

    public static IProvider Provider(IDorisSink sink) =>
        ConnectorRegistry.Create(Array.Empty<ISourceAdapter>(), sink).Resolve("sink", BuiltInIds.Doris);

    public static W1BFakeSqlExecutor BackendSql(params (string Id, string Version)[] nodes) => new()
    {
        Handler = _ => new DorisSqlQueryResult
        {
            Rows = nodes.Select(node => W1BTestSupport.Row(
                ("BackendId", node.Id), ("Alive", "true"), ("Version", node.Version))).ToArray()
        }
    };

    public static W1BFakeSqlExecutor PermissionDeniedSql() => new()
    {
        Handler = _ => new DorisSqlQueryResult
        {
            Failure = DorisSqlFailureKind.PermissionDenied,
            ErrorCode = "sql_permission_denied",
            MySqlErrorNumber = 1142
        }
    };

    public static W1BFakeSqlExecutor EmptySql() => new();

    public static W1BResponse Success(string label = "batch_1", long rows = ExpectedRows) => W1BResponse.FromJson(200,
        "{\"Label\":\"" + label + "\",\"Status\":\"Success\",\"NumberLoadedRows\":" + rows +
        ",\"NumberFilteredRows\":0,\"NumberTotalRows\":" + rows + "}");

    public static byte[] Decompress(byte[] body, string? compressType)
    {
        if (compressType is null)
        {
            return body;
        }

        using var input = new MemoryStream(body);
        using Stream stream = compressType switch
        {
            "zstd" => new ZstandardStream(input, CompressionMode.Decompress),
            "gz" => new GZipStream(input, CompressionMode.Decompress),
            _ => throw new InvalidOperationException($"unexpected compress_type: {compressType}")
        };
        using var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    }

    public static int RowCount(byte[] decodedBody)
    {
        var text = Encoding.UTF8.GetString(decodedBody);
        return text.Split('\u0002', StringSplitOptions.RemoveEmptyEntries).Length;
    }
}

/// <summary>
/// Reflection access to the internal IBatchTarget seam. The test drives the production
/// RunCompressionResolver -> IBatchTarget.Open -> DorisBatchTarget -> DorisRowEncoder ->
/// DorisStreamLoadSink -> HTTP loopback chain (nothing pre-computed is injected into the target).
/// </summary>
internal static class W1Fix04Target
{
    private static readonly Type BatchTargetInterface = typeof(RunCompressionResolver).Assembly
        .GetType("LetheWake.Core.Plugins.IBatchTarget") ?? throw new InvalidOperationException("IBatchTarget missing");

    private static readonly MethodInfo OpenMethod = BatchTargetInterface.GetMethod("Open",
        BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("IBatchTarget.Open missing");

    public static object Open(LetheWakeConfig config, TableSyncConfig table, IProvider provider,
        CompressionNegotiationResult? negotiated) =>
        Invoke(OpenMethod, null, [config, table, provider, negotiated])
        ?? throw new InvalidOperationException("IBatchTarget.Open returned null");

    public static CompressionKind Effective(object target) =>
        (CompressionKind)target.GetType().GetProperty("EffectiveCompression")!.GetValue(target)!;

    public static async Task<BatchTransportOutcome> EncodeAndSendAsync(object target, params string[][] rows)
    {
        using var encoder = (IBatchEncoder)target.GetType().GetMethod("Encoder")!.Invoke(target, null)!;
        foreach (var row in rows)
        {
            encoder.AppendRow(new RowRecord(row.Cast<object?>().ToArray()));
        }

        var raw = encoder.Detach();
        IEncodedBatch? prepared = null;
        try
        {
            prepared = target.GetType().GetMethod("Prepare")!.Invoke(target, [raw]) as IEncodedBatch;
            var payload = (prepared ?? raw).Memory;
            var batch = new TransferBatch("batch_1", "run-1", SyncMode.Full, "split-1", 0, "digest-1", rows.Length,
                null, null, BatchStage.Dispatched);
            return await ((IEvidenceAwareBatchSink)target).SendWithEvidenceAsync(batch, payload, default);
        }
        finally
        {
            prepared?.Dispose();
            raw.Dispose();
        }
    }

    public static object? Invoke(MethodInfo method, object? instance, object?[] args)
    {
        try
        {
            return method.Invoke(instance, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}

public sealed class W1Fix04CompressionWiringTests
{
    [Fact]
    public async Task W1Fix04_Auto_413_SelectsZstd_ProbesOnce_ActualHeaderAndBodyMatch()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1Fix04Harness.Success());
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = W1Fix04Harness.BackendSql(("1", "4.1.3"));
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var config = W1Fix04Harness.Config(W1Fix04Harness.Sink(server.BaseUrl, mode: CompressionSelectionMode.Auto));
        var table = W1Fix04Harness.Table();
        var provider = W1Fix04Harness.Provider(sink);

        var negotiated = await RunCompressionResolver.ResolveAsync(config, table, provider, default);

        Assert.Equal(CompressionSelectionMode.Auto, negotiated.Mode);
        Assert.Equal(CompressionKind.Zstd, negotiated.Effective);
        Assert.True(negotiated.IsVerified);
        Assert.False(negotiated.Blocked);
        Assert.Equal(CompressionNegotiationCodes.AutoVerified, negotiated.ReasonCode);
        Assert.Single(sql.Statements);
        Assert.Equal("SHOW BACKENDS", sql.Statements[0].Sql);

        var target = W1Fix04Target.Open(config, table, provider, negotiated);
        try
        {
            Assert.Equal(CompressionKind.Zstd, W1Fix04Target.Effective(target));
            var outcome = await W1Fix04Target.EncodeAndSendAsync(target, ["1", "alpha"], ["2", "beta"]);
            Assert.True(outcome.CountsVerified);

            var put = server.Requests.Single(request => request.Method == "PUT");
            Assert.Equal("zstd", put.Header("compress_type"));
            var decoded = W1Fix04Harness.Decompress(put.Body, "zstd");
            Assert.Equal(W1Fix04Harness.ExpectedRows, W1Fix04Harness.RowCount(decoded));
            Assert.Contains("alpha", Encoding.UTF8.GetString(decoded));
            Assert.Single(sql.Statements); // the whole run negotiated exactly once
        }
        finally
        {
            await ((IAsyncDisposable)target).DisposeAsync();
        }
    }

    [Fact]
    public async Task W1Fix04_Auto_408_SelectsGzip_AndGzipBodyDecodesToExpectedRows()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1Fix04Harness.Success());
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = W1Fix04Harness.BackendSql(("1", "4.0.8"));
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var config = W1Fix04Harness.Config(W1Fix04Harness.Sink(server.BaseUrl, mode: CompressionSelectionMode.Auto));
        var table = W1Fix04Harness.Table();
        var provider = W1Fix04Harness.Provider(sink);

        var negotiated = await RunCompressionResolver.ResolveAsync(config, table, provider, default);

        Assert.Equal(CompressionSelectionMode.Auto, negotiated.Mode);
        Assert.Equal(CompressionKind.Gzip, negotiated.Effective);
        Assert.Equal(CompressionNegotiationCodes.AutoVerified, negotiated.ReasonCode);
        Assert.Single(sql.Statements);

        var target = W1Fix04Target.Open(config, table, provider, negotiated);
        try
        {
            Assert.Equal(CompressionKind.Gzip, W1Fix04Target.Effective(target));
            var outcome = await W1Fix04Target.EncodeAndSendAsync(target, ["1", "alpha"], ["2", "beta"]);
            Assert.True(outcome.CountsVerified);

            var put = server.Requests.Single(request => request.Method == "PUT");
            Assert.Equal("gz", put.Header("compress_type"));
            Assert.Equal(W1Fix04Harness.ExpectedRows,
                W1Fix04Harness.RowCount(W1Fix04Harness.Decompress(put.Body, "gz")));
            Assert.DoesNotContain(server.Requests, request => request.Header("compress_type") == "zstd");
            Assert.Single(sql.Statements);
        }
        finally
        {
            await ((IAsyncDisposable)target).DisposeAsync();
        }
    }

    [Fact]
    public async Task W1Fix04_Auto_Mixed408And413_UsesCommonGzip_NeverSendsZstd()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1Fix04Harness.Success());
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = W1Fix04Harness.BackendSql(("1", "4.0.8"), ("2", "4.1.3"));
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var config = W1Fix04Harness.Config(W1Fix04Harness.Sink(server.BaseUrl, mode: CompressionSelectionMode.Auto));
        var table = W1Fix04Harness.Table();
        var provider = W1Fix04Harness.Provider(sink);

        var negotiated = await RunCompressionResolver.ResolveAsync(config, table, provider, default);

        Assert.Equal(CompressionKind.Gzip, negotiated.Effective);
        Assert.Equal(CompressionSelectionMode.Auto, negotiated.Mode);
        Assert.Equal(CompressionNegotiationCodes.AutoVerified, negotiated.ReasonCode);

        var target = W1Fix04Target.Open(config, table, provider, negotiated);
        try
        {
            var outcome = await W1Fix04Target.EncodeAndSendAsync(target, ["1", "alpha"], ["2", "beta"]);
            Assert.True(outcome.CountsVerified);
            var put = server.Requests.Single(request => request.Method == "PUT");
            Assert.Equal("gz", put.Header("compress_type"));
            Assert.Equal(W1Fix04Harness.ExpectedRows,
                W1Fix04Harness.RowCount(W1Fix04Harness.Decompress(put.Body, "gz")));
            Assert.DoesNotContain(server.Requests, request => request.Header("compress_type") == "zstd");
            Assert.Single(sql.Statements);
        }
        finally
        {
            await ((IAsyncDisposable)target).DisposeAsync();
        }
    }

    [Fact]
    public async Task W1Fix04_Auto_UnknownVersion_FallsBackToNone_WithReason_AndSendsNoCompressionHeader()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1Fix04Harness.Success());
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = W1Fix04Harness.BackendSql(("1", "9.9.9-unknown"));
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var config = W1Fix04Harness.Config(W1Fix04Harness.Sink(server.BaseUrl, mode: CompressionSelectionMode.Auto));
        var table = W1Fix04Harness.Table();
        var provider = W1Fix04Harness.Provider(sink);

        var negotiated = await RunCompressionResolver.ResolveAsync(config, table, provider, default);

        AssertAutoFallbackNone(negotiated, CompressionNegotiationCodes.AutoUnverified);
        var target = W1Fix04Target.Open(config, table, provider, negotiated);
        try
        {
            Assert.Equal(CompressionKind.None, W1Fix04Target.Effective(target));
            var outcome = await W1Fix04Target.EncodeAndSendAsync(target, ["1", "alpha"], ["2", "beta"]);
            Assert.True(outcome.CountsVerified);
            var put = server.Requests.Single(request => request.Method == "PUT");
            Assert.Null(put.Header("compress_type"));
            Assert.Equal(W1Fix04Harness.ExpectedRows, W1Fix04Harness.RowCount(put.Body));
            Assert.Contains("alpha", Encoding.UTF8.GetString(put.Body));
            Assert.Single(sql.Statements);
        }
        finally
        {
            await ((IAsyncDisposable)target).DisposeAsync();
        }
    }

    [Fact]
    public async Task W1Fix04_Auto_PermissionDenied_FallsBackToNone_WithDedicatedReason()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1Fix04Harness.Success());
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = W1Fix04Harness.PermissionDeniedSql();
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var config = W1Fix04Harness.Config(W1Fix04Harness.Sink(server.BaseUrl, mode: CompressionSelectionMode.Auto));
        var table = W1Fix04Harness.Table();
        var provider = W1Fix04Harness.Provider(sink);

        var negotiated = await RunCompressionResolver.ResolveAsync(config, table, provider, default);

        AssertAutoFallbackNone(negotiated, CompressionNegotiationCodes.AutoPermissionDenied);
        Assert.Single(sql.Statements);

        var target = W1Fix04Target.Open(config, table, provider, negotiated);
        try
        {
            Assert.Equal(CompressionKind.None, W1Fix04Target.Effective(target));
            var outcome = await W1Fix04Target.EncodeAndSendAsync(target, ["1", "alpha"], ["2", "beta"]);
            Assert.True(outcome.CountsVerified);
            Assert.Null(server.Requests.Single(request => request.Method == "PUT").Header("compress_type"));
            Assert.Single(sql.Statements);
        }
        finally
        {
            await ((IAsyncDisposable)target).DisposeAsync();
        }
    }

    [Fact]
    public async Task W1Fix04_Auto_EmptyBackendRows_FallsBackToNone_WithUnverifiedReason()
    {
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = W1Fix04Harness.EmptySql();
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var config = W1Fix04Harness.Config(W1Fix04Harness.Sink("http://127.0.0.1:1", mode: CompressionSelectionMode.Auto));
        var provider = W1Fix04Harness.Provider(sink);

        var negotiated = await RunCompressionResolver.ResolveAsync(config, W1Fix04Harness.Table(), provider, default);

        AssertAutoFallbackNone(negotiated, CompressionNegotiationCodes.AutoUnverified);
        Assert.Single(sql.Statements);
        Assert.Equal("SHOW BACKENDS", sql.Statements[0].Sql);
    }

    [Fact]
    public async Task W1Fix04_Auto_NoProbeCapabilityLegacySink_KeepsExplicitConfiguredCompression()
    {
        var legacy = new SyncEngineServiceTests.FakeDorisSink();
        var provider = W1Fix04Harness.Provider(legacy);
        var config = W1Fix04Harness.Config(W1Fix04Harness.Sink("http://127.0.0.1:1",
            compression: CompressionKind.Gzip, mode: CompressionSelectionMode.Auto));

        var negotiated = await RunCompressionResolver.ResolveAsync(config, W1Fix04Harness.Table(), provider, default);

        Assert.Equal(CompressionSelectionMode.Explicit, negotiated.Mode);
        Assert.Equal(CompressionKind.Gzip, negotiated.Effective);
        Assert.Equal(CompressionNegotiationCodes.Explicit, negotiated.ReasonCode);
        Assert.False(RunCompressionResolver.IsAutoFallbackNone(negotiated));
    }

    [Fact]
    public async Task W1Fix04_ExplicitZstd_Against408_IsRejectedBeforeAnyHttp()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1Fix04Harness.Success());
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = W1Fix04Harness.BackendSql(("1", "4.0.8"));
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var config = W1Fix04Harness.Config(W1Fix04Harness.Sink(server.BaseUrl,
            compression: CompressionKind.Zstd, mode: CompressionSelectionMode.Explicit));
        var provider = W1Fix04Harness.Provider(sink);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunCompressionResolver.ResolveAsync(config, W1Fix04Harness.Table(), provider, default));

        Assert.StartsWith("compression_explicit_unsupported", ex.Message);
        Assert.Single(sql.Statements);
        Assert.Equal(0, server.RequestCount);
    }

    [Fact]
    public async Task W1Fix04_LegacyNullMode_ExplicitZstd_Against408_IsAlsoRejectedEarly()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1Fix04Harness.Success());
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = W1Fix04Harness.BackendSql(("1", "4.0.8"));
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var config = W1Fix04Harness.Config(W1Fix04Harness.Sink(server.BaseUrl, compression: CompressionKind.Zstd));
        Assert.Null(config.Doris.CompressionMode);
        var provider = W1Fix04Harness.Provider(sink);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunCompressionResolver.ResolveAsync(config, W1Fix04Harness.Table(), provider, default));

        Assert.StartsWith("compression_explicit_unsupported", ex.Message);
        Assert.Equal(0, server.RequestCount);
    }

    [Fact]
    public async Task W1Fix04_ExplicitSupportedValues_ArePreservedUnchanged()
    {
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = W1Fix04Harness.BackendSql(("1", "4.1.3"));
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var provider = W1Fix04Harness.Provider(sink);

        var zstd = W1Fix04Harness.Config(W1Fix04Harness.Sink("http://127.0.0.1:1",
            compression: CompressionKind.Zstd, mode: CompressionSelectionMode.Explicit));
        var zstdResult = await RunCompressionResolver.ResolveAsync(zstd, W1Fix04Harness.Table(), provider, default);
        Assert.Equal(CompressionSelectionMode.Explicit, zstdResult.Mode);
        Assert.Equal(CompressionKind.Zstd, zstdResult.Effective);
        Assert.Equal(CompressionNegotiationCodes.Explicit, zstdResult.ReasonCode);
        Assert.Single(sql.Statements);

        var gzip = W1Fix04Harness.Config(W1Fix04Harness.Sink("http://127.0.0.1:1",
            compression: CompressionKind.Gzip, mode: CompressionSelectionMode.Explicit));
        var gzipResult = await RunCompressionResolver.ResolveAsync(gzip, W1Fix04Harness.Table(), provider, default);
        Assert.Equal(CompressionKind.Gzip, gzipResult.Effective);
        Assert.Equal(CompressionNegotiationCodes.Explicit, gzipResult.ReasonCode);
    }

    [Fact]
    public async Task W1Fix04_ExplicitGzip_Against408_IsAcceptedUnchanged()
    {
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = W1Fix04Harness.BackendSql(("1", "4.0.8"));
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var config = W1Fix04Harness.Config(W1Fix04Harness.Sink("http://127.0.0.1:1",
            compression: CompressionKind.Gzip, mode: CompressionSelectionMode.Explicit));
        var provider = W1Fix04Harness.Provider(sink);

        var negotiated = await RunCompressionResolver.ResolveAsync(config, W1Fix04Harness.Table(), provider, default);

        Assert.Equal(CompressionSelectionMode.Explicit, negotiated.Mode);
        Assert.Equal(CompressionKind.Gzip, negotiated.Effective);
        Assert.Equal(CompressionNegotiationCodes.Explicit, negotiated.ReasonCode);
        Assert.True(CompressionNegotiationRules.CanCompress(negotiated));
    }

    [Fact]
    public async Task W1Fix04_ExplicitUnknownOrPermissionDenied_KeepsExplicitLegacyValue()
    {
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = W1Fix04Harness.PermissionDeniedSql();
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var config = W1Fix04Harness.Config(W1Fix04Harness.Sink("http://127.0.0.1:1",
            compression: CompressionKind.Zstd, mode: CompressionSelectionMode.Explicit));
        var provider = W1Fix04Harness.Provider(sink);

        var negotiated = await RunCompressionResolver.ResolveAsync(config, W1Fix04Harness.Table(), provider, default);

        Assert.Equal(CompressionSelectionMode.Explicit, negotiated.Mode);
        Assert.Equal(CompressionKind.Zstd, negotiated.Effective);
        Assert.Equal(CompressionNegotiationCodes.Explicit, negotiated.ReasonCode);
        Assert.Single(sql.Statements);
    }

    [Fact]
    public async Task W1Fix04_ExplicitNone_NeverProbes()
    {
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = W1Fix04Harness.BackendSql(("1", "4.0.8"));
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var config = W1Fix04Harness.Config(W1Fix04Harness.Sink("http://127.0.0.1:1",
            compression: CompressionKind.None, mode: CompressionSelectionMode.Explicit));
        var provider = W1Fix04Harness.Provider(sink);

        var negotiated = await RunCompressionResolver.ResolveAsync(config, W1Fix04Harness.Table(), provider, default);

        Assert.Equal(CompressionKind.None, negotiated.Effective);
        Assert.Equal(CompressionNegotiationCodes.Explicit, negotiated.ReasonCode);
        Assert.Empty(sql.Statements);
    }

    [Fact]
    public async Task W1Fix04_RecoveryOnly_NeverProbes_AndDoesNotBlock()
    {
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = W1Fix04Harness.PermissionDeniedSql();
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var config = W1Fix04Harness.Config(W1Fix04Harness.Sink("http://127.0.0.1:1",
            compression: CompressionKind.Zstd, mode: CompressionSelectionMode.Auto));

        var negotiated = RunCompressionResolver.RecoveryOnly(config);

        Assert.Equal(CompressionSelectionMode.Explicit, negotiated.Mode);
        Assert.Equal(CompressionKind.Zstd, negotiated.Effective);
        Assert.Equal(CompressionNegotiationCodes.Explicit, negotiated.ReasonCode);
        Assert.Empty(sql.Statements);
        _ = sink;
    }

    [Fact]
    public async Task W1Fix04_RecoveryOnlyResult_OpensAutoTarget_WithoutAnyProbe()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1Fix04Harness.Success());
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = W1Fix04Harness.BackendSql(("1", "4.0.8"));
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var config = W1Fix04Harness.Config(W1Fix04Harness.Sink(server.BaseUrl, mode: CompressionSelectionMode.Auto));
        var table = W1Fix04Harness.Table();
        var provider = W1Fix04Harness.Provider(sink);

        var recovery = RunCompressionResolver.RecoveryOnly(config);
        var target = W1Fix04Target.Open(config, table, provider, recovery);
        try
        {
            Assert.Equal(CompressionKind.Zstd, W1Fix04Target.Effective(target));
            Assert.Empty(sql.Statements);
            Assert.Equal(0, server.RequestCount);
        }
        finally
        {
            await ((IAsyncDisposable)target).DisposeAsync();
        }
    }

    [Fact]
    public async Task W1Fix04_AutoConfig_OpenedWithoutResolvedCompression_FailsClosedBeforeEncoding()
    {
        using var server = new W1BLoopbackDorisServer(_ => W1Fix04Harness.Success());
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = W1Fix04Harness.BackendSql(("1", "4.1.3"));
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var config = W1Fix04Harness.Config(W1Fix04Harness.Sink(server.BaseUrl, mode: CompressionSelectionMode.Auto));
        var provider = W1Fix04Harness.Provider(sink);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            W1Fix04Target.Open(config, W1Fix04Harness.Table(), provider, negotiated: null));

        Assert.Equal("compression_not_negotiated", ex.Message);
        Assert.Equal(0, server.RequestCount);
        Assert.Empty(sql.Statements);
    }

    [Fact]
    public async Task W1Fix04_UnknownTransaction_IsNeverResentWithAnotherCompression()
    {
        using var server = new W1BLoopbackDorisServer(request => request.Method == "PUT"
            ? W1BResponse.FromJson(200, """{"Status":"UNKNOWN","Label":"batch_1"}""")
            : W1BResponse.FromJson(200, """{"code":0,"data":"UNKNOWN"}"""));
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = W1Fix04Harness.BackendSql(("1", "4.1.3"));
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var config = W1Fix04Harness.Config(W1Fix04Harness.Sink(server.BaseUrl, mode: CompressionSelectionMode.Auto));
        var table = W1Fix04Harness.Table();
        var provider = W1Fix04Harness.Provider(sink);

        var negotiated = await RunCompressionResolver.ResolveAsync(config, table, provider, default);
        Assert.Equal(CompressionKind.Zstd, negotiated.Effective);

        var target = W1Fix04Target.Open(config, table, provider, negotiated);
        try
        {
            var outcome = await W1Fix04Target.EncodeAndSendAsync(target, ["1", "alpha"], ["2", "beta"]);
            Assert.Equal(LoadState.Pending, outcome.Receipt.State);
            Assert.True(outcome.IsAmbiguous);
            var puts = server.Requests.Where(request => request.Method == "PUT").ToList();
            Assert.Single(puts);
            Assert.Equal("zstd", puts[0].Header("compress_type"));
            Assert.DoesNotContain(server.Requests, request => request.Header("compress_type") == "gz");
            Assert.Single(sql.Statements); // no new negotiation and no compression-switch retry
        }
        finally
        {
            await ((IAsyncDisposable)target).DisposeAsync();
        }
    }

    [Fact]
    public async Task W1Fix04_307Redirect_ReplaysSameCompressionHeaderAndByteIdenticalBody()
    {
        using var target = new W1BLoopbackDorisServer(_ => W1Fix04Harness.Success());
        using var front = new W1BLoopbackDorisServer(request =>
            W1BResponse.Redirect(target.BaseUrl + request.Target));
        using var http = W1BTestSupport.NoRedirectClient();
        var sql = W1Fix04Harness.BackendSql(("1", "4.1.3"));
        using var sink = new DorisStreamLoadSink(http, null, sql);
        var config = W1Fix04Harness.Config(W1Fix04Harness.Sink(front.BaseUrl, target.BaseUrl,
            mode: CompressionSelectionMode.Auto));
        var table = W1Fix04Harness.Table();
        var provider = W1Fix04Harness.Provider(sink);

        var negotiated = await RunCompressionResolver.ResolveAsync(config, table, provider, default);
        var batchTarget = W1Fix04Target.Open(config, table, provider, negotiated);
        try
        {
            var outcome = await W1Fix04Target.EncodeAndSendAsync(batchTarget, ["1", "alpha"], ["2", "beta"]);
            Assert.True(outcome.CountsVerified);

            var initial = front.Requests.Single(request => request.Method == "PUT");
            var replay = target.Requests.Single(request => request.Method == "PUT");
            Assert.Equal("zstd", initial.Header("compress_type"));
            Assert.Equal("zstd", replay.Header("compress_type"));
            Assert.Equal(initial.Body, replay.Body);
            Assert.Equal(W1Fix04Harness.ExpectedRows,
                W1Fix04Harness.RowCount(W1Fix04Harness.Decompress(replay.Body, "zstd")));
            Assert.Single(sql.Statements);
        }
        finally
        {
            await ((IAsyncDisposable)batchTarget).DisposeAsync();
        }
    }

    private static void AssertAutoFallbackNone(CompressionNegotiationResult result, string blockedReason)
    {
        Assert.Equal(CompressionSelectionMode.Explicit, result.Mode);
        Assert.Equal(CompressionKind.None, result.Effective);
        Assert.True(result.IsVerified);
        Assert.False(result.Blocked);
        Assert.Equal("compression_auto_fallback_none:" + blockedReason, result.ReasonCode);
        Assert.NotNull(result.EvidenceSummary);
        Assert.True(CompressionNegotiationRules.CanCompress(result));
        Assert.True(RunCompressionResolver.IsAutoFallbackNone(result));
    }
}