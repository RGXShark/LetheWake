using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Core.Planning;
using LetheWake.Core.Recovery;
using LetheWake.Storage.Sqlite;
using Xunit;
using static LetheWake.Tests.SyncEngineServiceTests;

namespace LetheWake.Tests;

/// <summary>
/// 08 private blind inputs for W2-Z1: project fx8z_blind_5c72, table lading_bill_fx8z, target
/// ods_lading_bill_fx8z, controlled clock 2026-12-21T03:17:00Z, 30 second server lifetime,
/// labels fx8z5c72_self_dispatched_A1 / fx8z5c72_other_map_dispatched_B1 /
/// fx8z5c72_other_target_dispatched_C1. Real loopback LetheWakeWebApp, real SQLite state.
/// </summary>
[Collection("Isolated credential home")]
public sealed class W2Fix01P08CreationApprovalBlindTests : IDisposable
{
    private const string HomeEnv = "LETHEWAKE_CREDENTIAL_HOME";
    private const string MainTable = "lading_bill_fx8z";
    private static readonly DateTimeOffset s_clockStart = new(2026, 12, 21, 3, 17, 0, TimeSpan.Zero);
    private readonly string? _beforeHome = Environment.GetEnvironmentVariable(HomeEnv);
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("lw-fx8z5c72-home-");

