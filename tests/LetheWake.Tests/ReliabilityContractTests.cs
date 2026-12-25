using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LetheWake.Contracts;
using LetheWake.Core.Planning;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W0 freeze tests for the minimal reliability contracts. These only exercise the DTOs, the
/// append-only store seam and the unchanged legacy ABI; they do not implement W1 recovery logic.
/// </summary>
public sealed class ReliabilityContractTests
{
    private static readonly JsonSerializerOptions s_default = new();
    private static readonly JsonSerializerOptions s_web = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private const string BatchEvidenceWebJson =
        """{"projectName":"proj-a","pipelineId":"orders-01","mappingHash":"map-hash-01","targetKey":"target-key-01","targetInstance":"doris-a","targetDatabase":"ods_mfg","targetTable":"ods_mes_work_order","label":"lw_0123456789abcdef0123456789abcdef_0123456789abcdef_4_0123456789abcdef","digest":"3b5acd5cefcd6e5b5a59813cc099bbe2f12112b4a43ea4fc6621689f32af9863","range":{"split":"split-4","ordinal":4,"expectedRows":50000,"sourceRowEnd":200000,"through":"2026-12-18T00:00:00.0000000\u002B00:00","boundary":{"lastUpdateTime":"2026-12-17T00:00:00+00:00","lastSequence":99,"updatedAtUtc":"2026-12-18T00:00:00+00:00","schemaFingerprint":null,"acknowledgeAfterSequence":null,"initialFloor":null},"temporaryPartition":"lw_tmp_20261218"},"attempt":2,"stage":"Verified","source":"LoadStateQuery","observedAtUtc":"2026-12-18T09:00:00+00:00","remoteState":"VISIBLE","transactionId":"264","rows":{"loadedRows":50000,"filteredRows":0,"totalRows":50000,"unselectedRows":0},"firstErrorRef":"evt-0001","formatVersion":1}""";

    private const string RecoveryDecisionWebJson =
        """{"nextAction":"Recheck","reasonCode":"dispatch_unknown","recheckAfterUtc":"2026-12-18T09:05:00+00:00","prohibitions":"Resend, AdvanceWatermark, AcknowledgeSourceLog, PurgeSourceLog, RefreshDownstream, ReplaceTargetPartition","manualReviewRequired":true,"manualReviewCode":"visible_count_unverified","evidenceVersion":7,"formatVersion":1}""";

    private const string DiagnosticEventWebJson =
        """{"eventId":"evt-0001","occurredAtUtc":"2026-12-18T09:00:00+00:00","stage":"QueryState","errorCategory":"Timeout","projectName":"proj-a","pipelineId":"orders-01","runId":"run-01","splitId":"split-4","label":"lw_0123456789abcdef0123456789abcdef_0123456789abcdef_4_0123456789abcdef","attempt":2,"transactionId":"264","durationMs":1000.5,"errorCode":"state_query_timeout","summary":"state query timed out; node=be-node-1","retryReason":"bounded_recheck","cancelReason":"user_cancelled","nodeCode":"be-node-1","httpStatus":504,"remoteState":"UNKNOWN","compression":"None","loadBytes":123456,"rows":{"loadedRows":null,"filteredRows":null,"totalRows":null,"unselectedRows":null},"exceptionType":"TimeoutException","formatVersion":1}""";

    private const string MappingDecisionWebJson =
        """{"sourceColumn":"LEAK_RATE","nativeType":"NUMBER","precision":null,"scale":20,"targetType":"DECIMAL(38,20)","ruleSource":"ExplicitConfig","isLossy":true,"confirmationReason":"unconstrained_number_value_range_not_proven","fingerprint":"sha256:map-LEAK_RATE-01","targetCanonicalType":"Decimal","formatVersion":1}""";

