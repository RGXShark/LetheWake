using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Storage.Sqlite;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W3-01 shared contract and identity boundary: an empty MappingOverrides list must leave every
/// golden MappingHash and typed JSON document byte-for-byte compatible; a non-empty list is included
/// deterministically in SourceColumn order; the optional run diagnostics scope never masks errors.
/// </summary>
public sealed class W301SharedContractsAndIdentityTests
{
    private static W1IGoldenFixtures.GoldenCase Golden(string id) =>
        W1IGoldenFixtures.Cases.Single(golden => golden.Id == id);

    private static string ConfigPath(string id) => Path.Combine(Path.GetTempPath(), "w301-config", id + ".json");

    private static MappingOverride SampleOverride() => new()
    {
        SourceColumn = "UNIT_EXT",
        TargetType = "DECIMAL(38,6)",
        Precision = 38,
        Scale = 6,
        Confirmed = true,
        Reason = "w301-test"
    };

    [Fact]
    public void ZeroMappingOverrides_KeepAll18GoldenHashes_AndNeverSerializeTheNewProperty()
    {
        foreach (var golden in W1IGoldenFixtures.Cases)
        {
            var config = ConfigDocument.Parse(golden.ConfigJson, ConfigPath(golden.Id));
            var table = config.Tables.Single();

            Assert.Empty(table.MappingOverrides);
            Assert.Equal(golden.MappingHash, TablePlan.Create(config, table).MappingHash);
            var serialized = ConfigDocument.Serialize(config);
            Assert.False(serialized.Contains("\"MappingOverrides\"", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void TypedV1Serialization_OmitsEmptyMappingOverrides_AndMigratesNonEmptyOnesToV2()
    {
        var golden = Golden("v1-default");
        var parsed = ConfigDocument.Parse(golden.ConfigJson, ConfigPath("typed-v1"));
        var typed = parsed with { DocumentV1 = null };

        var typedJson = ConfigDocument.Serialize(typed);
        Assert.False(typedJson.Contains("\"MappingOverrides\"", StringComparison.Ordinal));
        var reparsed = ConfigDocument.Parse(typedJson, null);
        Assert.Empty(reparsed.Tables.Single().MappingOverrides);
        Assert.Equal(golden.MappingHash, TablePlan.Create(reparsed, reparsed.Tables.Single()).MappingHash);

        var tempState = Path.Combine(Path.GetTempPath(), "w301-empty.state.db");
        var withPath = parsed with { StateDbPath = tempState };
        var migrated = ConfigDocument.Migrate(withPath);
        Assert.False(migrated.ToJsonString().Contains("\"MappingOverrides\"", StringComparison.Ordinal));
        var pipeline = migrated["Pipelines"]!.AsArray().Single()!.AsObject();
        Assert.False(pipeline.ContainsKey("MappingOverrides"));

        var overrideItem = SampleOverride();
        var updated = parsed with
        {
            StateDbPath = tempState,
            Tables = [parsed.Tables.Single() with { MappingOverrides = [overrideItem] }]
        };
        var migratedWithOverrides = ConfigDocument.Migrate(updated);
        var migratedPipeline = migratedWithOverrides["Pipelines"]!.AsArray().Single()!.AsObject();
        var migratedOverrides = migratedPipeline["MappingOverrides"]!.AsArray();
        var migratedOverride = Assert.Single(migratedOverrides)!.AsObject();
        Assert.Equal("UNIT_EXT", migratedOverride["SourceColumn"]!.GetValue<string>());
        Assert.Equal("DECIMAL(38,6)", migratedOverride["TargetType"]!.GetValue<string>());
        Assert.Equal(38, migratedOverride["Precision"]!.GetValue<int>());
        Assert.Equal(6, migratedOverride["Scale"]!.GetValue<int>());
        Assert.True(migratedOverride["Confirmed"]!.GetValue<bool>());

        var roundTripped = ConfigDocument.Parse(migratedWithOverrides.ToJsonString(), ConfigPath("migrated-v2"));
        Assert.Equal("UNIT_EXT", Assert.Single(roundTripped.Tables.Single().MappingOverrides).SourceColumn);
        Assert.NotEqual(golden.MappingHash, TablePlan.Create(roundTripped, roundTripped.Tables.Single()).MappingHash);
    }

    [Fact]
    public void V2Read_ReadsMappingOverrides_AndRoundTripPreservesUnknownFieldsAndCredentialReferences()
    {
        var golden = Golden("v2-default");
        var node = JsonNode.Parse(golden.ConfigJson)!.AsObject();
        var pipeline = node["Pipelines"]!.AsArray().Single()!.AsObject();
        pipeline["MappingOverrides"] = new JsonArray(new JsonObject
        {
            ["SourceColumn"] = "QTY",
            ["TargetType"] = "DECIMAL(38,6)",
            ["Precision"] = 38,
            ["Scale"] = 6,
            ["Confirmed"] = true
        });
        pipeline["vendorPipelineExtension"] = new JsonObject { ["keep"] = true };
        node["vendorRootExtension"] = "keep";
        node["Connections"]!["doris"]!["Options"]!.AsObject()["PasswordEnv"] = "W3_DORIS_PASSWORD";
        var expected = node.ToJsonString();

        var config = ConfigDocument.Parse(expected, ConfigPath("v2-extension"));

        Assert.NotNull(config.DocumentV2);
        Assert.Equal("W3_DORIS_PASSWORD", config.Doris.PasswordEnv);
        var mapping = Assert.Single(config.Tables.Single().MappingOverrides);
        Assert.Equal("QTY", mapping.SourceColumn);
        Assert.Equal("DECIMAL(38,6)", mapping.TargetType);
        Assert.Equal(38, mapping.Precision);
        Assert.Equal(6, mapping.Scale);
        Assert.True(mapping.Confirmed);

        var serialized = ConfigDocument.Serialize(config);
        Assert.True(JsonNode.DeepEquals(node, JsonNode.Parse(serialized)));
        Assert.Contains("\"vendorPipelineExtension\"", serialized, StringComparison.Ordinal);
        Assert.Contains("\"vendorRootExtension\"", serialized, StringComparison.Ordinal);
        Assert.Contains("\"PasswordEnv\": \"W3_DORIS_PASSWORD\"", serialized, StringComparison.Ordinal);

        var migrated = ConfigDocument.Migrate(config);
        Assert.True(JsonNode.DeepEquals(node, migrated));
        Assert.Equal("W3_DORIS_PASSWORD", migrated["Connections"]!["doris"]!["Options"]!["PasswordEnv"]!.GetValue<string>());
        Assert.False(migrated.ToJsonString().Contains("\"Password\":", StringComparison.Ordinal));
    }

    [Fact]
    public void NonEmptyMappingOverrides_ChangeHashDeterministically_AndAreOrderIndependent()
    {
        var golden = Golden("v1-default");
        var config = ConfigDocument.Parse(golden.ConfigJson, ConfigPath("v1-override"));
        var table = config.Tables.Single();
        var unit = new MappingOverride
        {
            SourceColumn = "UNIT_EXT", TargetType = "DECIMAL(38,6)", Precision = 38, Scale = 6, Confirmed = true
        };
        var order = new MappingOverride
        {
            SourceColumn = "ORDER_ID", TargetType = "BIGINT", Precision = 20, Scale = 0, Confirmed = false
        };

        var first = TablePlan.Create(config, table with { MappingOverrides = [unit, order] }).MappingHash;
        var reordered = TablePlan.Create(config, table with { MappingOverrides = [order, unit] }).MappingHash;
        Assert.NotEqual(golden.MappingHash, first);
        Assert.Equal(first, reordered);

        Assert.NotEqual(first, TablePlan.Create(config,
            table with { MappingOverrides = [unit, order with { TargetType = "BIGINT(20)" }] }).MappingHash);
        Assert.NotEqual(first, TablePlan.Create(config,
            table with { MappingOverrides = [unit, order with { Precision = 21 }] }).MappingHash);
        Assert.NotEqual(first, TablePlan.Create(config,
            table with { MappingOverrides = [unit, order with { Scale = 1 }] }).MappingHash);
        Assert.NotEqual(first, TablePlan.Create(config,
            table with { MappingOverrides = [unit, order with { Confirmed = true }] }).MappingHash);

        var v2Golden = Golden("v2-default");
        var v2Config = ConfigDocument.Parse(v2Golden.ConfigJson, ConfigPath("v2-override"));
        var v2Table = v2Config.Tables.Single();
        var v2First = TablePlan.Create(v2Config, v2Table with { MappingOverrides = [unit, order] }).MappingHash;
        var v2Reordered = TablePlan.Create(v2Config, v2Table with { MappingOverrides = [order, unit] }).MappingHash;
        Assert.NotEqual(v2Golden.MappingHash, v2First);
        Assert.Equal(v2First, v2Reordered);
        Assert.Equal(first, v2First); // V1/v2 equivalent legacy projection stays one identity.

        var transformGolden = Golden("v2-transform");
        var transformConfig = ConfigDocument.Parse(transformGolden.ConfigJson, ConfigPath("v2-transform-override"));
        var transformTable = transformConfig.Tables.Single();
        var transformFirst = TablePlan.Create(transformConfig,
            transformTable with { MappingOverrides = [unit, order] }).MappingHash;
        var transformReordered = TablePlan.Create(transformConfig,
            transformTable with { MappingOverrides = [order, unit] }).MappingHash;
        Assert.NotEqual(transformGolden.MappingHash, transformFirst);
        Assert.Equal(transformFirst, transformReordered);
    }

    [Fact]
    public void MergeV1_PreservesUnknownFields_AndAddsAndRemovesMappingOverrides()
    {
        var golden = Golden("v1-default");
        var node = JsonNode.Parse(golden.ConfigJson)!.AsObject();
        node["vendorRoot"] = "keep";
        node["Tables"]!.AsArray().Single()!.AsObject()["vendorTable"] = new JsonObject { ["flag"] = 1 };
        var current = ConfigDocument.Parse(node.ToJsonString(), ConfigPath("v1-merge"));
        Assert.Contains("vendorRoot", ConfigDocument.FindUnknownV1Fields(current));
        Assert.Contains("Tables[0].vendorTable", ConfigDocument.FindUnknownV1Fields(current));
        Assert.DoesNotContain("Tables[0].MappingOverrides", ConfigDocument.FindUnknownV1Fields(current));

        var table = current.Tables.Single();
        var updated = current with { Tables = [table with { MappingOverrides = [SampleOverride()] }] };
        var merged = ConfigDocument.MergeV1(current, updated);
        var mergedJson = ConfigDocument.Serialize(merged);
        Assert.Contains("\"MappingOverrides\"", mergedJson, StringComparison.Ordinal);
        Assert.Contains("vendorRoot", mergedJson, StringComparison.Ordinal);
        Assert.Contains("vendorTable", mergedJson, StringComparison.Ordinal);
        var withOverride = ConfigDocument.Parse(mergedJson, null);
        Assert.Single(withOverride.Tables.Single().MappingOverrides);
        Assert.Contains("vendorRoot", ConfigDocument.FindUnknownV1Fields(withOverride));
        Assert.Contains("Tables[0].vendorTable", ConfigDocument.FindUnknownV1Fields(withOverride));

        var removed = ConfigDocument.MergeV1(merged,
            merged with { Tables = [merged.Tables.Single() with { MappingOverrides = [] }] });
        var removedJson = ConfigDocument.Serialize(removed);
        Assert.False(removedJson.Contains("\"MappingOverrides\"", StringComparison.Ordinal));
        Assert.Contains("vendorRoot", removedJson, StringComparison.Ordinal);
        Assert.Contains("vendorTable", removedJson, StringComparison.Ordinal);
        Assert.Empty(ConfigDocument.Parse(removedJson, null).Tables.Single().MappingOverrides);
    }

    [Fact]
    public void RunDiagnosticsScope_RecordsStageAndEvent_WithAmbientCorrelation_AndCompletesOnce()
    {
        var collector = new TestRunCollector();
        var initial = new RunDiagnosticSummary
        {
            RunId = "run-test-1",
            ProjectName = "proj-a",
            TableName = "orders",
            PipelineId = "orders",
            Mode = SyncMode.Full,
            StartedAtUtc = DateTimeOffset.UnixEpoch
        };
        var stage = new RunStageSample { Stage = RunStageKind.Read, DurationMs = 12.5, Rows = 10 };
        var diagnosticEvent = new DiagnosticEvent
        {
            EventId = "evt-1",
            OccurredAtUtc = DateTimeOffset.UnixEpoch.AddSeconds(1),
            Stage = DiagnosticStage.Read
        };

        using (var lease = RunDiagnosticsScope.Begin(collector, initial))
        {
            Assert.Equal("run-test-1", RunDiagnosticsScope.RunId);
            Assert.Equal("proj-a", RunDiagnosticsScope.ProjectName);
            Assert.Equal("orders", RunDiagnosticsScope.PipelineId);
            Assert.Same(collector, RunDiagnosticsScope.Collector);

            RunDiagnosticsScope.RecordStage(stage);
            RunDiagnosticsScope.RecordEvent(diagnosticEvent);
            lease.Complete(lease.Initial with
            {
                FinishedAtUtc = DateTimeOffset.UnixEpoch.AddSeconds(2),
                Succeeded = true
            });
        }

        Assert.Null(RunDiagnosticsScope.RunId);
        Assert.Same(initial, collector.Begun);
        var recordedStage = Assert.Single(collector.Stages);
        Assert.Equal("run-test-1", recordedStage.RunId);
        Assert.Same(stage, recordedStage.Sample);
        var recordedEvent = Assert.Single(collector.Events);
        Assert.Equal("run-test-1", recordedEvent.RunId);
        Assert.Equal("run-test-1", recordedEvent.Event.RunId);
        Assert.Equal("proj-a", recordedEvent.Event.ProjectName);
        Assert.Equal("orders", recordedEvent.Event.PipelineId);
        Assert.Equal(1, collector.CompleteCalls);
        Assert.NotNull(collector.Completed);
        Assert.Equal("run-test-1", collector.Completed!.RunId);
        Assert.True(collector.Completed.Succeeded);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(2), collector.Completed.FinishedAtUtc);
    }

    [Fact]
    public void RunDiagnosticsScope_CollectorFailure_NeverMasksBusinessFailure()
    {
        var collector = new TestRunCollector
        {
            ThrowOnBegin = true,
            ThrowOnRecordStage = true,
            ThrowOnRecordEvent = true,
            ThrowOnComplete = true
        };
        var initial = new RunDiagnosticSummary
        {
            RunId = "run-boom",
            ProjectName = "proj-a",
            StartedAtUtc = DateTimeOffset.UnixEpoch
        };

        Action act = () =>
        {
            using var lease = RunDiagnosticsScope.Begin(collector, initial);
            RunDiagnosticsScope.RecordStage(new RunStageSample { Stage = RunStageKind.Upload, DurationMs = 1.0 });
            RunDiagnosticsScope.RecordEvent(new DiagnosticEvent
            {
                EventId = "evt-boom",
                OccurredAtUtc = DateTimeOffset.UnixEpoch,
                Stage = DiagnosticStage.Request
            });
            lease.Complete(lease.Initial with { Succeeded = false, FirstErrorCode = "business_boom" });
            throw new InvalidOperationException("business_boom");
        };
        var thrown = Assert.Throws<InvalidOperationException>(act);

        Assert.Equal("business_boom", thrown.Message);
        Assert.Equal(1, collector.CompleteCalls);
        Assert.NotNull(collector.Completed);
        Assert.False(collector.Completed!.Succeeded);
        Assert.Equal("business_boom", collector.Completed.FirstErrorCode);
        Assert.Null(RunDiagnosticsScope.RunId);
    }

    [Fact]
    public void RunDiagnosticsScope_DisposingWithoutComplete_ReportsFailure_AndIsIdempotent()
    {
        var collector = new TestRunCollector();
        var initial = new RunDiagnosticSummary
        {
            RunId = "run-unfinished",
            StartedAtUtc = DateTimeOffset.UnixEpoch
        };
        var lease = RunDiagnosticsScope.Begin(collector, initial);
        lease.Dispose();
        lease.Dispose();

        Assert.Equal(1, collector.CompleteCalls);
        Assert.NotNull(collector.Completed);
        Assert.False(collector.Completed!.Succeeded);
        Assert.NotNull(collector.Completed.FinishedAtUtc);
        Assert.Null(RunDiagnosticsScope.RunId);
    }

    [Fact]
    public async Task RunDiagnosticsScope_FlowsAcrossAwait_AndIsolatesConcurrentScopes()
    {
        var outerCollector = new TestRunCollector();
        var innerCollector = new TestRunCollector();
        using var outer = RunDiagnosticsScope.Begin(outerCollector, new RunDiagnosticSummary
        {
            RunId = "run-outer",
            StartedAtUtc = DateTimeOffset.UnixEpoch
        });
        await Task.Yield();
        Assert.Equal("run-outer", RunDiagnosticsScope.RunId);

        await Task.Run(async () =>
        {
            using var inner = RunDiagnosticsScope.Begin(innerCollector, new RunDiagnosticSummary
            {
                RunId = "run-inner",
                StartedAtUtc = DateTimeOffset.UnixEpoch
            });
            await Task.Yield();
            RunDiagnosticsScope.RecordStage(new RunStageSample { Stage = RunStageKind.Encode, DurationMs = 2 });
            inner.Complete(inner.Initial with { Succeeded = true });
        });

        Assert.Equal("run-outer", RunDiagnosticsScope.RunId);
        RunDiagnosticsScope.RecordStage(new RunStageSample { Stage = RunStageKind.Read, DurationMs = 3 });
        Assert.Single(outerCollector.Stages);
        Assert.Equal("run-outer", outerCollector.Stages[0].RunId);
        Assert.Equal(RunStageKind.Read, outerCollector.Stages[0].Sample.Stage);
        Assert.Single(innerCollector.Stages);
        Assert.Equal("run-inner", innerCollector.Stages[0].RunId);
    }

    [Fact]
    public void SyncEngineService_KeepsOldConstructors_AndAttachRunDiagnostics_IsFirstWins()
    {
        Assert.NotNull(typeof(SyncEngineService).GetConstructor(
        [
            typeof(IEnumerable<ISourceAdapter>), typeof(IDorisSink), typeof(IStateStore),
            typeof(IAlertNotifier), typeof(IDiagnosticLog), typeof(IProgressSink)
        ]));
        Assert.NotNull(typeof(SyncEngineService).GetConstructor(
        [
            typeof(IConnectorRegistry), typeof(IStateStore), typeof(IAlertNotifier),
            typeof(IDiagnosticLog), typeof(IProgressSink)
        ]));

        var store = new SqliteStateStore(Path.Combine(Path.GetTempPath(), $"w301-{Guid.NewGuid():N}.db"));
        var engine = new SyncEngineService(ConnectorRegistry.Create([], null), store);
        var first = new TestRunCollector();
        var second = new TestRunCollector();
        Assert.Null(engine.RunDiagnostics);
        engine.AttachRunDiagnostics(first);
        engine.AttachRunDiagnostics(second);
        engine.AttachRunDiagnostics(null);
        Assert.Same(first, engine.RunDiagnostics);

        var injected = new SyncEngineService(ConnectorRegistry.Create([], null), store, null, null, null, second);
        Assert.Same(second, injected.RunDiagnostics);
    }

    private sealed class TestRunCollector : IRunDiagnosticsCollector
    {
        public bool ThrowOnBegin { get; set; }
        public bool ThrowOnRecordStage { get; set; }
        public bool ThrowOnRecordEvent { get; set; }
        public bool ThrowOnComplete { get; set; }
        public RunDiagnosticSummary? Begun { get; private set; }
        public RunDiagnosticSummary? Completed { get; private set; }
        public int CompleteCalls { get; private set; }
        public List<(string RunId, RunStageSample Sample)> Stages { get; } = [];
        public List<(string RunId, DiagnosticEvent Event)> Events { get; } = [];

        public void BeginRun(RunDiagnosticSummary summary)
        {
            Begun = summary;
            if (ThrowOnBegin)
            {
                throw new InvalidOperationException("collector_begin_failed");
            }
        }

        public void RecordEvent(string runId, DiagnosticEvent diagnosticEvent)
        {
            if (ThrowOnRecordEvent)
            {
                throw new InvalidOperationException("collector_event_failed");
            }

            Events.Add((runId, diagnosticEvent));
        }

        public void RecordStage(string runId, RunStageSample sample)
        {
            if (ThrowOnRecordStage)
            {
                throw new InvalidOperationException("collector_stage_failed");
            }

            Stages.Add((runId, sample));
        }

        public RunDiagnosticSummary? CompleteRun(RunDiagnosticSummary summary)
        {
            CompleteCalls++;
            Completed = summary;
            if (ThrowOnComplete)
            {
                throw new InvalidOperationException("collector_complete_failed");
            }

            return summary;
        }

        public RunDiagnosticSummary? GetRun(string runId) =>
            Completed?.RunId == runId ? Completed : Begun?.RunId == runId ? Begun : null;

        public IReadOnlyList<RunDiagnosticSummary> ListRuns(string? projectName = null, int limit = 100) =>
            Completed is not null && (projectName is null || Completed.ProjectName == projectName)
                ? [Completed]
                : [];

        public RunMetricsSnapshot GetMetricsSnapshot(string? projectName = null, DateTimeOffset? fromUtc = null,
            DateTimeOffset? toUtc = null) =>
            new() { ProjectName = projectName, TotalRuns = Completed is null ? 0 : 1 };
    }
}
