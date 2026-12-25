using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Plugins;
using LetheWake.Core.Planning;
using LetheWake.Sink.Doris;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// Config boundary for the W1 Fix-04 compression wiring: a new explicit CompressionMode field
/// distinguishes Auto from the historical (omitted) explicit default without changing old JSON,
/// the frozen CompressionKind values or the 18 golden mapping hashes.
/// </summary>
public sealed class W1Fix04CompressionConfigBoundaryTests
{
    private static W1IGoldenFixtures.GoldenCase Golden(string id) =>
        W1IGoldenFixtures.Cases.Single(golden => golden.Id == id);

    private static string ConfigPath(string id) => Path.Combine(Path.GetTempPath(), "w1fix04-config", id + ".json");

    [Fact]
    public void W1Fix04_Config_V1_AutoMode_IsParsed_AndKeepsGoldenMappingHash()
    {
        var golden = Golden("v1-default");
        var json = golden.ConfigJson.Replace("\"Compression\": \"Zstd\"",
            "\"Compression\": \"Zstd\", \"CompressionMode\": \"Auto\"");

        var config = ConfigDocument.Parse(json, ConfigPath(golden.Id));

        Assert.Equal(CompressionSelectionMode.Auto, config.Doris.CompressionMode);
        Assert.Equal(CompressionKind.Zstd, config.Doris.Compression);
        Assert.DoesNotContain("CompressionMode", string.Join(',', ConfigDocument.FindUnknownV1Fields(config)));
        var plan = TablePlan.Create(config, config.Tables[0]);
        Assert.Equal(golden.MappingHash, plan.MappingHash);
        Assert.Equal(golden.TargetKey, plan.TargetKey);
        Assert.Equal(golden.SourceKey, plan.SourceKey);
        Assert.Contains("\"CompressionMode\": \"Auto\"", ConfigDocument.Serialize(config));
    }

    [Fact]
    public void W1Fix04_Config_V2_AutoMode_IsParsed_FromDorisOptions_AndKeepsGoldenMappingHash()
    {
        var golden = Golden("v2-default");
        var json = golden.ConfigJson.Replace("\"Compression\": \"Zstd\"",
            "\"Compression\": \"Zstd\", \"CompressionMode\": \"Auto\"");

        var config = ConfigDocument.Parse(json, ConfigPath(golden.Id));

        Assert.Equal(CompressionSelectionMode.Auto, config.Doris.CompressionMode);
        Assert.Equal(CompressionKind.Zstd, config.Doris.Compression);
        Assert.NotNull(config.DocumentV2);
        var plan = TablePlan.Create(config, config.Tables[0]);
        Assert.Equal(golden.MappingHash, plan.MappingHash);
        Assert.Equal(golden.TargetKey, plan.TargetKey);
    }

    [Theory]
    [InlineData("v1-default")]
    [InlineData("v2-default")]
    public void W1Fix04_Config_HistoricalMissingMode_StaysLegacyExplicit_AndJsonIsUnchanged(string id)
    {
        var golden = Golden(id);
        var config = ConfigDocument.Parse(golden.ConfigJson, ConfigPath(id));

        Assert.Null(config.Doris.CompressionMode);
        Assert.Equal(CompressionKind.Zstd, config.Doris.Compression);
        Assert.DoesNotContain("CompressionMode", ConfigDocument.Serialize(config));
        var plan = TablePlan.Create(config, config.Tables[0]);
        Assert.Equal(golden.MappingHash, plan.MappingHash);
    }