    [Fact]
    public void FrozenJsonSamples_RoundTripExactly_InBothSerializerProfiles()
    {
        Assert.Equal(BatchEvidenceWebJson, JsonSerializer.Serialize(Evidence(), s_web));
        Assert.Equal(RecoveryDecisionWebJson, JsonSerializer.Serialize(Decision(), s_web));
        Assert.Equal(DiagnosticEventWebJson, JsonSerializer.Serialize(Diagnostic(), s_web));
        Assert.Equal(MappingDecisionWebJson, JsonSerializer.Serialize(Mapping(), s_web));

        Assert.Equal(Evidence(), JsonSerializer.Deserialize<BatchEvidence>(BatchEvidenceWebJson, s_web));
        Assert.Equal(Decision(), JsonSerializer.Deserialize<RecoveryDecision>(RecoveryDecisionWebJson, s_web));
        Assert.Equal(Diagnostic(), JsonSerializer.Deserialize<DiagnosticEvent>(DiagnosticEventWebJson, s_web));
        Assert.Equal(Mapping(), JsonSerializer.Deserialize<MappingDecision>(MappingDecisionWebJson, s_web));

        // The legacy numeric-enum profile (used by the default JsonSerializer settings for SQLite state)
        // must round-trip too. Only the encoding differs; values are identical.
        Assert.Equal(Evidence(), RoundTrip(Evidence(), s_default));
        Assert.Equal(Decision(), RoundTrip(Decision(), s_default));
        Assert.Equal(Diagnostic(), RoundTrip(Diagnostic(), s_default));
        Assert.Equal(Mapping(), RoundTrip(Mapping(), s_default));
    }

    [Fact]
    public void OptionalFields_DefaultToNull_AndNullIsDifferentFromZero()
    {
        var minimal = new BatchEvidence
        {
            ProjectName = "proj-a",
            PipelineId = "orders-01",
            MappingHash = "map-hash-01",
            TargetKey = "target-key-01",
            TargetInstance = "doris-a",
            TargetDatabase = "ods_mfg",
            TargetTable = "ods_mes_work_order",
            Label = "lw_label",
            Digest = "digest",
            Range = new BatchRange { Split = "split-4", Ordinal = 1, ExpectedRows = 10 },
            Attempt = 1,
            Stage = BatchEvidenceStage.Observed,
            Source = BatchEvidenceSource.LocalJournal,
            ObservedAtUtc = DateTimeOffset.UnixEpoch
        };

        Assert.Null(minimal.RemoteState);
        Assert.Null(minimal.TransactionId);
        Assert.Null(minimal.Rows);
        Assert.Null(minimal.FirstErrorRef);
        Assert.Equal(1, minimal.FormatVersion);
        Assert.Null(minimal.Range.SourceRowEnd);
        Assert.Null(minimal.Range.Boundary);

        var counts = new BatchRowCounts { LoadedRows = 0 };
        Assert.Equal(0L, counts.LoadedRows);
        Assert.Null(counts.FilteredRows);
        Assert.Null(counts.TotalRows);
        Assert.Null(counts.UnselectedRows);

        var decision = new RecoveryDecision { NextAction = RecoveryNextAction.None, ReasonCode = "no_open_work" };
        Assert.Equal(RecoveryProhibition.None, decision.Prohibitions);
        Assert.False(decision.ManualReviewRequired);
        Assert.Null(decision.ManualReviewCode);
        Assert.Null(decision.RecheckAfterUtc);
        Assert.Null(decision.EvidenceVersion);
        Assert.Equal(1, decision.FormatVersion);

        var diagnostic = new DiagnosticEvent
        {
            EventId = "evt-1",
            OccurredAtUtc = DateTimeOffset.UnixEpoch,
            Stage = DiagnosticStage.Request
        };
        Assert.Equal(DiagnosticErrorCategory.None, diagnostic.ErrorCategory);
        Assert.Null(diagnostic.DurationMs);
        Assert.Null(diagnostic.Summary);
        Assert.Null(diagnostic.RetryReason);
        Assert.Null(diagnostic.CancelReason);
        Assert.Equal(1, diagnostic.FormatVersion);

        var mapping = new MappingDecision
        {
            SourceColumn = "COL",
            NativeType = "NUMBER",
            TargetType = "DECIMAL(38,20)",
            IsLossy = false,
            Fingerprint = "fp-1"
        };
        Assert.Null(mapping.Precision);
        Assert.Null(mapping.Scale);
        Assert.Equal(MappingRuleSource.Unspecified, mapping.RuleSource);
        Assert.Null(mapping.ConfirmationReason);
        Assert.Null(mapping.TargetCanonicalType);
        Assert.Equal(1, mapping.FormatVersion);
    }