    public W2Fix01P08CreationApprovalBlindTests() => Environment.SetEnvironmentVariable(HomeEnv, _home.FullName);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(HomeEnv, _beforeHome);
        try
        {
            _home.Delete(true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static TargetReadinessFacts Facts(TargetReadinessState state, string code) => new()
    {
        State = state,
        Code = code,
        EvidenceSource = "fx8z5c72_target_probe",
        WritePrivilegeVerified = null
    };

    private static TransferBatch PendingBatch(string label) =>
        new(label, "run-fx8z5c72", SyncMode.Full, "split-fx8z5c72", 0, "digest-fx8z5c72-0123456789abcdef", 20, null, null,
            BatchStage.Dispatched);

    private static string HostDirectory() =>
        Path.Combine(Path.GetTempPath(), "lw-fx8z5c72-host-" + Guid.NewGuid().ToString("N"));

    private static async Task<W2Fix01P08WebHost> StartHostAsync(W2Fix01P08BlindSink sink, W2Fix01P08Clock clock)
    {
        var dir = HostDirectory();
        var config = W2Fix01P08Fixtures.CreationConfig(Path.Combine(dir, "state.db"));
        return await W2Fix01P08WebHost.StartAsync(dir, config, [new FakeSourceAdapter()], sink, clock,
            TimeSpan.FromSeconds(30));
    }

    private static async Task<string> CreationTokenAsync(W2Fix01P08WebHost host)
    {
        var describe = await host.GetAsync($"/api/tables/{MainTable}/describe");
        var token = describe["creationToken"]?.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.False(string.IsNullOrWhiteSpace(describe["creationTokenExpiresAtUtc"]?.GetValue<string>()));
        return token!;
    }

    private static async Task WaitForConfigReloadAsync(W2Fix01P08WebHost host)
    {
        // The host reads the config snapshot per request; a tiny write barrier is enough after PUT.
        await Task.Delay(50);
        _ = host;
    }

    [Fact]
    public async Task IssuedToken_PrivateExpiryAndControlledClockExpired_NoCreateNoProbe()
    {
        var clock = new W2Fix01P08Clock(s_clockStart);
        var sink = new W2Fix01P08BlindSink();
        await using var host = await StartHostAsync(sink, clock);

        var describe = await host.GetAsync($"/api/tables/{MainTable}/describe");
        var token = describe["creationToken"]!.GetValue<string>();
        Assert.Equal(64, token.Length);
        Assert.Equal(s_clockStart.AddSeconds(30).UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            describe["creationTokenExpiresAtUtc"]!.GetValue<string>());
        Assert.Equal(0, sink.Probes);
        Assert.Equal(0, sink.Creates);

        clock.Advance(TimeSpan.FromSeconds(31));
        var expired = await host.PostAsync($"/api/tables/{MainTable}/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });

        Assert.Equal(HttpStatusCode.Conflict, expired.Status);
        var body = expired.Body!;
        Assert.Equal("creation_token_expired", body["code"]!.GetValue<string>());
        Assert.Equal("creation_token_expired", body["error"]!.GetValue<string>());
        Assert.Equal("creation_token_expired", body["failure"]!["code"]!.GetValue<string>());
        Assert.Equal("Blocked", body["verdict"]!.GetValue<string>());
        Assert.Equal("refresh_describe_and_reconfirm_create_target", body["nextStepCode"]!.GetValue<string>());
        Assert.Equal(0, sink.Creates);
        Assert.Equal(0, sink.Probes);
    }

    [Fact]
    public async Task IssuedToken_StillCreatesBeforeExpiry_OnceWithReprobe()
    {
        var clock = new W2Fix01P08Clock(s_clockStart);
        var sink = new W2Fix01P08BlindSink();
        await using var host = await StartHostAsync(sink, clock);
        var token = await CreationTokenAsync(host);
        sink.Facts.Enqueue(Facts(TargetReadinessState.TableMissing, "target_table_missing"));
        sink.Facts.Enqueue(Facts(TargetReadinessState.Ready, "target_ready"));

        clock.Advance(TimeSpan.FromSeconds(29));
        var result = await host.PostAsync($"/api/tables/{MainTable}/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });

        Assert.Equal(HttpStatusCode.OK, result.Status);
        var body = result.Body!;
        Assert.True(body["created"]!.GetValue<bool>());
        Assert.True(body["ready"]!.GetValue<bool>());
        Assert.Equal("Ready", body["state"]!.GetValue<string>());
        Assert.Equal(1, sink.Creates);
        Assert.Equal(2, sink.Probes);
        Assert.Contains("ods_lading_bill_fx8z", sink.LastDdl, StringComparison.Ordinal);
        Assert.DoesNotContain("ods_lading_bill_fx8z_other", sink.LastDdl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PendingDispatchedAddedAfterIssue_SameMapping_Is409WithNoCreateAndLabelKept()
    {
        var clock = new W2Fix01P08Clock(s_clockStart);
        var sink = new W2Fix01P08BlindSink();
        await using var host = await StartHostAsync(sink, clock);
        var plan = TablePlan.Create(host.Configuration, host.Configuration.Tables.Single(t => t.Name == MainTable));
        var token = await CreationTokenAsync(host);
        await host.Store.InitializeAsync(default);
        await host.Store.RecordBatchAsync(plan.Identity, PendingBatch("fx8z5c72_self_dispatched_A1"), default);
        sink.Facts.Enqueue(Facts(TargetReadinessState.TableMissing, "target_table_missing"));

        var result = await host.PostAsync($"/api/tables/{MainTable}/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });

        Assert.Equal(HttpStatusCode.Conflict, result.Status);
        var body = result.Body!;
        Assert.Equal(RecoveryOperationGateCodes.UnresolvedBatches, body["code"]!.GetValue<string>());
        Assert.Equal("Blocked", body["verdict"]!.GetValue<string>());
        Assert.Equal(0, sink.Creates);
        Assert.Equal(string.Empty, sink.LastDdl);
        var old = Assert.Single(await host.Store.GetOpenBatchesAsync(plan.Identity, default));
        Assert.Equal("fx8z5c72_self_dispatched_A1", old.Label);
        Assert.Equal(BatchStage.Dispatched, old.Stage);
    }

    [Fact]
    public async Task CrossMappingPendingOnSameTarget_Is409WithNoCreateAndLabelKept()
    {
        var clock = new W2Fix01P08Clock(s_clockStart);
        var sink = new W2Fix01P08BlindSink();
        await using var host = await StartHostAsync(sink, clock);
        var plan = TablePlan.Create(host.Configuration, host.Configuration.Tables.Single(t => t.Name == MainTable));
        var other = plan.Identity with
        {
            PipelineId = "lading_bill_fx8z-alt-5c72",
            MappingHash = "fx8z5c72_other_map_mapping"
        };
        Assert.Equal(plan.TargetKey, other.TargetKey);
        Assert.NotEqual(plan.PipelineId, other.PipelineId);
        var token = await CreationTokenAsync(host);
        await host.Store.InitializeAsync(default);
        await host.Store.RecordBatchAsync(other, PendingBatch("fx8z5c72_other_map_dispatched_B1"), default);
        sink.Facts.Enqueue(Facts(TargetReadinessState.TableMissing, "target_table_missing"));

        var result = await host.PostAsync($"/api/tables/{MainTable}/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });

        Assert.Equal(HttpStatusCode.Conflict, result.Status);
        var body = result.Body!;
        Assert.Equal(RecoveryOperationGateCodes.MappingHasUnfinishedWork, body["code"]!.GetValue<string>());
        Assert.Equal("Blocked", body["verdict"]!.GetValue<string>());
        Assert.Equal(0, sink.Creates);
        Assert.Equal(string.Empty, sink.LastDdl);
        var old = Assert.Single(await host.Store.GetOpenBatchesAsync(other, default));
        Assert.Equal("fx8z5c72_other_map_dispatched_B1", old.Label);
        Assert.Equal(BatchStage.Dispatched, old.Stage);
    }

    [Fact]
    public async Task PendingOnAnotherTarget_DoesNotBlockAndIsKept()
    {
        var clock = new W2Fix01P08Clock(s_clockStart);
        var sink = new W2Fix01P08BlindSink();
        await using var host = await StartHostAsync(sink, clock);
        var plan = TablePlan.Create(host.Configuration, host.Configuration.Tables.Single(t => t.Name == MainTable));
        var otherTable = host.Configuration.Tables.Single(t => t.Name == "lading_bill_fx8z_other");
        var other = TablePlan.Create(host.Configuration, otherTable);
        Assert.NotEqual(plan.TargetKey, other.TargetKey);
        var token = await CreationTokenAsync(host);
        await host.Store.InitializeAsync(default);
        await host.Store.RecordBatchAsync(other.Identity, PendingBatch("fx8z5c72_other_target_dispatched_C1"), default);
        sink.Facts.Enqueue(Facts(TargetReadinessState.TableMissing, "target_table_missing"));
        sink.Facts.Enqueue(Facts(TargetReadinessState.Ready, "target_ready"));

        var result = await host.PostAsync($"/api/tables/{MainTable}/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });

        Assert.Equal(HttpStatusCode.OK, result.Status);
        var body = result.Body!;
        Assert.True(body["created"]!.GetValue<bool>());
        Assert.True(body["ready"]!.GetValue<bool>());
        Assert.Equal(1, sink.Creates);
        Assert.Equal(2, sink.Probes);
        Assert.Contains("ods_lading_bill_fx8z", sink.LastDdl, StringComparison.Ordinal);
        Assert.DoesNotContain("ods_lading_bill_fx8z_other", sink.LastDdl, StringComparison.Ordinal);
        var old = Assert.Single(await host.Store.GetOpenBatchesAsync(other.Identity, default));
        Assert.Equal("fx8z5c72_other_target_dispatched_C1", old.Label);
        Assert.Equal(BatchStage.Dispatched, old.Stage);
    }

    [Fact]
    public async Task TokenReplay_AfterSuccessfulCreate_Is409ReplayedWithNoSecondCreate()
    {
        var clock = new W2Fix01P08Clock(s_clockStart);
        var sink = new W2Fix01P08BlindSink();
        await using var host = await StartHostAsync(sink, clock);
        var token = await CreationTokenAsync(host);
        sink.Facts.Enqueue(Facts(TargetReadinessState.TableMissing, "target_table_missing"));
        sink.Facts.Enqueue(Facts(TargetReadinessState.Ready, "target_ready"));
        var request = new JsonObject { ["confirmed"] = true, ["token"] = token };

        var first = await host.PostAsync($"/api/tables/{MainTable}/create-target", request);
        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.True(first.Body!["created"]!.GetValue<bool>());
        Assert.Equal(1, sink.Creates);
        Assert.Equal(2, sink.Probes);

        var replay = await host.PostAsync($"/api/tables/{MainTable}/create-target", request);
        Assert.Equal(HttpStatusCode.Conflict, replay.Status);
        var body = replay.Body!;
        Assert.Equal("creation_token_replayed", body["code"]!.GetValue<string>());
        Assert.Equal("creation_token_replayed", body["error"]!.GetValue<string>());
        Assert.Equal("creation_token_replayed", body["failure"]!["code"]!.GetValue<string>());
        Assert.Equal(1, sink.Creates);
        Assert.Equal(2, sink.Probes);
    }

    [Fact]
    public async Task ConcurrentDoubleClick_SameToken_ExactlyOneCreate()
    {
        var clock = new W2Fix01P08Clock(s_clockStart);
        var sink = new W2Fix01P08BlindSink();
        await using var host = await StartHostAsync(sink, clock);
        var token = await CreationTokenAsync(host);
        // Queue with safety margin: one winner consumes exactly two probes (admission + post-create).
        sink.Facts.Enqueue(Facts(TargetReadinessState.TableMissing, "target_table_missing"));
        sink.Facts.Enqueue(Facts(TargetReadinessState.Ready, "target_ready"));
        sink.Facts.Enqueue(Facts(TargetReadinessState.Ready, "target_ready"));
        var request = new JsonObject { ["confirmed"] = true, ["token"] = token };

        var replies = await Task.WhenAll(
            host.PostAsync($"/api/tables/{MainTable}/create-target", request),
            host.PostAsync($"/api/tables/{MainTable}/create-target", request));

        Assert.Equal(1, replies.Count(r => r.Status == HttpStatusCode.OK));
        Assert.Equal(1, replies.Count(r => r.Status == HttpStatusCode.Conflict));
        Assert.Equal(1, sink.Creates);
        var loser = replies.Single(r => r.Status == HttpStatusCode.Conflict);
        Assert.Contains(loser.Body!["code"]!.GetValue<string>(),
            new[] { "target_busy", "creation_token_replayed" });
    }

    [Fact]
    public async Task WrongTargetToken_IsTargetMismatch_AndUnknownTokenHasPreciseAndLegacyCodes()
    {
        var clock = new W2Fix01P08Clock(s_clockStart);
        var sink = new W2Fix01P08BlindSink();
        await using var host = await StartHostAsync(sink, clock);
        var token = await CreationTokenAsync(host);

        var wrong = await host.PostAsync("/api/tables/lading_bill_fx8z_other/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });
        Assert.Equal(HttpStatusCode.Conflict, wrong.Status);
        Assert.Equal("creation_target_mismatch", wrong.Body!["code"]!.GetValue<string>());
        Assert.Equal("creation_target_mismatch", wrong.Body!["error"]!.GetValue<string>());
        Assert.Equal("Blocked", wrong.Body!["verdict"]!.GetValue<string>());
        Assert.Equal(0, sink.Creates);
        Assert.Equal(0, sink.Probes);

        var invalid = await host.PostAsync($"/api/tables/{MainTable}/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = "fx8z5c72_private_unknown_token_7e51" });
        Assert.Equal(HttpStatusCode.Conflict, invalid.Status);
        Assert.Equal("creation_token_invalid", invalid.Body!["code"]!.GetValue<string>());
        Assert.Equal("creation_token_invalid", invalid.Body!["failure"]!["code"]!.GetValue<string>());
        Assert.Equal("config_version_conflict", invalid.Body!["error"]!.GetValue<string>());
        Assert.Equal(0, sink.Creates);
        Assert.Equal(0, sink.Probes);
    }

    [Fact]
    public async Task ExistingTarget_Is409TargetAlreadyExists_WithNoCreate()
    {
        var clock = new W2Fix01P08Clock(s_clockStart);
        var sink = new W2Fix01P08BlindSink();
        sink.Facts.Enqueue(Facts(TargetReadinessState.Ready, "target_ready"));
        await using var host = await StartHostAsync(sink, clock);
        var token = await CreationTokenAsync(host);

        var result = await host.PostAsync($"/api/tables/{MainTable}/create-target",
            new JsonObject { ["confirmed"] = true, ["token"] = token });

        Assert.Equal(HttpStatusCode.Conflict, result.Status);
        Assert.Equal("target_table_already_exists", result.Body!["code"]!.GetValue<string>());
        Assert.Equal(0, sink.Creates);
        Assert.Equal(1, sink.Probes);
    }

    private sealed class W2Fix01P08BlindSink : FakeDorisSink, ITargetReadinessProbe, IDestinationTableCreator
    {
        private readonly object _gate = new();
        private readonly Queue<TargetReadinessFacts> _facts = new();
        private int _creates;
        private int _probes;

        public Queue<TargetReadinessFacts> Facts => _facts;
        public int Creates => Volatile.Read(ref _creates);
        public int Probes => Volatile.Read(ref _probes);
        public string LastDdl { get; private set; } = string.Empty;

        public Task<TargetReadinessFacts> ProbeTargetReadinessAsync(DorisSinkConfig sink, TableSyncConfig table,
            TableSchema? expectedSchema, CancellationToken ct)
        {
            Interlocked.Increment(ref _probes);
            lock (_gate)
            {
                if (_facts.Count > 0)
                {
                    return Task.FromResult(_facts.Dequeue());
                }
            }

            return Task.FromResult(new TargetReadinessFacts
            {
                State = TargetReadinessState.Unknown,
                Code = "target_probe_failed"
            });
        }

        public Task CreateMissingTableAsync(DorisSinkConfig config, SqlStatement generatedDefinition,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _creates);
            LastDdl = generatedDefinition.Sql;
            return Task.CompletedTask;
        }
    }
}