    [Fact]
    public void W1Fix04_Config_OmittingCompressionField_DoesNotTurnIntoAuto()
    {
        var node = JsonNode.Parse(Golden("v1-default").ConfigJson)!.AsObject();
        node["Doris"]!.AsObject().Remove("Compression");

        var config = ConfigDocument.Parse(node.ToJsonString(), ConfigPath("v1-omitted"));

        Assert.Null(config.Doris.CompressionMode);
        Assert.Equal(CompressionKind.Zstd, config.Doris.Compression);

        var v2 = JsonNode.Parse(Golden("v2-default").ConfigJson)!.AsObject();
        v2["Connections"]!["doris"]!["Options"]!.AsObject().Remove("Compression");
        var v2Config = ConfigDocument.Parse(v2.ToJsonString(), ConfigPath("v2-omitted"));
        Assert.Null(v2Config.Doris.CompressionMode);
        Assert.Equal(CompressionKind.Zstd, v2Config.Doris.Compression);
    }

    [Theory]
    [InlineData("None", CompressionKind.None)]
    [InlineData("Gzip", CompressionKind.Gzip)]
    [InlineData("Zstd", CompressionKind.Zstd)]
    public void W1Fix04_Config_ExplicitLegacyValues_AreNotSilentlyAuto(string value, CompressionKind expected)
    {
        var json = Golden("v1-default").ConfigJson.Replace("\"Compression\": \"Zstd\"",
            $"\"Compression\": \"{value}\"");
        var config = ConfigDocument.Parse(json, ConfigPath("explicit-" + value));

        Assert.Null(config.Doris.CompressionMode);
        Assert.Equal(expected, config.Doris.Compression);
    }

    [Fact]
    public void W1Fix04_Config_ExplicitMode_IsParsable_AndRetainsConfiguredValue()
    {
        var json = Golden("v1-default").ConfigJson.Replace("\"Compression\": \"Zstd\"",
            "\"Compression\": \"Gzip\", \"CompressionMode\": \"Explicit\"");
        var config = ConfigDocument.Parse(json, ConfigPath("explicit-mode"));

        Assert.Equal(CompressionSelectionMode.Explicit, config.Doris.CompressionMode);
        Assert.Equal(CompressionKind.Gzip, config.Doris.Compression);
    }

    [Theory]
    [InlineData("4.0.8", true, false, true)]
    [InlineData("4.0.8-rc02", true, false, true)]
    [InlineData("4.1.3", true, true, true)]
    [InlineData("4.1.3-build", true, true, true)]
    [InlineData("4.0.7", false, false, false)]
    [InlineData("4.1.2", false, false, false)]
    [InlineData("4.2.0", false, false, false)]
    [InlineData("9.9.9-unknown", false, false, false)]
    [InlineData(null, false, false, false)]
    public void W1Fix04_VersionSupport_IsConservative(string? version, bool gzip, bool zstd, bool verified)
    {
        var support = DorisCompressionVersionSupport.Resolve(version);
        Assert.Equal(gzip, support.Gzip);
        Assert.Equal(zstd, support.Zstd);
        Assert.Equal(verified, support.Verified);
    }

    [Fact]
    public async Task W1Fix04_Negotiator_DefaultResolver_UsesVersionSupport_ForKnownVersions()
    {
        var sql = new W1BFakeSqlExecutor
        {
            Handler = _ => new DorisSqlQueryResult
            {
                Rows = [W1BTestSupport.Row(("BackendId", "1"), ("Alive", "true"), ("Version", "4.0.8"))]
            }
        };
        var cfg = W1BTestSupport.Sink("http://127.0.0.1:1");
        var negotiator = new DorisCompressionCapabilityNegotiator(cfg, sql);
        var request = new CompressionNegotiationRequest
        {
            Mode = CompressionSelectionMode.Auto,
            ProviderId = BuiltInIds.Doris
        };

        var result = await negotiator.NegotiateAsync(request, default);

        Assert.Equal(CompressionKind.Gzip, result.Effective);
        Assert.Equal(CompressionNegotiationCodes.AutoVerified, result.ReasonCode);
        Assert.True(CompressionNegotiationRules.CanCompress(result));
        Assert.Equal("SHOW BACKENDS", Assert.Single(sql.Statements).Sql);
    }
}