    [Fact]
    public void MissingOptionalFields_DeserializeAsNull_AndUnknownFieldsAreIgnored()
    {
        var node = JsonNode.Parse(BatchEvidenceWebJson)!.AsObject();
        foreach (var name in new[] { "remoteState", "transactionId", "rows", "firstErrorRef" })
            Assert.True(node.Remove(name), name);
        node["futureField"] = "ignored";
        node["futureObject"] = new JsonObject { ["nested"] = 1 };
        var range = node["range"]!.AsObject();
        range["futureRangeField"] = true;

        var evidence = JsonSerializer.Deserialize<BatchEvidence>(node.ToJsonString(), s_web)!;
        Assert.Null(evidence.RemoteState);
        Assert.Null(evidence.TransactionId);
        Assert.Null(evidence.Rows);
        Assert.Null(evidence.FirstErrorRef);
        Assert.Equal(Evidence().Range with { }, evidence.Range);
        Assert.Equal(BatchEvidenceStage.Verified, evidence.Stage);

        var decisionNode = JsonNode.Parse(RecoveryDecisionWebJson)!.AsObject();
        decisionNode.Remove("recheckAfterUtc");
        decisionNode.Remove("manualReviewCode");
        decisionNode.Remove("evidenceVersion");
        decisionNode["unknown"] = 42;
        var decision = JsonSerializer.Deserialize<RecoveryDecision>(decisionNode.ToJsonString(), s_web)!;
        Assert.Null(decision.RecheckAfterUtc);
        Assert.Null(decision.ManualReviewCode);
        Assert.Null(decision.EvidenceVersion);
        Assert.Equal(RecoveryNextAction.Recheck, decision.NextAction);
    }

    [Fact]
    public void UnknownEnumName_FailsClosed_WhileUnknownNumericValue_IsPreservedButNotDefined()
    {
        var node = JsonNode.Parse(BatchEvidenceWebJson)!.AsObject();
        node["stage"] = "FutureStage";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<BatchEvidence>(node.ToJsonString(), s_web));

