using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Host.Cli;
using LetheWake.Host.Web;
using LetheWake.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W3-04 offline workflow tests. All fixtures are synthetic, in-memory sources/targets; no
/// database or network service is required. They are written for the 08 integrator to build/run.
/// </summary>
[Collection("Isolated credential home")]
public sealed class W308PPreflightWorkflowTests
{
    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web);

    // ---------------------------------------------------------------------------------------------
    // First case: missing target blocks active preflight, all dangerous effects are zero, guarded
    // create-target confirmation is separate, and repairing the target lets the same pipeline run.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task W308P_MissingTarget_PreflightBlocksWithZeroEffects_ThenCreateConfirmationIsSeparate_AndPreparedTargetPasses()
    {
        var source = new W308PSource();
        var sink = new W308PSink { State = TargetReadinessState.TableMissing };
        await using var host = await W308PWebHost.StartAsync("w3pb_7q2-missing", W308PTable(), source, sink);
        var table = host.ConfigStore.Current.Tables.Single();
        var plan = TablePlan.Create(host.ConfigStore.Current, table);

        var response = await host.PostAsync("/api/tables/orders/preflight", new { operation = "sync-full" });
        Assert.Equal(HttpStatusCode.OK, response.Status);
        var report = response.Body!.AsObject();
        Assert.Equal("Blocked", report["verdict"]!.GetValue<string>());
        Assert.False(report["canProceed"]!.GetValue<bool>());
        Assert.Equal("target_table_missing", report["primaryCode"]!.GetValue<string>());
        Assert.Equal("sync-full", report["operation"]!.GetValue<string>());
        Assert.Equal("ods_orders", report["targetTable"]!.GetValue<string>());
        Assert.Equal(plan.TargetKey, report["targetKey"]!.GetValue<string>());
        Assert.Equal(host.ConfigStore.Snapshot.Version, report["configVersion"]!.GetValue<string>());
        Assert.Equal(host.Registry.CatalogVersion, report["catalogVersion"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(report["traceId"]!.GetValue<string>()));
        Assert.False(string.IsNullOrWhiteSpace(report["checkedAtUtc"]!.GetValue<string>()));
        Assert.False(string.IsNullOrWhiteSpace(report["primaryReason"]!.GetValue<string>()));
        Assert.False(string.IsNullOrWhiteSpace(report["primaryNextStep"]!.GetValue<string>()));

        var missing = report["checks"]!.AsArray()
            .Single(item => item!["code"]!.GetValue<string>() == "target_table_missing")!.AsObject();
        Assert.Equal("Unsatisfied", missing["status"]!.GetValue<string>());
        Assert.True(missing["blocksOperation"]!.GetValue<bool>());
        Assert.Equal("blocker", missing["group"]!.GetValue<string>());
        Assert.Equal("create-target", missing["jumpTarget"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(missing["reason"]!.GetValue<string>()));
        Assert.False(string.IsNullOrWhiteSpace(missing["nextStep"]!.GetValue<string>()));
        Assert.Contains(report["grouped"]!["blockers"]!.AsArray(),
            item => item!["code"]!.GetValue<string>() == "target_table_missing");
        Assert.Equal(1, report["grouped"]!["blockers"]!.AsArray()
            .Count(item => item!["code"]!.GetValue<string>() == "target_table_missing"));

        var createTarget = report["createTarget"]!.AsObject();
        Assert.True(createTarget["separateConfirmationRequired"]!.GetValue<bool>());
        Assert.True(createTarget["targetMissing"]!.GetValue<bool>());
        Assert.Equal(0, createTarget["ddlStatements"]!.GetValue<int>());
        Assert.Contains("ods_orders", createTarget["hint"]!.GetValue<string>());
        Assert.Contains("DDL", createTarget["hint"]!.GetValue<string>());
        Assert.NotNull(report["compression"]!["intent"]);
        Assert.NotNull(report["compression"]!["mode"]);
        Assert.NotNull(report["compression"]!["effective"]);
        Assert.NotNull(report["compression"]!["verified"]);
        Assert.True(report["compression"]!.AsObject().ContainsKey("degradedReason"));
        Assert.False(report["sourceProbe"]!["hasCapabilityProbe"]!.GetValue<bool>());
        Assert.Equal("not_applicable", report["sourceProbe"]!["mlogSequenceState"]!.GetValue<string>());

        Assert.Equal(0, source.BusinessReads);
        Assert.Equal(0, source.AckCount);
        Assert.Empty(sink.StreamLoads);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Empty(sink.ReplacedPartitions);
        Assert.Equal(0, sink.DdlCalls);
        Assert.True(sink.ProbeCalls > 0);
        Assert.True(source.DescribeCalls > 0);
        Assert.Null(await host.Store.GetWatermarkAsync(host.ProjectName, table.Name, default));

        // A separate create-target preflight is ready to confirm creation; it is not the sync run
        // and the sync-full report above remains blocked until the target actually exists.
        var createPreflight = await host.PostAsync("/api/tables/orders/preflight",
            new { operation = "create-target" });
        Assert.Equal(HttpStatusCode.OK, createPreflight.Status);
        var createReport = createPreflight.Body!.AsObject();
        Assert.Equal("Ready", createReport["verdict"]!.GetValue<string>());
        Assert.True(createReport["canProceed"]!.GetValue<bool>());
        Assert.Equal("target_table_missing_creatable", createReport["primaryCode"]!.GetValue<string>());
        Assert.Contains("create_target", createReport["allowedActions"]!.AsArray()
            .Select(item => item!.GetValue<string>()));
        Assert.True(createReport["createTarget"]!["separateConfirmationRequired"]!.GetValue<bool>());
        Assert.True(createReport["createTarget"]!["targetMissing"]!.GetValue<bool>());
        Assert.Equal(0, source.BusinessReads);
        Assert.Empty(sink.StreamLoads);
        Assert.Equal(0, sink.DdlCalls);
        Assert.Null(await host.Store.GetWatermarkAsync(host.ProjectName, table.Name, default));

        // The operator completes the separate guarded create flow: the target now exists. The same
        // pipeline's read-only preflight passes and the real full run reads, PUTs and advances state.
        sink.State = TargetReadinessState.Ready;
        var repaired = await host.PostAsync("/api/tables/orders/preflight", new { operation = "sync-full" });
        Assert.Equal(HttpStatusCode.OK, repaired.Status);
        var repairedReport = repaired.Body!.AsObject();
        Assert.Equal("Ready", repairedReport["verdict"]!.GetValue<string>());
        Assert.True(repairedReport["canProceed"]!.GetValue<bool>());
        Assert.Equal("target_ready", repairedReport["primaryCode"]!.GetValue<string>());
        Assert.False(repairedReport["createTarget"]!["targetMissing"]!.GetValue<bool>());

        var run = await host.PostAsync("/api/tables/orders/sync-full");
        Assert.Equal(HttpStatusCode.OK, run.Status);
        Assert.True(run.Body!["succeeded"]!.GetValue<bool>(), run.Text);
        Assert.True(source.BusinessReads > 0);
        Assert.True(sink.StreamLoads.Count > 0);
        Assert.NotNull(await host.Store.GetWatermarkAsync(host.ProjectName, table.Name, default));
    }

    // ---------------------------------------------------------------------------------------------
    // Web / direct engine / CLI / scheduled operation must agree for the same frozen facts.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task W308P_WebDirectCliAndScheduledOperationAgree_ForBlockedAndReadyFacts()
    {
        var source = new W308PSource();
        var sink = new W308PSink { State = TargetReadinessState.TableMissing };
        await using var host = await W308PWebHost.StartAsync("w3pb_7q2-consistency", W308PTable(), source, sink);
        var table = host.ConfigStore.Current.Tables.Single();

        var webBlocked = await host.PostAsync("/api/tables/orders/preflight",
            new { operation = "scheduled-sync" });
        Assert.Equal(HttpStatusCode.OK, webBlocked.Status);
        var web = webBlocked.Body!.AsObject();
        var direct = await host.Engine.PreflightAsync(host.ConfigStore.Current, table,
            PreflightOperation.ScheduledSync, default);
        Assert.True(direct.IsBlocked);
        Assert.Equal("target_table_missing", direct.PrimaryBlockerCode);
        Assert.Equal("Blocked", web["verdict"]!.GetValue<string>());
        Assert.False(web["canProceed"]!.GetValue<bool>());
        Assert.Equal(direct.PrimaryBlockerCode, web["primaryCode"]!.GetValue<string>());
        Assert.Equal(direct.AllowedActions.ToArray(), web["allowedActions"]!.AsArray()
            .Select(item => item!.GetValue<string>()).ToArray());

        var blockedCli = await RunW3CliAsync(BuildCliContext(host, W308PCliArgs(host, "scheduled", "--json")));
        Assert.Equal(1, blockedCli.Exit);
        var cli = JsonNode.Parse(blockedCli.Out)!.AsObject();
        Assert.Equal("scheduled-sync", cli["operation"]!.GetValue<string>());
        Assert.Equal("Blocked", cli["verdict"]!.GetValue<string>());
        Assert.False(cli["canProceed"]!.GetValue<bool>());
        Assert.Equal(direct.PrimaryBlockerCode, cli["primaryCode"]!.GetValue<string>());
        Assert.Equal(direct.Checks.Select(check => check.Code).ToArray(), cli["checks"]!.AsArray()
            .Select(item => item!["code"]!.GetValue<string>()).ToArray());
        Assert.NotNull(cli["grouped"]!["blockers"]);
        Assert.NotNull(cli["compression"]!["intent"]);
        Assert.NotNull(cli["compression"]!["mode"]);
        Assert.NotNull(cli["compression"]!["effective"]);
        Assert.NotNull(cli["compression"]!["verified"]);
        Assert.False(string.IsNullOrWhiteSpace(cli["checkedAtUtc"]!.GetValue<string>()));

        sink.State = TargetReadinessState.Ready;
        var webReady = await host.PostAsync("/api/tables/orders/preflight",
            new { operation = "scheduled-sync" });
        Assert.Equal(HttpStatusCode.OK, webReady.Status);
        var ready = webReady.Body!.AsObject();
        var directReady = await host.Engine.PreflightAsync(host.ConfigStore.Current, table,
            PreflightOperation.ScheduledSync, default);
        Assert.False(directReady.IsBlocked);
        Assert.Contains("scheduled_sync", directReady.AllowedActions);
        Assert.Equal("Ready", ready["verdict"]!.GetValue<string>());
        Assert.True(ready["canProceed"]!.GetValue<bool>());
        Assert.Null(directReady.PrimaryBlockerCode);

        var readyCli = await RunW3CliAsync(BuildCliContext(host, W308PCliArgs(host, "scheduled", "--json")));
        Assert.Equal(0, readyCli.Exit);
        var cliReady = JsonNode.Parse(readyCli.Out)!.AsObject();
        Assert.Equal("scheduled-sync", cliReady["operation"]!.GetValue<string>());
        Assert.Equal("Ready", cliReady["verdict"]!.GetValue<string>());
        Assert.True(cliReady["canProceed"]!.GetValue<bool>());
        Assert.Equal(ready["primaryCode"]!.GetValue<string>(), cliReady["primaryCode"]!.GetValue<string>());
    }

    // ---------------------------------------------------------------------------------------------
    // A successful preflight is not an authorisation: revoking target permission after the check
    // still blocks the real execution at its own gate, before any business read or PUT.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task W308P_PreflightThenRevokePermission_RealExecutionStillBlocks()
    {
        var source = new W308PSource();
        var sink = new W308PSink { State = TargetReadinessState.Ready };
        await using var host = await W308PWebHost.StartAsync("w3pb_7q2-revoke", W308PTable(), source, sink);
        var table = host.ConfigStore.Current.Tables.Single();

        var first = await host.PostAsync("/api/tables/orders/preflight", new { operation = "sync-full" });
        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal("Ready", first.Body!["verdict"]!.GetValue<string>());
        Assert.True(first.Body!["canProceed"]!.GetValue<bool>());

        sink.State = TargetReadinessState.PermissionDenied;
        sink.WritePrivilegeVerified = false;
        var run = await host.PostAsync("/api/tables/orders/sync-full");
        Assert.Equal(HttpStatusCode.OK, run.Status);
        Assert.False(run.Body!["succeeded"]!.GetValue<bool>());
        Assert.Equal("target_permission_denied", run.Body!["errorMessage"]!.GetValue<string>());
        Assert.Equal(0, run.Body!["rowsRead"]!.GetValue<long>());
        Assert.Equal(0, run.Body!["rowsLoaded"]!.GetValue<long>());
        Assert.Equal(0, run.Body!["batchesSent"]!.GetValue<int>());
        Assert.Equal(0, source.BusinessReads);
        Assert.Empty(sink.StreamLoads);
        Assert.Empty(sink.RefreshedMvs);
        Assert.Null(await host.Store.GetWatermarkAsync(host.ProjectName, table.Name, default));
    }

    // ---------------------------------------------------------------------------------------------
    // A target structure/capacity change after a clean preflight is caught again inside execution.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task W308P_PreflightThenTargetSchemaChanges_RealExecutionStillBlocks()
    {
        var source = new W308PSource();
        var sink = new W308PSink { State = TargetReadinessState.Ready };
        await using var host = await W308PWebHost.StartAsync("w3pb_7q2-schema", W308PTable(), source, sink);
        var table = host.ConfigStore.Current.Tables.Single();

        var first = await host.PostAsync("/api/tables/orders/preflight", new { operation = "sync-full" });
        Assert.Equal("Ready", first.Body!["verdict"]!.GetValue<string>());
        sink.State = TargetReadinessState.SchemaMismatch;
        var run = await host.PostAsync("/api/tables/orders/sync-full");
        Assert.Equal(HttpStatusCode.OK, run.Status);
        Assert.False(run.Body!["succeeded"]!.GetValue<bool>());
        Assert.Equal("target_column_type_incompatible", run.Body!["errorMessage"]!.GetValue<string>());
        Assert.Equal(0, run.Body!["rowsRead"]!.GetValue<long>());
        Assert.Equal(0, run.Body!["rowsLoaded"]!.GetValue<long>());
        Assert.Equal(0, source.BusinessReads);
        Assert.Empty(sink.StreamLoads);
        Assert.Null(await host.Store.GetWatermarkAsync(host.ProjectName, table.Name, default));
    }

    // ---------------------------------------------------------------------------------------------
    // A configuration change after preflight invalidates the old version with 409 and the real
    // incremental run still blocks on the changed update-time column.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task W308P_PreflightThenConfigChanges_OldVersionConflictsAndRealExecutionBlocks()
    {
        var source = new W308PSource();
        var sink = new W308PSink { State = TargetReadinessState.Ready };
        await using var host = await W308PWebHost.StartAsync("w3pb_7q2-config", W308PTable(), source, sink);
        var table = host.ConfigStore.Current.Tables.Single();
        var oldVersion = host.ConfigStore.Snapshot.Version;

        var first = await host.PostAsync("/api/tables/orders/preflight", new { operation = "sync-inc" });
        Assert.Equal("Ready", first.Body!["verdict"]!.GetValue<string>());
        Assert.True(first.Body!["canProceed"]!.GetValue<bool>());

        var changed = table with { UpdateTimeColumn = "NO_SUCH_TIME_COLUMN" };
        var put = await host.SendAsync(HttpMethod.Put, "/api/tables/orders", changed);
        Assert.Equal(HttpStatusCode.OK, put.Status);
        var newVersion = host.ConfigStore.Snapshot.Version;
        Assert.NotEqual(oldVersion, newVersion);

        var stale = await host.PostAsync("/api/tables/orders/preflight",
            new { operation = "sync-inc", configVersion = oldVersion });
        Assert.Equal(HttpStatusCode.Conflict, stale.Status);
        Assert.Equal("config_version_conflict", stale.Body!["error"]!.GetValue<string>());
        Assert.Equal("config_version_conflict", stale.Body!["code"]!.GetValue<string>());
        Assert.Equal(oldVersion, stale.Body!["requestedConfigVersion"]!.GetValue<string>());
        Assert.Equal(newVersion, stale.Body!["configVersion"]!.GetValue<string>());

        var after = await host.PostAsync("/api/tables/orders/preflight", new { operation = "sync-inc" });
        Assert.Equal(HttpStatusCode.OK, after.Status);
        Assert.Equal("Blocked", after.Body!["verdict"]!.GetValue<string>());
        Assert.False(after.Body!["canProceed"]!.GetValue<bool>());
        Assert.Equal("update_column_missing", after.Body!["primaryCode"]!.GetValue<string>());
        Assert.Contains(after.Body!["checks"]!.AsArray(),
            item => item!["code"]!.GetValue<string>() == "update_column_missing" &&
                    item["blocksOperation"]!.GetValue<bool>());
        Assert.Contains(after.Body!["grouped"]!["blockers"]!.AsArray(),
            item => item!["code"]!.GetValue<string>() == "update_column_missing");

        var batchAfter = await host.PostAsync("/api/preflight", new { operation = "sync-inc" });
        Assert.Equal(HttpStatusCode.OK, batchAfter.Status);
        Assert.Equal("Blocked", batchAfter.Body!["verdict"]!.GetValue<string>());
        Assert.False(batchAfter.Body!["canProceed"]!.GetValue<bool>());
        var batchTable = batchAfter.Body!["results"]![0]!.AsObject();
        Assert.Equal("update_column_missing", batchTable["primaryCode"]!.GetValue<string>());

        var cliBlocked = await RunW3CliAsync(BuildCliContext(host, W308PCliArgs(host, "inc", "--json")));
        Assert.Equal(1, cliBlocked.Exit);
        var cli = JsonNode.Parse(cliBlocked.Out)!.AsObject();
        Assert.Equal("Blocked", cli["verdict"]!.GetValue<string>());
        Assert.False(cli["canProceed"]!.GetValue<bool>());
        Assert.Equal("update_column_missing", cli["primaryCode"]!.GetValue<string>());
        Assert.Contains(cli["checks"]!.AsArray(),
            item => item!["code"]!.GetValue<string>() == "update_column_missing" &&
                    item["blocksOperation"]!.GetValue<bool>());
        Assert.Contains(cli["grouped"]!["blockers"]!.AsArray(),
            item => item!["code"]!.GetValue<string>() == "update_column_missing");

        var run = await host.PostAsync("/api/tables/orders/sync-inc");
        Assert.Equal(HttpStatusCode.OK, run.Status);
        Assert.False(run.Body!["succeeded"]!.GetValue<bool>());
        Assert.Equal("update_column_missing", run.Body!["errorMessage"]!.GetValue<string>());
        Assert.Equal(0, run.Body!["rowsRead"]!.GetValue<long>());
        Assert.Equal(0, run.Body!["rowsLoaded"]!.GetValue<long>());
        Assert.Equal(0, source.BusinessReads);
        Assert.Empty(sink.StreamLoads);
        Assert.Null(await host.Store.GetWatermarkAsync(host.ProjectName, table.Name, default));
    }

    // ---------------------------------------------------------------------------------------------
    // Oracle MLOG: a real probe that returns Unknown is not the same as a legacy adapter with no
    // capability-probe interface. Both remain blocked, but the evidence and UI state differ.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task W308P_MlogProbeReturnedUnknown_IsDistinctFromLegacyAdapterWithoutProbe()
    {
        var legacySource = new W308PSource();
        var legacySink = new W308PSink { State = TargetReadinessState.Ready };
        await using var legacyHost = await W308PWebHost.StartAsync("w3pb_7q2-mlog-legacy",
            W308PMlogTable(), legacySource, legacySink);
        var legacy = await legacyHost.PostAsync("/api/tables/mlog_orders/preflight",
            new { operation = "sync-inc" });
        Assert.Equal(HttpStatusCode.OK, legacy.Status);
        var legacyReport = legacy.Body!.AsObject();
        Assert.Equal("Blocked", legacyReport["verdict"]!.GetValue<string>());
        Assert.False(legacyReport["sourceProbe"]!["hasCapabilityProbe"]!.GetValue<bool>());
        Assert.Equal("probe_not_supported",
            legacyReport["sourceProbe"]!["mlogSequenceState"]!.GetValue<string>());
        Assert.Contains(legacyReport["checks"]!.AsArray(),
            item => item!["code"]!.GetValue<string>() == "source_capability_unobserved" &&
                    item["status"]!.GetValue<string>() == "Unknown");

        var probeSource = new W308PProbeSource();
        var probeSink = new W308PSink { State = TargetReadinessState.Ready };
        await using var probeHost = await W308PWebHost.StartAsync("w3pb_7q2-mlog-probe",
            W308PMlogTable(), probeSource, probeSink);
        var probed = await probeHost.PostAsync("/api/tables/mlog_orders/preflight",
            new { operation = "sync-inc" });
        Assert.Equal(HttpStatusCode.OK, probed.Status);
        var probeReport = probed.Body!.AsObject();
        Assert.Equal("Blocked", probeReport["verdict"]!.GetValue<string>());
        Assert.True(probeReport["sourceProbe"]!["hasCapabilityProbe"]!.GetValue<bool>());
        Assert.Equal("probe_returned_unknown",
            probeReport["sourceProbe"]!["mlogSequenceState"]!.GetValue<string>());
        Assert.True(probeSource.CapabilityProbeCalls > 0);
        Assert.Contains(probeReport["checks"]!.AsArray(),
            item => item!["code"]!.GetValue<string>() == "source_capability_unobserved" &&
                    item["status"]!.GetValue<string>() == "Unknown");
        Assert.NotEqual(
            legacyReport["sourceProbe"]!["mlogSequenceState"]!.GetValue<string>(),
            probeReport["sourceProbe"]!["mlogSequenceState"]!.GetValue<string>());
        Assert.Equal(0, legacySource.BusinessReads);
        Assert.Equal(0, probeSource.BusinessReads);
        Assert.Empty(legacySink.StreamLoads);
        Assert.Empty(probeSink.StreamLoads);
    }

    // ---------------------------------------------------------------------------------------------
    // Compression intent vs actual decision: Auto with unverified capability falls back to None
    // with the original reason; Auto with positive evidence uses the verified negotiated algorithm.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task W308P_CompressionIntentVsActualDecision_ShowsAutoFallbackAndVerifiedNegotiation()
    {
        var source = new W308PSource();
        var sink = new W308PSink { State = TargetReadinessState.Ready, CompressionEvidence = null };
        var doris = W308PDoris(CompressionKind.Zstd, CompressionSelectionMode.Auto);
        await using var host = await W308PWebHost.StartAsync("w3pb_7q2-compression",
            W308PTable(), source, sink, doris: doris);

        var fallback = await host.PostAsync("/api/tables/orders/preflight", new { operation = "sync-full" });
        Assert.Equal(HttpStatusCode.OK, fallback.Status);
        Assert.Equal("Ready", fallback.Body!["verdict"]!.GetValue<string>());
        Assert.True(fallback.Body!["canProceed"]!.GetValue<bool>());
        var compression = fallback.Body!["compression"]!.AsObject();
        Assert.Equal("Auto", compression["intent"]!.GetValue<string>());
        Assert.Equal("Zstd", compression["configured"]!.GetValue<string>());
        Assert.Equal("Explicit", compression["mode"]!.GetValue<string>());
        Assert.Equal("None", compression["effective"]!.GetValue<string>());
        Assert.True(compression["degraded"]!.GetValue<bool>());
        Assert.Contains("compression_auto_fallback_none", compression["degradedReason"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(compression["degradedReasonText"]!.GetValue<string>()));
        Assert.True(compression["verified"]!.GetValue<bool>());
        Assert.False(compression["autoVerified"]!.GetValue<bool>());
        Assert.True(compression["probeSupported"]!.GetValue<bool>());
        Assert.True(sink.CompressionProbeCalls > 0);
        Assert.Equal(0, source.BusinessReads);
        Assert.Empty(sink.StreamLoads);

        sink.CompressionEvidence = W308PSink.Evidence(zstd: true, gzip: true, verified: true);
        var verified = await host.PostAsync("/api/tables/orders/preflight", new { operation = "sync-full" });
        Assert.Equal(HttpStatusCode.OK, verified.Status);
        var verifiedCompression = verified.Body!["compression"]!.AsObject();
        Assert.Equal("Auto", verifiedCompression["intent"]!.GetValue<string>());
        Assert.Equal("Auto", verifiedCompression["mode"]!.GetValue<string>());
        Assert.Equal("Zstd", verifiedCompression["effective"]!.GetValue<string>());
        Assert.False(verifiedCompression["degraded"]!.GetValue<bool>());
        Assert.True(verifiedCompression["verified"]!.GetValue<bool>());
        Assert.True(verifiedCompression["autoVerified"]!.GetValue<bool>());
    }

    [Fact]
    public async Task W308P_ExplicitCompressionUnsupportedByTarget_AddsBlockingPreflightCheckWithoutWrites()
    {
        var source = new W308PSource();
        var sink = new W308PSink
        {
            State = TargetReadinessState.Ready,
            CompressionEvidence = W308PSink.Evidence(zstd: false, gzip: true, verified: true)
        };
        var doris = W308PDoris(CompressionKind.Zstd, CompressionSelectionMode.Explicit);
        await using var host = await W308PWebHost.StartAsync("w3pb_7q2-explicit-compression",
            W308PTable(), source, sink, doris: doris);

        var response = await host.PostAsync("/api/tables/orders/preflight", new { operation = "sync-full" });
        Assert.Equal(HttpStatusCode.OK, response.Status);
        var report = response.Body!.AsObject();
        Assert.Equal("Blocked", report["verdict"]!.GetValue<string>());
        Assert.False(report["canProceed"]!.GetValue<bool>());
        Assert.Equal("compression_explicit_unsupported", report["primaryCode"]!.GetValue<string>());
        var check = report["checks"]!.AsArray()
            .Single(item => item!["code"]!.GetValue<string>() == "compression_explicit_unsupported")!.AsObject();
        Assert.True(check["blocksOperation"]!.GetValue<bool>());
        Assert.Equal("compression", check["category"]!.GetValue<string>());
        Assert.Equal("Unsatisfied", check["status"]!.GetValue<string>());
        Assert.Equal("connection", check["jumpTarget"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(check["reason"]!.GetValue<string>()));
        Assert.False(string.IsNullOrWhiteSpace(check["nextStep"]!.GetValue<string>()));

        var compression = report["compression"]!.AsObject();
        Assert.Equal("Explicit", compression["intent"]!.GetValue<string>());
        Assert.Null(compression["effective"]);
        Assert.True(compression["degraded"]!.GetValue<bool>());
        Assert.False(compression["verified"]!.GetValue<bool>());
        Assert.Equal("compression_explicit_unsupported", compression["degradedReason"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(compression["degradedReasonText"]!.GetValue<string>()));
        Assert.Equal(0, source.BusinessReads);
        Assert.Empty(sink.StreamLoads);
        Assert.Equal(0, sink.DdlCalls);
        Assert.Null(await host.Store.GetWatermarkAsync(host.ProjectName, "orders", default));
    }

    // ---------------------------------------------------------------------------------------------
    // Stale config/catalog versions are explicit 409 conflicts before any engine probe runs.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task W308P_StaleConfigAndCatalogVersions_Return409BeforeEngineRuns()
    {
        var source = new W308PSource();
        var sink = new W308PSink { State = TargetReadinessState.Ready };
        await using var host = await W308PWebHost.StartAsync("w3pb_7q2-versions", W308PTable(), source, sink);
        var before = source.DescribeCalls;

        var staleConfig = await host.PostAsync("/api/tables/orders/preflight",
            new { operation = "sync-full", configVersion = "stale-config-version" });
        Assert.Equal(HttpStatusCode.Conflict, staleConfig.Status);
        Assert.Equal("config_version_conflict", staleConfig.Body!["error"]!.GetValue<string>());
        Assert.Equal("config_version_conflict", staleConfig.Body!["code"]!.GetValue<string>());
        Assert.Equal("w3.preflight.conflict.config", staleConfig.Body!["messageKey"]!.GetValue<string>());
        Assert.Equal(host.ConfigStore.Snapshot.Version, staleConfig.Body!["configVersion"]!.GetValue<string>());
        Assert.Equal("stale-config-version", staleConfig.Body!["requestedConfigVersion"]!.GetValue<string>());
        Assert.Equal(before, source.DescribeCalls);

        var staleCatalog = await host.PostAsync("/api/tables/orders/preflight",
            new { operation = "sync-full", catalogVersion = "stale-catalog-version" });
        Assert.Equal(HttpStatusCode.Conflict, staleCatalog.Status);
        Assert.Equal("catalog_version_conflict", staleCatalog.Body!["error"]!.GetValue<string>());
        Assert.Equal("catalog_version_conflict", staleCatalog.Body!["code"]!.GetValue<string>());
        Assert.Equal("w3.preflight.conflict.catalog", staleCatalog.Body!["messageKey"]!.GetValue<string>());
        Assert.Equal(host.Registry.CatalogVersion, staleCatalog.Body!["catalogVersion"]!.GetValue<string>());
        Assert.Equal("stale-catalog-version", staleCatalog.Body!["requestedCatalogVersion"]!.GetValue<string>());
        Assert.Equal(before, source.DescribeCalls);

        var batchStale = await host.PostAsync("/api/preflight",
            new { operation = "sync-full", configVersion = "stale-config-version" });
        Assert.Equal(HttpStatusCode.Conflict, batchStale.Status);
        Assert.Equal("config_version_conflict", batchStale.Body!["error"]!.GetValue<string>());
        Assert.Equal(before, source.DescribeCalls);

        var invalid = await host.PostAsync("/api/tables/orders/preflight",
            new { operation = "not-a-preflight-operation" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.Status);
        Assert.Equal("invalid_preflight_operation", invalid.Body!["error"]!.GetValue<string>());
        Assert.Equal(before, source.DescribeCalls);

        var valid = await host.PostAsync("/api/tables/orders/preflight",
            new
            {
                operation = "sync-full",
                configVersion = host.ConfigStore.Snapshot.Version,
                catalogVersion = host.Registry.CatalogVersion
            });
        Assert.Equal(HttpStatusCode.OK, valid.Status);
        Assert.Equal("Ready", valid.Body!["verdict"]!.GetValue<string>());
    }

    [Fact]
    public async Task W308P_BatchPreflightSummarizesAllOrSelectedTables()
    {
        var source = new W308PSource();
        var sink = new W308PSink { State = TargetReadinessState.Ready };
        var second = W308PTable(name: "customers", target: "ods_customers");
        await using var host = await W308PWebHost.StartAsync("w3pb_7q2-batch", W308PTable(), source, sink,
            extraTables: [second]);

        var all = await host.PostAsync("/api/preflight", new { operation = "sync-full" });
        Assert.Equal(HttpStatusCode.OK, all.Status);
        var batch = all.Body!.AsObject();
        Assert.Equal("Ready", batch["verdict"]!.GetValue<string>());
        Assert.True(batch["canProceed"]!.GetValue<bool>());
        Assert.Equal(2, batch["results"]!.AsArray().Count);
        Assert.Equal(2, batch["counts"]!["total"]!.GetValue<int>());
        Assert.Equal(2, batch["counts"]!["ready"]!.GetValue<int>());

        var selected = await host.PostAsync("/api/preflight",
            new { operation = "sync-full", tables = new[] { "customers" } });
        Assert.Equal(HttpStatusCode.OK, selected.Status);
        var one = selected.Body!.AsObject();
        Assert.Single(one["results"]!.AsArray());
        Assert.Equal("customers", one["results"]![0]!["tableName"]!.GetValue<string>());

        var missing = await host.PostAsync("/api/preflight",
            new { operation = "sync-full", tables = new[] { "does_not_exist" } });
        Assert.Equal(HttpStatusCode.NotFound, missing.Status);
        Assert.Equal("table_not_found", missing.Body!["error"]!.GetValue<string>());
    }

    // ---------------------------------------------------------------------------------------------
    // A non-SyncEngineService ISyncEngineService double that exposes the same public PreflightAsync
    // method is used by the host rather than a fabricated host-side gate.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task W308P_WebHost_InvokesPreflightAsyncOnNonSyncEngineServiceDouble()
    {
        var source = new W308PSource();
        var sink = new W308PSink { State = TargetReadinessState.TableMissing };
        W308PForwardingEngine? forwarder = null;
        await using var host = await W308PWebHost.StartAsync("w3pb_7q2-forwarder", W308PTable(), source, sink,
            webEngineFactory: inner => forwarder = new W308PForwardingEngine(inner));
        Assert.NotNull(forwarder);

        var response = await host.PostAsync("/api/tables/orders/preflight", new { operation = "sync-full" });
        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.Equal("Blocked", response.Body!["verdict"]!.GetValue<string>());
        Assert.Equal("target_table_missing", response.Body!["primaryCode"]!.GetValue<string>());
        Assert.Equal(1, forwarder!.PreflightCalls);
    }

    // ---------------------------------------------------------------------------------------------
    // CLI exit codes and structured JSON / text channels.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task W308P_Cli_Returns0Ready1Blocked2InvalidAnd130Cancelled_WithStructuredJson()
    {
        var source = new W308PSource();
        var sink = new W308PSink { State = TargetReadinessState.Ready };
        await using var host = await W308PWebHost.StartAsync("w3pb_7q2-cli", W308PTable(), source, sink);

        var json = await RunW3CliAsync(BuildCliContext(host, W308PCliArgs(host, "full", "--json")));
        Assert.Equal(0, json.Exit);
        Assert.True(string.IsNullOrWhiteSpace(json.Err));
        var report = JsonNode.Parse(json.Out)!.AsObject();
        Assert.Equal("sync-full", report["operation"]!.GetValue<string>());
        Assert.Equal("Ready", report["verdict"]!.GetValue<string>());
        Assert.True(report["canProceed"]!.GetValue<bool>());
        Assert.False(string.IsNullOrWhiteSpace(report["primaryCode"]!.GetValue<string>()));
        Assert.True(report["checks"] is JsonArray);
        Assert.NotNull(report["grouped"]!["blockers"]);
        Assert.NotNull(report["grouped"]!["warnings"]);
        Assert.NotNull(report["grouped"]!["ready"]);
        Assert.NotNull(report["grouped"]!["unknown"]);
        Assert.NotNull(report["compression"]!["intent"]);
        Assert.False(string.IsNullOrWhiteSpace(report["checkedAtUtc"]!.GetValue<string>()));

        var invalidOpArgs = W308PCliArgs(host, "bogus", "--json");
        var invalidOp = await RunW3CliAsync(BuildCliContext(host, invalidOpArgs));
        Assert.Equal(2, invalidOp.Exit);
        Assert.Contains("invalid", invalidOp.Err, StringComparison.OrdinalIgnoreCase);
        Assert.True(string.IsNullOrWhiteSpace(invalidOp.Out));

        var invalidTable = await RunW3CliAsync(BuildCliContext(host,
            ["preflight", "--config", host.ConfigPath, "--table", "not_a_table", "--json"],
            targets: [], tableFilter: "not_a_table"));
        Assert.Equal(2, invalidTable.Exit);
        Assert.False(string.IsNullOrWhiteSpace(invalidTable.Err));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = await RunW3CliAsync(BuildCliContext(host,
            W308PCliArgs(host, "full", "--json"), cancellationToken: cts.Token));
        Assert.Equal(130, cancelled.Exit);
        Assert.False(string.IsNullOrWhiteSpace(cancelled.Err));

        var text = await RunW3CliAsync(BuildCliContext(host, W308PCliArgs(host, "full")));
        Assert.Equal(0, text.Exit);
        Assert.False(string.IsNullOrWhiteSpace(text.Out));
        Assert.Contains("Ready", text.Out, StringComparison.OrdinalIgnoreCase);

        sink.State = TargetReadinessState.TableMissing;
        var blockedText = await RunW3CliAsync(BuildCliContext(host, W308PCliArgs(host, "full")));
        Assert.Equal(1, blockedText.Exit);
        Assert.Contains("Blocked", blockedText.Out, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("target_table_missing", blockedText.Out);
    }

    // ---------------------------------------------------------------------------------------------
    // Web asset/locale smoke checks.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void W308P_PreflightModuleExportsAndBilingualKeysArePresent()
    {
        var root = FindWebRoot();
        var js = File.ReadAllText(Path.Combine(root, "preflight.js"));
        var css = File.ReadAllText(Path.Combine(root, "preflight.css"));
        Assert.Contains("export function openPreflightDrawer", js);
        Assert.Contains("export function renderPreflightPanel", js);
        Assert.Contains("export function invalidatePreflight", js);
        Assert.Contains("requestToken", js);
        Assert.Contains("projectName", js);
        Assert.Contains(".preflight-panel", css);
        Assert.Contains("var(--", css);

        var zh = Messages.GetCatalog(AppLanguage.ZhCn);
        var en = Messages.GetCatalog(AppLanguage.EnUs);
        var keys = zh.Keys.Where(key => key.StartsWith("w3.preflight.", StringComparison.Ordinal) ||
            key.StartsWith("cli.preflight.", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(keys);
        foreach (var key in keys)
        {
            Assert.True(en.ContainsKey(key), $"Missing en-US key '{key}'");
            Assert.False(string.IsNullOrWhiteSpace(zh[key]), $"Empty zh-CN value for '{key}'");
            Assert.False(string.IsNullOrWhiteSpace(en[key]), $"Empty en-US value for '{key}'");
        }

        Assert.Contains("w3.preflight.compression.degradedReason", zh.Keys);
        Assert.Contains("w3.preflight.sourceProbe.mlogState", en.Keys);
        Assert.Contains("cli.preflight.invalidOp", en.Keys);
    }

    // ---------------------------------------------------------------------------------------------
    // Harness helpers and synthetic doubles.
    // ---------------------------------------------------------------------------------------------

    private static string[] W308PCliArgs(W308PWebHost host, string operation, params string[] extra) =>
    [
        "preflight", "--config", host.ConfigPath, "--table", "orders",
        "--op", operation, .. extra
    ];

    private static CliCommandContext BuildCliContext(
        W308PWebHost host,
        string[] args,
        IReadOnlyList<TableSyncConfig>? targets = null,
        string? tableFilter = "orders",
        CancellationToken cancellationToken = default)
    {
        var config = host.ConfigStore.Current;
        return new CliCommandContext(
            args,
            "preflight",
            host.ConfigPath,
            AppLanguage.EnUs,
            host.ConfigStore.Snapshot,
            config,
            host.Registry,
            host.Engine,
            host.Store,
            targets ?? config.Tables,
            tableFilter,
            new RollingFileLogger(config.Logging),
            cancellationToken,
            null);
    }

    private static async Task<(int Exit, string Out, string Err)> RunW3CliAsync(CliCommandContext context)
    {
        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            var task = LetheWake.Host.Cli.Program.DispatchW3(context);
            Assert.NotNull(task);
            var exit = await task!;
            return (exit, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    private static DorisSinkConfig W308PDoris(CompressionKind compression, CompressionSelectionMode? mode) => new()
    {
        FeHttpEndpoints = "http://127.0.0.1:1",
        QueryHost = "127.0.0.1",
        QueryPort = 9030,
        Database = "ods",
        Username = "synthetic",
        Password = "synthetic",
        Compression = compression,
        CompressionMode = mode,
        MaxRetries = 0,
        HttpTimeoutSeconds = 5
    };

    private static TableSyncConfig W308PTable(
        string name = "orders",
        string target = "ods_orders",
        IncrementalStrategy strategy = IncrementalStrategy.UpdateTime)
    {
        var mlog = strategy == IncrementalStrategy.OracleMlog;
        return new TableSyncConfig
        {
            Name = name,
            PipelineId = name,
            Initialization = InitializationMode.RequireFull,
            SourceName = "mes_oracle",
            SourceTable = "ORDERS",
            TargetTable = target,
            Columns = ["ORDER_ID", "QTY", "UPDATE_TIME"],
            PrimaryKeys = ["ORDER_ID"],
            UpdateTimeColumn = "UPDATE_TIME",
            IncrementalStrategy = strategy,
            OracleMlogTable = mlog ? "MLOG$_ORDERS" : null,
            DedicatedOracleMlog = mlog,
            InitialSequence = mlog ? 9000 : null,
            Parallelism = 1,
            WriteParallelism = 1,
            BatchRowCount = 5,
            MaxBatchBytes = 16 * 1024 * 1024,
            LookbackSeconds = 120
        };
    }

    private static TableSyncConfig W308PMlogTable() =>
        W308PTable(strategy: IncrementalStrategy.OracleMlog) with { Name = "mlog_orders", PipelineId = "mlog_orders", TargetTable = "ods_mlog_orders" };

    private static string FindWebRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LetheWake.slnx")))
            {
                return Path.Combine(dir.FullName, "src", "LetheWake.Host.Web", "wwwroot");
            }
        }

        throw new InvalidOperationException("Could not locate LetheWake.slnx from the test output directory.");
    }
}

/// <summary>A small loopback Web host harness around the production Create/MapApi path.</summary>
internal sealed class W308PWebHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string DirectoryPath { get; }
    public string StatePath { get; }
    public string ConfigPath { get; }
    public string ProjectName { get; }
    public SqliteStateStore Store { get; }
    public IConnectorRegistry Registry { get; }
    public SyncEngineService Engine { get; }
    public ConfigDocumentStore ConfigStore { get; }
    public HttpClient Client { get; }

    private W308PWebHost(string directory, string statePath, string configPath, string projectName,
        SqliteStateStore store, IConnectorRegistry registry, SyncEngineService engine,
        ConfigDocumentStore configStore, WebApplication app, HttpClient client)
    {
        DirectoryPath = directory;
        StatePath = statePath;
        ConfigPath = configPath;
        ProjectName = projectName;
        Store = store;
        Registry = registry;
        Engine = engine;
        ConfigStore = configStore;
        Client = client;
        _app = app;
    }

    public static async Task<W308PWebHost> StartAsync(
        string project,
        TableSyncConfig table,
        SyncEngineServiceTests.FakeSourceAdapter source,
        IDorisSink sink,
        DorisSinkConfig? doris = null,
        string language = "zh-CN",
        IReadOnlyList<TableSyncConfig>? extraTables = null,
        Func<SyncEngineService, ISyncEngineService>? webEngineFactory = null)
    {
        var directory = Directory.CreateTempSubdirectory("lw-w3pb_7q2-");
        var statePath = Path.Combine(directory.FullName, "state.db");
        var configPath = Path.Combine(directory.FullName, "config.json");
        var tables = new List<TableSyncConfig> { table };
        if (extraTables is not null)
        {
            tables.AddRange(extraTables);
        }

        var cfg = new LetheWakeConfig
        {
            ProjectName = project,
            StateDbPath = statePath,
            Language = language,
            Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["mes_oracle"] = new SourceConnectionConfig
                {
                    Kind = SourceKind.Oracle,
                    InstanceId = "w3pb_7q2-oracle-01"
                }
            },
            Doris = doris ?? W308PTestDefaults.Doris(),
            Tables = tables
        };
        await File.WriteAllTextAsync(configPath, ConfigDocument.Serialize(cfg));
        var loaded = (await HostConfiguration.ReadAsync(configPath, default)).Config;
        var store = new SqliteStateStore(loaded.StateDbPath);
        var registry = ConnectorRegistry.Create([source], sink);
        var engine = new SyncEngineService(registry, store);
        var hostEngine = webEngineFactory?.Invoke(engine) ?? engine;
        var args = new[] { "--urls", "http://127.0.0.1:0", "--Logging:EventLog:LogLevel:Default", "None" };
        var compiledSources = new[] { source.Kind.ToString() };
        var app = LetheWakeWebApp.Create(registry, args, loaded, hostEngine, store, compiledSources,
            [source], sink, timeProvider: null, creationTokenLifetime: null, configFilePath: configPath);
        await app.StartAsync();
        var configStore = app.Services.GetRequiredService<ConfigDocumentStore>();
        var client = new HttpClient
        {
            BaseAddress = new Uri(app.Urls.First()),
            Timeout = TimeSpan.FromSeconds(20)
        };
        client.DefaultRequestHeaders.Add("X-LetheWake-Editor", "1");
        return new W308PWebHost(directory.FullName, loaded.StateDbPath, configPath, loaded.ProjectName,
            store, registry, engine, configStore, app, client);
    }

    public async Task<(HttpStatusCode Status, JsonNode? Body, string Text)> PostAsync(
        string path, object? body = null) =>
        await SendAsync(HttpMethod.Post, path, body);

    public async Task<(HttpStatusCode Status, JsonNode? Body, string Text)> SendAsync(
        HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, W308PWebHost.Json),
                Encoding.UTF8, "application/json");
        }

        using var response = await Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        JsonNode? parsed = null;
        try
        {
            parsed = text.Length == 0 ? null : JsonNode.Parse(text);
        }
        catch (JsonException)
        {
        }

        return (response.StatusCode, parsed, text);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        TestDatabase.Release(StatePath);
        try
        {
            if (Directory.Exists(DirectoryPath))
            {
                Directory.Delete(DirectoryPath, true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal static class W308PTestDefaults
{
    public static DorisSinkConfig Doris() => new()
    {
        FeHttpEndpoints = "http://127.0.0.1:1",
        QueryHost = "127.0.0.1",
        QueryPort = 9030,
        Database = "ods",
        Username = "synthetic",
        Password = "synthetic",
        Compression = CompressionKind.None,
        MaxRetries = 0,
        HttpTimeoutSeconds = 5
    };
}

internal class W308PSource : SyncEngineServiceTests.FakeSourceAdapter, ISourceAdapter
{
    public int DescribeCalls { get; private set; }
    public int BusinessReads { get; private set; }

    Task<TableSchema> ISourceAdapter.DescribeTableAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        CancellationToken ct) => DescribeW308PTableAsync(connection, table, ct);

    private Task<TableSchema> DescribeW308PTableAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        CancellationToken ct)
    {
        DescribeCalls++;
        ColumnSchema[] columns =
        [
            new("ORDER_ID", CanonicalType.Int64, "NUMBER", false, 18, 0, IsPrimaryKey: true),
            new("QTY", CanonicalType.Decimal, "NUMBER", true, 18, 4),
            new("UPDATE_TIME", CanonicalType.DateTime, "DATE", true)
        ];
        return Task.FromResult(new TableSchema(table.SourceSchema, table.SourceTable, columns, "w3pb_7q2-source-fp"));
    }

    public override async IAsyncEnumerable<RowRecord> ReadSplitAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SplitSpec split,
        [EnumeratorCancellation] CancellationToken ct)
    {
        BusinessReads++;
        await Task.Yield();
        var watermark = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var count = split.SplitId == "s0" ? 3 : 2;
        for (var index = 0; index < count; index++)
        {
            yield return new RowRecord([(long)(index + 1), 10m, watermark.DateTime], RowOperation.Upsert,
                watermark);
        }
    }

    public override async IAsyncEnumerable<RowRecord> ReadIncrementalAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        SyncWatermark? watermark,
        [EnumeratorCancellation] CancellationToken ct)
    {
        BusinessReads++;
        await Task.Yield();
        var rowTimestamp = new DateTimeOffset(2026, 12, 10, 12, 5, 0, TimeSpan.Zero);
        yield return new RowRecord([2L, 25m, rowTimestamp.DateTime], RowOperation.Upsert, rowTimestamp, 99L);
    }

    public override async IAsyncEnumerable<RowRecord> ReadPartitionAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        DateOnly partitionDay,
        [EnumeratorCancellation] CancellationToken ct)
    {
        BusinessReads++;
        await Task.Yield();
        yield return new RowRecord([1L, 10m, partitionDay.ToDateTime(TimeOnly.MinValue)], RowOperation.Upsert, null);
    }
}

internal sealed class W308PProbeSource : W308PSource, ISourceCapabilityProbe
{
    public int CapabilityProbeCalls { get; private set; }

    public Task<SourceCapabilityFacts> ProbeCapabilityFactsAsync(
        SourceConnectionConfig connection,
        TableSyncConfig table,
        CancellationToken ct)
    {
        CapabilityProbeCalls++;
        return Task.FromResult(SourceCapabilityFacts.Unknown);
    }
}

internal sealed class W308PSink : SyncEngineServiceTests.FakeDorisSink,
    ITargetReadinessProbe,
    IRunCompressionCapabilityProbe,
    IDestinationTableCreator
{
    public TargetReadinessState State { get; set; } = TargetReadinessState.Ready;
    public bool? WritePrivilegeVerified { get; set; } = true;
    public int ProbeCalls { get; private set; }
    public int CompressionProbeCalls { get; private set; }
    public int DdlCalls { get; private set; }
    public DorisCompressionEvidence? CompressionEvidence { get; set; }

    public Task<TargetReadinessFacts> ProbeTargetReadinessAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        TableSchema? expectedSchema,
        CancellationToken ct)
    {
        ProbeCalls++;
        var facts = State switch
        {
            TargetReadinessState.Ready => new TargetReadinessFacts
            {
                State = TargetReadinessState.Ready,
                Code = "target_ready",
                WritePrivilegeVerified = WritePrivilegeVerified,
                PartitioningCompatible = true
            },
            TargetReadinessState.TableMissing => new TargetReadinessFacts
            {
                State = TargetReadinessState.TableMissing,
                Code = "target_table_missing",
                WritePrivilegeVerified = WritePrivilegeVerified
            },
            TargetReadinessState.SchemaMismatch => new TargetReadinessFacts
            {
                State = TargetReadinessState.SchemaMismatch,
                Code = "target_schema_mismatch",
                WritePrivilegeVerified = WritePrivilegeVerified,
                PartitioningCompatible = true,
                SchemaMismatches = [new TargetSchemaMismatchFact("QTY", "target_column_type_incompatible",
                    "DECIMAL(18,4)", "INT")]
            },
            TargetReadinessState.PermissionDenied => new TargetReadinessFacts
            {
                State = TargetReadinessState.PermissionDenied,
                Code = "target_permission_denied",
                WritePrivilegeVerified = false
            },
            _ => new TargetReadinessFacts
            {
                State = State,
                Code = "target_probe_failed",
                WritePrivilegeVerified = WritePrivilegeVerified
            }
        };
        return Task.FromResult(facts);
    }

    public Task<DorisCompressionEvidence?> ProbeAsync(DorisSinkConfig sink, CancellationToken ct)
    {
        CompressionProbeCalls++;
        return Task.FromResult(CompressionEvidence);
    }

    public Task CreateMissingTableAsync(
        DorisSinkConfig config,
        SqlStatement generatedDefinition,
        CancellationToken ct)
    {
        DdlCalls++;
        State = TargetReadinessState.Ready;
        return Task.CompletedTask;
    }

    public static DorisCompressionEvidence Evidence(bool zstd, bool gzip, bool verified) => new(
        "w3pb_7q2-cluster",
        "w3pb_7q2-topology",
        ProbePermitted: true,
        Nodes:
        [
            new DorisCompressionNodeEvidence("be-1", Alive: true, Version: "4.1.3",
                SupportsGzip: gzip, SupportsZstd: zstd, Verified: verified)
        ],
        ObservedAtUtc: DateTimeOffset.UtcNow);
}

/// <summary>
/// Non-SyncEngineService ISyncEngineService double with the same public PreflightAsync contract.
/// The Web host must call this method (and therefore the real engine gate behind it), not replace
/// it with host-side admission logic.
/// </summary>
internal sealed class W308PForwardingEngine : ISyncEngineService
{
    private readonly SyncEngineService _inner;

    public W308PForwardingEngine(SyncEngineService inner) => _inner = inner;
    public int PreflightCalls { get; private set; }

    public Task<PreflightReport> PreflightAsync(
        LetheWakeConfig config,
        TableSyncConfig table,
        PreflightOperation operation,
        CancellationToken ct)
    {
        PreflightCalls++;
        return _inner.PreflightAsync(config, table, operation, ct);
    }

    public Task<TableSchema> DescribeTableAsync(LetheWakeConfig config, TableSyncConfig table,
        CancellationToken ct) => _inner.DescribeTableAsync(config, table, ct);
    public Task<PreviewReport> PreviewTableAsync(LetheWakeConfig config, TableSyncConfig table, int limit,
        CancellationToken ct) => _inner.PreviewTableAsync(config, table, limit, ct);
    public Task<SyncRunReport> RunTableSyncAsync(LetheWakeConfig config, TableSyncConfig table, SyncMode mode,
        CancellationToken ct) => _inner.RunTableSyncAsync(config, table, mode, ct);
    public Task<InspectionReport> RunInspectionAsync(LetheWakeConfig config, TableSyncConfig table,
        bool? autoHealOverride, CancellationToken ct) =>
        _inner.RunInspectionAsync(config, table, autoHealOverride, ct);
    public Task<SyncRunReport> RebuildPartitionAsync(LetheWakeConfig config, TableSyncConfig table,
        DateOnly partitionDay, CancellationToken ct) =>
        _inner.RebuildPartitionAsync(config, table, partitionDay, ct);
    public Task RefreshMaterializedViewsAsync(LetheWakeConfig config, IReadOnlyList<string> materializedViews,
        CancellationToken ct) => _inner.RefreshMaterializedViewsAsync(config, materializedViews, ct);
    public Task<IReadOnlyList<DorisMaterializedViewStatus>> ListDorisMaterializedViewsAsync(
        LetheWakeConfig config, CancellationToken ct) =>
        _inner.ListDorisMaterializedViewsAsync(config, ct);
    public Task<WideTableRunReport> DeployWideTableAsync(LetheWakeConfig config, WideTableConfig wideTable,
        bool recreate, CancellationToken ct) => _inner.DeployWideTableAsync(config, wideTable, recreate, ct);
    public Task<WideTableRunReport> ExecuteWideTableAsync(LetheWakeConfig config, WideTableConfig wideTable,
        CancellationToken ct) => _inner.ExecuteWideTableAsync(config, wideTable, ct);
    public Task<WideTablePreviewResult> PreviewWideTableAsync(LetheWakeConfig config, WideTableConfig wideTable,
        int limit, CancellationToken ct) => _inner.PreviewWideTableAsync(config, wideTable, limit, ct);
}