        var mappingNode = JsonNode.Parse(MappingDecisionWebJson)!.AsObject();
        mappingNode["ruleSource"] = "FutureRule";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<MappingDecision>(mappingNode.ToJsonString(), s_web));

        var future = Evidence() with { Stage = (BatchEvidenceStage)999 };
        var json = JsonSerializer.Serialize(future, s_default);
        var back = JsonSerializer.Deserialize<BatchEvidence>(json, s_default)!;
        Assert.Equal((BatchEvidenceStage)999, back.Stage);
        Assert.False(Enum.IsDefined(back.Stage));

        var futureDecision = Decision() with { NextAction = (RecoveryNextAction)999 };
        Assert.Equal(futureDecision, RoundTrip(futureDecision, s_default));
        Assert.False(Enum.IsDefined(futureDecision.NextAction));
    }

    [Fact]
    public void LegacyEnums_KeepTheirOriginalNumericValues()
    {
        Assert.Equal(0, (int)BatchStage.Prepared);
        Assert.Equal(1, (int)BatchStage.Dispatched);
        Assert.Equal(2, (int)BatchStage.Verified);
        Assert.Equal(3, (int)BatchStage.Failed);
        Assert.Equal(0, (int)LoadState.Pending);
        Assert.Equal(1, (int)LoadState.Failed);
        Assert.Equal(2, (int)LoadState.Committed);
        Assert.Equal(3, (int)LoadState.Visible);
        Assert.Equal(0, (int)CompressionKind.None);
        Assert.Equal(1, (int)CompressionKind.Gzip);
        Assert.Equal(2, (int)CompressionKind.Zstd);
        Assert.Equal(0, (int)InitializationMode.RequireFull);
        Assert.Equal(1, (int)InitializationMode.FromTime);
        Assert.Equal(2, (int)InitializationMode.FromNow);
        Assert.Equal(3, (int)InitializationMode.FromSequence);
        Assert.Equal(0, (int)OperationState.Waiting);
        Assert.Equal(1, (int)OperationState.Submitted);
        Assert.Equal(2, (int)OperationState.Manual);
        Assert.Equal(3, (int)OperationState.Replacing);
        Assert.Equal(4, (int)OperationState.Completed);
    }

    [Fact]
    public void BatchEvidenceStage_IsNotTheLocalBatchStage_NorTheRawRemoteState()
    {
        Assert.NotEqual(typeof(BatchStage), typeof(BatchEvidence).GetProperty(nameof(BatchEvidence.Stage))!.PropertyType);
        Assert.Equal(typeof(BatchEvidenceStage), typeof(BatchEvidence).GetProperty(nameof(BatchEvidence.Stage))!.PropertyType);
        Assert.Equal(typeof(string), typeof(BatchEvidence).GetProperty(nameof(BatchEvidence.RemoteState))!.PropertyType);
        Assert.Equal(typeof(BatchStage), typeof(TransferBatch).GetProperty(nameof(TransferBatch.Stage))!.PropertyType);
        Assert.False(typeof(BatchEvidenceStage).IsEnum && Enum.GetNames<BatchEvidenceStage>().SequenceEqual(Enum.GetNames<BatchStage>()));
    }

    [Fact]
    public void LegacyRecords_KeepTheirPositionalConstructors()
    {
        Assert.Equal(
            ["Label", "RunId", "Mode", "Split", "Ordinal", "Digest", "ExpectedRows", "TemporaryPartition", "Boundary", "Stage", "Receipt"],
            typeof(TransferBatch).GetConstructors().Single().GetParameters().Select(p => p.Name));
        Assert.Equal(
            ["Label", "Status", "LoadedRows", "FilteredRows", "LoadBytes", "Message", "Confirmation", "ExistingJobStatus",
                "ConfirmedBy", "TotalRows", "UnselectedRows", "TargetTable"],
            typeof(StreamLoadResult).GetConstructors().Single().GetParameters().Select(p => p.Name));
        Assert.Equal(
            ["Label", "TargetTable", "State", "LoadedRows", "FilteredRows", "TotalRows", "UnselectedRows", "TransactionId",
                "Code", "FormatVersion"],
            typeof(LetheWake.Contracts.Plugins.V1.WriteReceipt).GetConstructors().Single().GetParameters().Select(p => p.Name));
        Assert.Equal(
            ["ProjectName", "PipelineId", "MappingHash", "TargetKey", "TableName"],
            typeof(PipelineIdentity).GetConstructors().Single().GetParameters().Select(p => p.Name));
        Assert.Equal(
            ["LastUpdateTime", "LastSequence", "UpdatedAtUtc", "SchemaFingerprint", "AcknowledgeAfterSequence", "InitialFloor"],
            typeof(SyncWatermark).GetConstructors().Single().GetParameters().Select(p => p.Name));

        // Existing append-only init properties stay present on the legacy records.
        foreach (var name in new[] { "Binding", "LayoutHash", "Through", "DecisionDigest", "SourceRowEnd", "Evidence", "FormatVersion" })
            Assert.NotNull(typeof(TransferBatch).GetProperty(name));
        foreach (var name in new[] { "Binding", "FormatVersion", "SourceRows" })
            Assert.NotNull(typeof(PendingOperation).GetProperty(name));
    }

    [Fact]
    public void RecordEquality_IsValueBased_ForTheFrozenDtos()
    {
        Assert.Equal(Evidence(), Evidence());
        Assert.Equal(Evidence().GetHashCode(), Evidence().GetHashCode());
        Assert.NotEqual(Evidence(), Evidence() with { TransactionId = null });
        Assert.NotEqual(Evidence(), Evidence() with { Range = Evidence().Range with { Ordinal = 5 } });
        Assert.Equal(Decision(), Decision());
        Assert.NotEqual(Decision(), Decision() with { Prohibitions = RecoveryProhibition.Resend });
        Assert.Equal(Diagnostic(), Diagnostic());
        Assert.NotEqual(Diagnostic(), Diagnostic() with { Stage = DiagnosticStage.Response });
        Assert.Equal(Mapping(), Mapping());
        Assert.NotEqual(Mapping(), Mapping() with { IsLossy = false });
    }

    [Fact]
    public void RequiredIdentityFields_AreNotSilentlyDefaultedOnDeserialize()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<BatchEvidence>("""{"projectName":"only-name"}""", s_web));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<RecoveryDecision>("{}", s_web));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<DiagnosticEvent>("{}", s_web));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<MappingDecision>("{}", s_web));

        var nullStage = JsonNode.Parse(BatchEvidenceWebJson)!.AsObject();
        nullStage["stage"] = null;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<BatchEvidence>(nullStage.ToJsonString(), s_web));
        // `required` enforces property presence, not non-null for reference-typed members: with the
        // default options a present-but-null string survives (and is invalid evidence). Consumers must
        // validate non-empty identity fields, or deserialize with RespectNullableAnnotations = true.
        var nullLabel = JsonNode.Parse(BatchEvidenceWebJson)!.AsObject();
        nullLabel["label"] = null;
        Assert.Null(JsonSerializer.Deserialize<BatchEvidence>(nullLabel.ToJsonString(), s_web)!.Label);
        var strict = new JsonSerializerOptions(s_web) { RespectNullableAnnotations = true };
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<BatchEvidence>(nullLabel.ToJsonString(), strict));
    }

    [Fact]
    public async Task EvidenceStore_IsAppendOnly_PreservesOrder_AndSeparatesAttempts()
    {
        var store = new InMemoryBatchEvidenceStore();
        var observed = Evidence() with
        {
            Stage = BatchEvidenceStage.Observed, RemoteState = "UNKNOWN", TransactionId = null, Rows = null, FirstErrorRef = null
        };
        var verified = Evidence() with { Stage = BatchEvidenceStage.Verified };
        var secondAttempt = Evidence() with { Attempt = 3, Stage = BatchEvidenceStage.Observed, TransactionId = "265" };
        var otherLabel = Evidence() with { Label = "lw_other", Attempt = 1 };

        await store.AppendAsync(observed, default);
        await store.AppendAsync(verified, default);
        await store.AppendAsync(secondAttempt, default);
        await store.AppendAsync(otherLabel, default);

        var list = await store.ListByLabelAsync(observed.ProjectName, observed.PipelineId, observed.Label, default);
        Assert.Equal([observed, verified, secondAttempt], list);
        Assert.Equal("UNKNOWN", list[0].RemoteState);
        Assert.Equal(BatchEvidenceStage.Observed, list[0].Stage);
        Assert.Equal(BatchEvidenceStage.Verified, list[1].Stage);
        Assert.Equal([observed, verified, secondAttempt, otherLabel],
            await store.ListByPipelineAsync(observed.ProjectName, observed.PipelineId, default));
        Assert.Empty(await store.ListByLabelAsync("other-project", observed.PipelineId, observed.Label, default));

        // Returned lists are snapshots, not views over the live store.
        var snapshot = (BatchEvidence[])(await store.ListByLabelAsync(observed.ProjectName, observed.PipelineId, observed.Label, default));
        snapshot[0] = snapshot[0] with { Stage = BatchEvidenceStage.Failed };
        Assert.Equal(BatchEvidenceStage.Observed,
            (await store.ListByLabelAsync(observed.ProjectName, observed.PipelineId, observed.Label, default))[0].Stage);

        // Later evidence (including a first-error reference) never rewrites the earlier record.
        var failed = observed with { Stage = BatchEvidenceStage.Failed, FirstErrorRef = "evt-first" };
        await store.AppendAsync(failed, default);
        var after = await store.ListByLabelAsync(observed.ProjectName, observed.PipelineId, observed.Label, default);
        Assert.Equal(4, after.Count);
        Assert.Null(after[0].FirstErrorRef);
        Assert.Equal("evt-first", after[^1].FirstErrorRef);
        Assert.Equal(BatchEvidenceStage.Observed, after[0].Stage);
        Assert.Equal(BatchEvidenceStage.Verified, after[1].Stage);
    }

    [Fact]
    public async Task EvidenceStore_HonoursCancellation()
    {
        var store = new InMemoryBatchEvidenceStore();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.AppendAsync(Evidence(), cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.ListByLabelAsync("p", "i", "l", cancelled.Token));
        Assert.Empty(store.Snapshot());
    }

    [Fact]
    public void DiagnosticSink_RecordsEventsInOrder_AndNeverMutatesThem()
    {
        var sink = new InMemoryDiagnosticEventSink();
        var first = Diagnostic();
        var followUp = Diagnostic() with
        {
            EventId = "evt-0002", Stage = DiagnosticStage.Persist, ErrorCategory = DiagnosticErrorCategory.None,
            Summary = null, RetryReason = null, CancelReason = null
        };
        sink.Record(first);
        sink.Record(followUp);

        Assert.Equal([first, followUp], sink.Snapshot());
        Assert.Equal("evt-0001", sink.Snapshot()[0].EventId);
        Assert.Equal(DiagnosticErrorCategory.Timeout, sink.Snapshot()[0].ErrorCategory);
        Assert.Equal("state query timed out; node=be-node-1", sink.Snapshot()[0].Summary);
        Assert.Null(sink.Snapshot()[1].Summary);
    }

    [Fact]
    public void BaselineZeroOverrideMappingHashes_AreUnchanged()
    {
        // Captured from main@39fad0e (baseline) before adding the W0 contract files:
        // artifacts/w0-20261218-01/I/baseline-mapping-hashes.txt. Q owns the authoritative
        // v1.0.0 golden set; these guard the zero-override TablePlan path against accidental change.
        var config = GoldenConfig();
        var table = config.Tables[0];
        Assert.Equal("3b5acd5cefcd6e5b5a59813cc099bbe2f12112b4a43ea4fc6621689f32af9863",
            TablePlan.Create(config, table).MappingHash);
        Assert.Equal("31b2e6a2c4ab74f460b4fa28a3cb0913e95772783db5fe47e28dbe05d382a18a",
            TablePlan.Create(config, table with { Columns = [], PrimaryKeys = [], PartitionColumn = null, UpdateTimeColumn = null }).MappingHash);
        Assert.Equal("20d67009f2aa46f767122357ee46545349de8c2b7375582e0b99ef155a611c1d",
            TablePlan.Create(config, table with { SourceSchema = "MES" }).MappingHash);
        Assert.Equal("b8f11e677a413225db37a153cd89dd718020f8caa0b7750b94f825df7103e3ce",
            TablePlan.Create(config with { Doris = config.Doris with { ClusterId = "cluster-a" } }, table).MappingHash);
        Assert.Equal("91b06766d73284e2bf17d72315a996c6d2117ecf323f4ba28c2dab3cf4972b12",
            TablePlan.Create(config, table with
            {
                IncrementalStrategy = IncrementalStrategy.OracleMlog,
                OracleMlogTable = "MLOG$_WORK_ORDER",
                DedicatedOracleMlog = true,
                UpdateTimeColumn = null
            }).MappingHash);
        Assert.Equal("291d0e16b948d911cc6e93c709348e72ea03ddba3abfa7c2711cd8b2f38db38a",
            TablePlan.Create(config, table with { PartitionColumn = null }).MappingHash);
        Assert.Equal("3b5acd5cefcd6e5b5a59813cc099bbe2f12112b4a43ea4fc6621689f32af9863",
            TablePlan.Create(config, table with { PipelineId = "orders-01" }).MappingHash);
    }

    [Fact]
    public void BaselineTargetKey_IsUnchanged()
    {
        var config = GoldenConfig();
        Assert.Equal("e00546af474e9f923017d2d3934266bd3ee97c04d67b14f85d4cd0dfefa12c68",
            TablePlan.Create(config, config.Tables[0]).TargetKey);
        Assert.Equal("18e9523c73cf56dce7480ad19ad9d738e2c3fe5d2a3ed568d0cce94ef7aa0070",
            TablePlan.Create(config with { Doris = config.Doris with { ClusterId = "cluster-a" } }, config.Tables[0]).TargetKey);
    }

    private static T RoundTrip<T>(T value, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, options), options)!;

    private static BatchEvidence Evidence() => new()
    {
        ProjectName = "proj-a",
        PipelineId = "orders-01",
        MappingHash = "map-hash-01",
        TargetKey = "target-key-01",
        TargetInstance = "doris-a",
        TargetDatabase = "ods_mfg",
        TargetTable = "ods_mes_work_order",
        Label = "lw_0123456789abcdef0123456789abcdef_0123456789abcdef_4_0123456789abcdef",
        Digest = "3b5acd5cefcd6e5b5a59813cc099bbe2f12112b4a43ea4fc6621689f32af9863",
        Range = new BatchRange
        {
            Split = "split-4",
            Ordinal = 4,
            ExpectedRows = 50000,
            SourceRowEnd = 200000,
            Through = "2026-12-18T00:00:00.0000000+00:00",
            Boundary = new SyncWatermark(new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero), 99,
                new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero)),
            TemporaryPartition = "lw_tmp_20261218"
        },
        Attempt = 2,
        Stage = BatchEvidenceStage.Verified,
        Source = BatchEvidenceSource.LoadStateQuery,
        ObservedAtUtc = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero),
        RemoteState = "VISIBLE",
        TransactionId = "264",
        Rows = new BatchRowCounts { LoadedRows = 50000, FilteredRows = 0, TotalRows = 50000, UnselectedRows = 0 },
        FirstErrorRef = "evt-0001"
    };

    private static RecoveryDecision Decision() => new()
    {
        NextAction = RecoveryNextAction.Recheck,
        ReasonCode = "dispatch_unknown",
        RecheckAfterUtc = new DateTimeOffset(2026, 12, 18, 9, 5, 0, TimeSpan.Zero),
        Prohibitions = RecoveryProhibition.Resend | RecoveryProhibition.AdvanceWatermark |
                        RecoveryProhibition.AcknowledgeSourceLog | RecoveryProhibition.PurgeSourceLog |
                        RecoveryProhibition.RefreshDownstream | RecoveryProhibition.ReplaceTargetPartition,
        ManualReviewRequired = true,
        ManualReviewCode = "visible_count_unverified",
        EvidenceVersion = 7
    };

    private static DiagnosticEvent Diagnostic() => new()
    {
        EventId = "evt-0001",
        OccurredAtUtc = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero),
        Stage = DiagnosticStage.QueryState,
        ErrorCategory = DiagnosticErrorCategory.Timeout,
        ProjectName = "proj-a",
        PipelineId = "orders-01",
        RunId = "run-01",
        SplitId = "split-4",
        Label = "lw_0123456789abcdef0123456789abcdef_0123456789abcdef_4_0123456789abcdef",
        Attempt = 2,
        TransactionId = "264",
        DurationMs = 1000.5,
        ErrorCode = "state_query_timeout",
        Summary = "state query timed out; node=be-node-1",
        RetryReason = "bounded_recheck",
        CancelReason = "user_cancelled",
        NodeCode = "be-node-1",
        HttpStatus = 504,
        RemoteState = "UNKNOWN",
        Compression = CompressionKind.None,
        LoadBytes = 123456,
        Rows = new BatchRowCounts { LoadedRows = null, FilteredRows = null },
        ExceptionType = "TimeoutException"
    };

    private static MappingDecision Mapping() => new()
    {
        SourceColumn = "LEAK_RATE",
        NativeType = "NUMBER",
        Precision = null,
        Scale = 20,
        TargetType = "DECIMAL(38,20)",
        RuleSource = MappingRuleSource.ExplicitConfig,
        IsLossy = true,
        ConfirmationReason = "unconstrained_number_value_range_not_proven",
        Fingerprint = "sha256:map-LEAK_RATE-01",
        TargetCanonicalType = CanonicalType.Decimal
    };

    private static LetheWakeConfig GoldenConfig() => new()
    {
        ProjectName = "test-proj",
        StateDbPath = "state.db",
        Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
        {
            ["mes_oracle"] = new SourceConnectionConfig { Kind = SourceKind.Oracle }
        },
        Doris = new DorisSinkConfig
        {
            Database = "ods_mfg",
            Compression = CompressionKind.Zstd
        },
        Inspection = new InspectionConfig
        {
            HotWindowDays = 3,
            AutoHealOnMismatch = true,
            RefreshMvAfterHeal = true
        },
        Tables =
        [
            new TableSyncConfig
            {
                Name = "mes_work_order",
                SourceName = "mes_oracle",
                SourceTable = "WORK_ORDER",
                TargetTable = "ods_mes_work_order",
                Columns = ["ORDER_ID", "QTY", "CREATE_TIME", "UPDATE_TIME"],
                PrimaryKeys = ["ORDER_ID"],
                PartitionColumn = "CREATE_TIME",
                UpdateTimeColumn = "UPDATE_TIME",
                Parallelism = 2,
                BatchRowCount = 2,
                DownstreamMaterializedViews = ["dws_mes_order_wide"]
            }
        ]
    };
}