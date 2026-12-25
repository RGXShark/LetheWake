using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;
using LetheWake.Host.Web;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W3-07 offline tests: run-level first-error pinning, stage-sample percentile honesty, project
/// isolation, bounded retention/eviction, recursive redaction of decoys (including nested exception
/// chains and local paths) and the guarantee that diagnostics failures never alter business results.
/// </summary>
public sealed class W308DRunDiagnosticsTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static RunDiagnosticSummary Initial(string runId, string project = "W3DB_6v3_alpha",
        string table = "orders_sync", SyncMode mode = SyncMode.Incremental, DateTimeOffset? started = null) => new()
    {
        RunId = runId,
        ProjectName = project,
        TableName = table,
        PipelineId = table,
        Mode = mode,
        StartedAtUtc = started ?? BaseTime
    };

    private static DiagnosticEvent Event(string id, DateTimeOffset at,
        DiagnosticStage stage = DiagnosticStage.Response,
        DiagnosticErrorCategory category = DiagnosticErrorCategory.None,
        string? code = null, string? summary = null) => new()
    {
        EventId = id,
        OccurredAtUtc = at,
        Stage = stage,
        ErrorCategory = category,
        ErrorCode = code,
        Summary = summary
    };

    [Fact]
    public void FirstPutFailure_IsPinned_AndFollowUpSuccessNeverOverwritesIt()
    {
        var collector = new RunDiagnosticsCollector();
        var runId = "run-" + Guid.NewGuid().ToString("N");
        var started = BaseTime;
        var firstAt = started.AddSeconds(1);
        var followAt = firstAt.AddSeconds(1);

        using (var lease = RunDiagnosticsScope.Begin(collector, Initial(runId, started: started)))
        {
            RunDiagnosticsScope.RecordEvent(new DiagnosticEvent
            {
                EventId = "evt-first-put",
                OccurredAtUtc = firstAt,
                Stage = DiagnosticStage.Response,
                ErrorCategory = DiagnosticErrorCategory.Timeout,
                ErrorCode = "load_put_timeout",
                Summary = "code=load_put_timeout; state=UNKNOWN; http=504",
                RemoteState = "UNKNOWN",
                Label = "orders_sync__inc__0001",
                Attempt = 1
            });
            RunDiagnosticsScope.RecordEvent(new DiagnosticEvent
            {
                EventId = "evt-recheck-success",
                OccurredAtUtc = followAt,
                Stage = DiagnosticStage.QueryState,
                ErrorCategory = DiagnosticErrorCategory.None,
                Summary = "state=UNKNOWN",
                RemoteState = "success",
                Attempt = 1
            });
            lease.Complete(lease.Initial with
            {
                FinishedAtUtc = followAt.AddMilliseconds(100),
                Succeeded = false,
                FirstErrorCode = "load_put_timeout",
                FirstErrorCategory = DiagnosticErrorCategory.Timeout,
                FirstErrorSummary = "load_put_timeout: load put failed",
                FirstErrorAtUtc = started.AddSeconds(2)
            });
        }

        var completed = collector.GetRun(runId);
        Assert.NotNull(completed);
        Assert.Equal("load_put_timeout", completed!.FirstErrorCode);
        Assert.Equal(DiagnosticErrorCategory.Timeout, completed.FirstErrorCategory);
        Assert.Equal(firstAt, completed.FirstErrorAtUtc!.Value);
        Assert.Equal("code=load_put_timeout; state=UNKNOWN; http=504", completed.FirstErrorSummary);
        Assert.Equal(2, completed.Events.Count);
        Assert.Equal("evt-first-put", completed.Events[0].EventId);
        Assert.Equal("evt-recheck-success", completed.Events[1].EventId);
        Assert.Null(completed.Events[1].ErrorCode);
        Assert.Equal(DiagnosticErrorCategory.None, completed.Events[1].ErrorCategory);
        Assert.Equal("success", completed.Events[1].RemoteState);

        // A later success completion and a later success event must only append to the timeline.
        var lateAt = followAt.AddSeconds(1);
        collector.RecordEvent(runId, new DiagnosticEvent
        {
            EventId = "evt-late-success",
            OccurredAtUtc = lateAt,
            Stage = DiagnosticStage.QueryState,
            ErrorCategory = DiagnosticErrorCategory.None,
            Summary = "msg=success"
        });
        var afterSuccess = collector.CompleteRun(Initial(runId, started: started) with
        {
            FinishedAtUtc = lateAt,
            Succeeded = true
        });

        Assert.NotNull(afterSuccess);
        Assert.True(afterSuccess!.Succeeded);
        Assert.Equal("load_put_timeout", afterSuccess.FirstErrorCode);
        Assert.Equal(DiagnosticErrorCategory.Timeout, afterSuccess.FirstErrorCategory);
        Assert.Equal(firstAt, afterSuccess.FirstErrorAtUtc!.Value);
        Assert.Equal("code=load_put_timeout; state=UNKNOWN; http=504", afterSuccess.FirstErrorSummary);
        Assert.DoesNotContain("success", afterSuccess.FirstErrorSummary!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, afterSuccess.Events.Count);
        Assert.Equal("evt-late-success", afterSuccess.Events[2].EventId);
        Assert.Equal("load_put_timeout", collector.GetRun(runId)!.FirstErrorCode);
    }

    [Fact]
    public void StageSamples_UseNearestRank_AndUncollectedStagesStayNull()
    {
        var collector = new RunDiagnosticsCollector(new FixedTimeProvider(BaseTime.AddHours(1)));
        var runId = "run-" + Guid.NewGuid().ToString("N");
        var started = BaseTime;
        using (var lease = RunDiagnosticsScope.Begin(collector, Initial(runId, started: started)))
        {
            foreach (var duration in new[] { 10d, 20d, 30d })
            {
                RunDiagnosticsScope.RecordStage(new RunStageSample
                {
                    Stage = RunStageKind.Read, DurationMs = duration, Rows = 100
                });
            }

            foreach (var duration in new[] { 5d, 15d })
            {
                RunDiagnosticsScope.RecordStage(new RunStageSample
                {
                    Stage = RunStageKind.Encode, DurationMs = duration, RawBytes = 2048
                });
            }

            RunDiagnosticsScope.RecordStage(new RunStageSample
            {
                Stage = RunStageKind.Upload, DurationMs = 200
            });
            foreach (var duration in new[] { 1d, 2d, 3d, 4d })
            {
                RunDiagnosticsScope.RecordStage(new RunStageSample
                {
                    Stage = RunStageKind.Confirm, DurationMs = duration
                });
            }

            lease.Complete(lease.Initial with
            {
                FinishedAtUtc = started.AddMilliseconds(500),
                Succeeded = true
            });
        }

        var run = collector.GetRun(runId);
        Assert.NotNull(run);
        Assert.Equal(7, run!.StageSummaries.Count);

        var read = run.StageSummaries.Single(stage => stage.Stage == RunStageKind.Read);
        Assert.True(read.Collected);
        Assert.Equal(3, read.SampleCount);
        Assert.Equal(60d, read.TotalDurationMs!.Value);
        Assert.Equal(20d, read.P50Ms!.Value);
        Assert.Equal(30d, read.P95Ms!.Value);
        Assert.Equal(30d, read.P99Ms!.Value);

        var encode = run.StageSummaries.Single(stage => stage.Stage == RunStageKind.Encode);
        Assert.True(encode.Collected);
        Assert.Equal(2, encode.SampleCount);
        Assert.Equal(20d, encode.TotalDurationMs!.Value);
        Assert.Equal(5d, encode.P50Ms!.Value);
        Assert.Equal(15d, encode.P95Ms!.Value);
        Assert.Equal(15d, encode.P99Ms!.Value);

        var upload = run.StageSummaries.Single(stage => stage.Stage == RunStageKind.Upload);
        Assert.True(upload.Collected);
        Assert.Equal(1, upload.SampleCount);
        Assert.Equal(200d, upload.TotalDurationMs!.Value);
        Assert.Equal(200d, upload.P50Ms!.Value);

        var confirm = run.StageSummaries.Single(stage => stage.Stage == RunStageKind.Confirm);
        Assert.True(confirm.Collected);
        Assert.Equal(4, confirm.SampleCount);
        Assert.Equal(10d, confirm.TotalDurationMs!.Value);
        Assert.Equal(2d, confirm.P50Ms!.Value);
        Assert.Equal(4d, confirm.P95Ms!.Value);

        foreach (var kind in new[] { RunStageKind.Compress, RunStageKind.QueryState, RunStageKind.Persist })
        {
            var missing = run.StageSummaries.Single(stage => stage.Stage == kind);
            Assert.False(missing.Collected);
            Assert.Equal(0, missing.SampleCount);
            Assert.Null(missing.TotalDurationMs);
            Assert.Null(missing.P50Ms);
            Assert.Null(missing.P95Ms);
            Assert.Null(missing.P99Ms);
        }

        // Parallel stage durations are independent aggregates; wall clock is never their sum.
        var stageTotal = run.StageSummaries.Sum(stage => stage.TotalDurationMs ?? 0d);
        Assert.Equal(290d, stageTotal);
        var detail = RunDiagnosticsExporter.DescribeRun(run, started.AddSeconds(1));
        Assert.Equal(500d, detail["wallClockMs"]!.GetValue<double>());
        Assert.NotEqual(stageTotal, detail["wallClockMs"]!.GetValue<double>());
        Assert.Equal("nearest_rank", detail["methodology"]!.GetValue<string>());
        Assert.Equal(500d, detail["windowEndUtc"]!.GetValue<DateTimeOffset>()
            .Subtract(detail["windowStartUtc"]!.GetValue<DateTimeOffset>()).TotalMilliseconds);
        Assert.NotNull(detail["windowStartUtc"]);
        Assert.NotNull(detail["windowEndUtc"]);

        var stageNodes = detail["stageSummaries"]!.AsArray();
        var readNode = stageNodes.Single(node =>
            node!["stage"]!.GetValue<string>() == "Read")!.AsObject();
        Assert.Equal(3, readNode["sampleCount"]!.GetValue<int>());
        Assert.Equal("nearest_rank", readNode["methodology"]!.GetValue<string>());
        Assert.NotNull(readNode["windowStartUtc"]);
        Assert.NotNull(readNode["windowEndUtc"]);

        var compressNode = stageNodes.Single(node =>
            node!["stage"]!.GetValue<string>() == "Compress")!.AsObject();
        Assert.False(compressNode["collected"]!.GetValue<bool>());
        Assert.Equal(0, compressNode["sampleCount"]!.GetValue<int>());
        Assert.Null(compressNode["totalDurationMs"]);
        Assert.Null(compressNode["p50Ms"]);
        Assert.Null(compressNode["p95Ms"]);
        Assert.Null(compressNode["p99Ms"]);
        Assert.Equal(4d, RunDiagnosticsCollector.NearestRank([1d, 2d, 3d, 4d], 95));
    }

    [Fact]
    public void ParallelProjects_AreStrictlyIsolated_InListsMetricsAndExports()
    {
        var clock = new FixedTimeProvider(BaseTime.AddHours(4));
        var collector = new RunDiagnosticsCollector(clock);
        var a1 = "run-a1-" + Guid.NewGuid().ToString("N")[..8];
        var a2 = "run-a2-" + Guid.NewGuid().ToString("N")[..8];
        var b1 = "run-b1-" + Guid.NewGuid().ToString("N")[..8];

        void AddRun(string id, string project, string table, DateTimeOffset started, double readMs, string? errorCode)
        {
            collector.BeginRun(Initial(id, project, table, started: started));
            collector.RecordStage(id, new RunStageSample { Stage = RunStageKind.Read, DurationMs = readMs });
            if (errorCode is not null)
            {
                collector.RecordEvent(id, new DiagnosticEvent
                {
                    EventId = "evt-" + id,
                    OccurredAtUtc = started.AddMilliseconds(50),
                    Stage = DiagnosticStage.Response,
                    ErrorCategory = DiagnosticErrorCategory.Timeout,
                    ErrorCode = errorCode,
                    Summary = "code=" + errorCode
                });
            }

            collector.CompleteRun(Initial(id, project, table, started: started) with
            {
                FinishedAtUtc = started.AddMilliseconds(100),
                Succeeded = errorCode is null,
                FirstErrorCode = errorCode,
                FirstErrorCategory = errorCode is null ? null : DiagnosticErrorCategory.Timeout,
                FirstErrorSummary = errorCode is null ? null : errorCode + ": failed",
                FirstErrorAtUtc = errorCode is null ? null : started.AddMilliseconds(50)
            });
        }

        AddRun(a1, "W3DB_6v3_alpha", "orders_sync", BaseTime, 10, "load_put_timeout");
        AddRun(a2, "W3DB_6v3_alpha", "orders_sync", BaseTime.AddMinutes(5), 20, errorCode: null);
        AddRun(b1, "W3DB_6v3_beta", "orders_sync", BaseTime.AddMinutes(1), 999, "other_put_timeout");

        var runsA = collector.ListRuns("W3DB_6v3_alpha", 100);
        Assert.Equal(new[] { a2, a1 }, runsA.Select(run => run.RunId).ToArray());
        Assert.All(runsA, run => Assert.Equal("W3DB_6v3_alpha", run.ProjectName));
        var runsB = collector.ListRuns("W3DB_6v3_beta", 100);
        Assert.Equal(b1, Assert.Single(runsB).RunId);
        Assert.Empty(collector.ListRuns("proj-c", 100));
        Assert.Equal(3, collector.ListRuns(null, 100).Count);

        var metricsA = collector.GetMetricsSnapshot("W3DB_6v3_alpha");
        Assert.Equal(2, metricsA.TotalRuns);
        Assert.Equal(1, metricsA.SucceededRuns);
        Assert.Equal(1, metricsA.FailedRuns);
        Assert.Equal("process_memory_bounded", metricsA.RetentionScope);
        var readA = metricsA.StageSummaries.Single(stage => stage.Stage == RunStageKind.Read);
        Assert.Equal(2, readA.SampleCount);
        Assert.Equal(30d, readA.TotalDurationMs!.Value);
        Assert.Equal(10d, readA.P50Ms!.Value);
        Assert.Equal(20d, readA.P95Ms!.Value);

        var metricsB = collector.GetMetricsSnapshot("W3DB_6v3_beta");
        Assert.Equal(1, metricsB.TotalRuns);
        var readB = metricsB.StageSummaries.Single(stage => stage.Stage == RunStageKind.Read);
        Assert.Equal(999d, readB.TotalDurationMs!.Value);
        Assert.Equal(1, collector.GetMetricsSnapshot("W3DB_6v3_alpha", BaseTime.AddMinutes(1), null).TotalRuns);
        Assert.Equal(1, collector.GetMetricsSnapshot("W3DB_6v3_alpha", null, BaseTime.AddMinutes(1)).TotalRuns);

        var listA = RunDiagnosticsExporter.DescribeRuns(collector, "W3DB_6v3_alpha", null, 100, clock.GetUtcNow()).ToJsonString();
        Assert.Contains(a1, listA, StringComparison.Ordinal);
        Assert.Contains(a2, listA, StringComparison.Ordinal);
        Assert.DoesNotContain(b1, listA, StringComparison.Ordinal);
        Assert.DoesNotContain("W3DB_6v3_beta", listA, StringComparison.Ordinal);

        var metricsDoc = RunDiagnosticsExporter.DescribeMetrics(collector, "W3DB_6v3_alpha", null, null, clock.GetUtcNow());
        Assert.Equal(2, metricsDoc["totalRuns"]!.GetValue<int>());
        Assert.DoesNotContain(b1, metricsDoc.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal("nearest_rank", metricsDoc["methodology"]!.GetValue<string>());
        Assert.Equal("process_memory_bounded", metricsDoc["buffers"]!["retentionScope"]!.GetValue<string>());

        var options = new RunDiagnosticsExportOptions
        {
            MaxRuns = 10, MaxEvents = 100, MaxBytes = RunDiagnosticsExporter.DefaultMaxBytes, TimeoutMs = 5000
        };
        var exportA = RunDiagnosticsExporter.Export(collector, "W3DB_6v3_alpha", options, clock);
        Assert.True(exportA.Succeeded);
        Assert.Equal(exportA.Json, RunDiagnosticsExporter.Export(collector, "W3DB_6v3_alpha", options, clock).Json);
        Assert.Contains(a1, exportA.Json, StringComparison.Ordinal);
        Assert.Contains(a2, exportA.Json, StringComparison.Ordinal);
        Assert.DoesNotContain(b1, exportA.Json, StringComparison.Ordinal);
        Assert.DoesNotContain("W3DB_6v3_beta", exportA.Json, StringComparison.Ordinal);
        var doc = JsonNode.Parse(exportA.Json)!.AsObject();
        Assert.Equal(1, doc["schemaVersion"]!.GetValue<int>());
        Assert.Equal("W3DB_6v3_alpha", doc["projectName"]!.GetValue<string>());
        Assert.Equal(2, doc["counts"]!["includedRuns"]!.GetValue<int>());
        Assert.Equal("nearest_rank", doc["methodology"]!.GetValue<string>());
        var docRuns = doc["runs"]!.AsArray();
        Assert.Equal(2, docRuns.Count);
        Assert.Equal(a2, docRuns[0]!.AsObject()["runId"]!.GetValue<string>());
    }

    [Fact]
    public void SensitiveDecoys_AreScrubbedInRetainedRunPreviewAndExport()
    {
        const string bearer = "W3-SECRET-BEARER";
        const string password = "hunter2";
        const string urlToken = "W3-URL-TOKEN";
        const string exceptionToken = "W3-EXC-TOKEN";
        var clock = new FixedTimeProvider(BaseTime.AddHours(2));
        var collector = new RunDiagnosticsCollector(clock);
        var runId = "run-" + Guid.NewGuid().ToString("N");

        using (var lease = RunDiagnosticsScope.Begin(collector, Initial(runId, started: BaseTime)))
        {
            RunDiagnosticsScope.RecordEvent(new DiagnosticEvent
            {
                EventId = "evt-w3-decoy",
                OccurredAtUtc = BaseTime.AddSeconds(1),
                Stage = DiagnosticStage.Response,
                ErrorCategory = DiagnosticErrorCategory.Timeout,
                ErrorCode = "load_put_timeout",
                Summary = $"Authorization: Bearer {bearer}; password={password}; SELECT * FROM orders",
                RemoteState = $"https://doris.example/api?token={urlToken}&pwd={password}",
                Label = $"orders_sync__inc__0001; token={urlToken}",
                TransactionId = @"C:\Users\alice\secret\tx.bin",
                RetryReason = "/home/alice/.ssh/id_rsa",
                CancelReason = @"\\fileserver\share\secret.txt",
                NodeCode = "10.0.0.1:8030",
                ExceptionType = $"System.Exception: token={exceptionToken}",
                Attempt = 1
            });
            RunDiagnosticsScope.RecordEvent(new DiagnosticEvent
            {
                EventId = "evt-w3-follow",
                OccurredAtUtc = BaseTime.AddSeconds(1).AddMilliseconds(200),
                Stage = DiagnosticStage.QueryState,
                ErrorCategory = DiagnosticErrorCategory.None,
                Summary = "state=UNKNOWN",
                RemoteState = "success",
                Label = new string('L', 1000),
                TransactionId = new string('T', 1000)
            });
            lease.Complete(lease.Initial with
            {
                FinishedAtUtc = BaseTime.AddSeconds(2),
                Succeeded = false,
                FirstErrorCode = "load_put_timeout",
                FirstErrorCategory = DiagnosticErrorCategory.Timeout,
                FirstErrorAtUtc = BaseTime.AddSeconds(2),
                FirstErrorSummary = $"load_put_timeout: Authorization: Bearer {bearer}; password={password}; " +
                    $"Data Source=db.internal;User Id=oracle;Password={password}; SELECT * FROM secret_table; " +
                    "<html><body>row-body</body></html>; " + new string('Z', 2000)
            });
        }

        var run = collector.GetRun(runId);
        Assert.NotNull(run);
        Assert.Equal(2, run!.Events.Count);
        Assert.Equal("load_put_timeout", run.FirstErrorCode);
        Assert.Equal(DiagnosticErrorCategory.Timeout, run.FirstErrorCategory);
        Assert.Equal(BaseTime.AddSeconds(1), run.FirstErrorAtUtc!.Value);
        Assert.NotNull(run.FirstErrorSummary);
        Assert.True(run.FirstErrorSummary!.Length <= DiagnosticEventLimits.MaxSummaryLength);
        Assert.DoesNotContain("success", run.FirstErrorSummary, StringComparison.OrdinalIgnoreCase);

        var decoyEvent = run.Events.Single(item => item.EventId == "evt-w3-decoy");
        Assert.Null(decoyEvent.Summary);
        Assert.Null(decoyEvent.NodeCode);
        Assert.Null(decoyEvent.ExceptionType);
        Assert.True(decoyEvent.Label!.Length <= DiagnosticEventLimits.MaxLabelLength);
        Assert.True(decoyEvent.TransactionId!.Length <= DiagnosticEventLimits.MaxTransactionIdLength);
        Assert.True(decoyEvent.RemoteState!.Length <= DiagnosticEventLimits.MaxRemoteStateLength);
        Assert.True(decoyEvent.RetryReason!.Length <= DiagnosticEventLimits.MaxReasonCodeLength);
        Assert.True(decoyEvent.CancelReason!.Length <= DiagnosticEventLimits.MaxReasonCodeLength);
        var follow = run.Events.Single(item => item.EventId == "evt-w3-follow");
        Assert.True(follow.Label!.Length <= DiagnosticEventLimits.MaxLabelLength);
        Assert.True(follow.TransactionId!.Length <= DiagnosticEventLimits.MaxTransactionIdLength);
        Assert.Equal("success", follow.RemoteState);
        Assert.Null(follow.ErrorCode);

        var serializedRun = JsonSerializer.Serialize(run, new JsonSerializerOptions
        {
            Converters = { new JsonStringEnumConverter() }
        });
        var detailJson = RunDiagnosticsExporter.DescribeRun(run, BaseTime.AddHours(3)).ToJsonString();
        var export = RunDiagnosticsExporter.Export(collector, "W3DB_6v3_alpha",
            new RunDiagnosticsExportOptions { MaxEvents = 50 }, clock);
        Assert.True(export.Succeeded, export.ErrorCode);
        var exportJson = export.Json;

        string[] decoys =
        [
            bearer, password, urlToken, exceptionToken, "alice", "id_rsa", "fileserver", "secret_table",
            "secret.txt", "db.internal", "oracle", "10.0.0.1", "row-body"
        ];
        foreach (var decoy in decoys)
        {
            Assert.DoesNotContain(decoy, serializedRun, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(decoy, detailJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(decoy, exportJson, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("[redacted", exportJson, StringComparison.Ordinal);
        var exportDoc = JsonNode.Parse(exportJson)!.AsObject();
        Assert.Equal(1, exportDoc["schemaVersion"]!.GetValue<int>());
        Assert.Equal("process_memory_bounded", exportDoc["retentionScope"]!.GetValue<string>());
        Assert.Equal("nearest_rank", exportDoc["methodology"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("Authorization: Bearer W3DB_6v3_DECOY-BEARER", "W3DB_6v3_DECOY-BEARER")]
    [InlineData("Authorization: Basic W3DB_6v3_DECOY-BASIC", "W3DB_6v3_DECOY-BASIC")]
    [InlineData("password=W3DB_6v3_DECOY-PASSWORD", "W3DB_6v3_DECOY-PASSWORD")]
    [InlineData("token=W3DB_6v3_DECOY-TOKEN&pwd=W3DB_6v3_DECOY-PWD", "W3DB_6v3_DECOY-TOKEN")]
    [InlineData("https://doris.example/api?token=W3DB_6v3_DECOY-URL&pwd=W3DB_6v3_DECOY-PWD2", "W3DB_6v3_DECOY-URL")]
    [InlineData("Data Source=db.internal;User Id=mes;Password=W3DB_6v3_DECOY-CONN", "W3DB_6v3_DECOY-CONN")]
    [InlineData("SELECT id, name FROM orders WHERE name='W3DB_6v3_DECOY-SQL'", "W3DB_6v3_DECOY-SQL")]
    [InlineData("<html><body>W3DB_6v3_DECOY-BODY</body></html>", "W3DB_6v3_DECOY-BODY")]
    [InlineData("{\"ORDER_ID\":1,\"CUSTOMER\":\"W3DB_6v3_DECOY-JSON\"}", "W3DB_6v3_DECOY-JSON")]
    [InlineData("ORDER_ID=1 QTY=2 STATUS=W3DB_6v3_DECOY-ROW", "W3DB_6v3_DECOY-ROW")]
    [InlineData("C:\\Users\\alice\\W3DB_6v3_DECOY-WIN.txt", "W3DB_6v3_DECOY-WIN")]
    [InlineData("/home/alice/W3DB_6v3_DECOY-UNIX.txt", "W3DB_6v3_DECOY-UNIX")]
    [InlineData("\\\\fileserver\\share\\W3DB_6v3_DECOY-UNC.txt", "W3DB_6v3_DECOY-UNC")]
    public void RedactText_RemovesSensitiveDecoys(string raw, string secret)
    {
        var redacted = DiagnosticEventRedactor.RedactText(raw);
        Assert.NotNull(redacted);
        Assert.DoesNotContain(secret, redacted!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Redactor_PreservesWhitelistedSummary_AndTruncatesLongText()
    {
        const string safe = "code=load_put_timeout; state=UNKNOWN; node=be-node-1; http=504";
        Assert.Equal(safe, DiagnosticEventRedactor.RedactText(safe));
        var longText = DiagnosticEventRedactor.RedactText(new string('x', 5000));
        Assert.NotNull(longText);
        Assert.True(longText!.Length <= DiagnosticEventLimits.MaxExportTextLength);
    }

    [Fact]
    public void NestedExceptionChain_IsRedactedAtEveryLevel()
    {
        var deep = new TimeoutException("deep password=W3-DEEP-PASSWORD /var/lib/W3-DEEP-PATH");
        var middle = new InvalidOperationException("middle token=W3-MIDDLE-TOKEN", deep);
        var outer = new InvalidOperationException("outer Authorization: Bearer W3-OUTER-BEARER", middle);

        var text = DiagnosticEventRedactor.RedactExceptionChain(outer);
        Assert.NotNull(text);
        foreach (var secret in new[]
                 {
                     "W3-DEEP-PASSWORD", "W3-DEEP-PATH", "W3-MIDDLE-TOKEN", "W3-OUTER-BEARER"
                 })
        {
            Assert.DoesNotContain(secret, text!, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("InvalidOperationException", text!, StringComparison.Ordinal);
        Assert.Contains("TimeoutException", text!, StringComparison.Ordinal);
        Assert.True(text!.Length <= DiagnosticEventLimits.MaxExceptionChainLength);
    }

    [Fact]
    public void RedactTree_RecursivelyScrubsSensitiveKeysAndNestedText()
    {
        var tree = new JsonObject
        {
            ["password"] = "W3-TREE-PASSWORD",
            ["rawSql"] = "SELECT * FROM orders",
            ["responseBody"] = "<html>W3-TREE-BODY</html>",
            ["detail"] = "Authorization: Bearer W3-TREE-BEARER",
            ["events"] = new JsonArray(new JsonObject
            {
                ["summary"] = "password=W3-TREE-INNER",
                ["note"] = "C:\\Users\\alice\\W3-TREE-PATH.txt"
            })
        };

        var json = DiagnosticEventRedactor.RedactTree(tree)!.ToJsonString();
        Assert.DoesNotContain("W3-TREE-", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[redacted", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ThrowingCollector_DoesNotThrowMaskOrChangeBusinessResult()
    {
        var collector = new ThrowingCollector();
        var business = RunBusinessWork(collector);
        Assert.Equal("business-result", business);

        Action act = () =>
        {
            using var lease = RunDiagnosticsScope.Begin(collector, Initial("run-business-error"));
            RunDiagnosticsScope.RecordStage(new RunStageSample
            {
                Stage = RunStageKind.Read, DurationMs = 1
            });
            throw new InvalidOperationException("business-error");
        };
        var thrown = Assert.Throws<InvalidOperationException>(act);
        Assert.Equal("business-error", thrown.Message);

        var export = RunDiagnosticsExporter.Export(collector, "W3DB_6v3_alpha", new RunDiagnosticsExportOptions(),
            TimeProvider.System);
        Assert.Equal(RunDiagnosticsExportStatus.Failed, export.Status);
        Assert.Equal("diagnostics_export_failed", export.ErrorCode);
        Assert.Equal("business-result", business);
    }

    private static string RunBusinessWork(IRunDiagnosticsCollector collector)
    {
        using var lease = RunDiagnosticsScope.Begin(collector, Initial("run-business"));
        RunDiagnosticsScope.RecordStage(new RunStageSample { Stage = RunStageKind.Read, DurationMs = 1 });
        RunDiagnosticsScope.RecordEvent(new DiagnosticEvent
        {
            EventId = "evt-business",
            OccurredAtUtc = BaseTime,
            Stage = DiagnosticStage.Response,
            ErrorCategory = DiagnosticErrorCategory.Timeout,
            ErrorCode = "business_timeout"
        });
        lease.Complete(lease.Initial with
        {
            FinishedAtUtc = BaseTime.AddSeconds(1),
            Succeeded = false,
            FirstErrorCode = "business_timeout",
            FirstErrorCategory = DiagnosticErrorCategory.Timeout
        });
        return "business-result";
    }

    [Fact]
    public void BufferBoundsAndRetention_CapRunsEventsAndExposeDroppedEvents()
    {
        var collector = new RunDiagnosticsCollector(maxRuns: 3, eventCapacity: 4);
        var runId = "run-bounds";
        var started = BaseTime;
        collector.BeginRun(Initial(runId, started: started));
        collector.RecordEvent(runId, Event("evt-00", started));
        collector.RecordEvent(runId, Event("evt-01", started.AddMilliseconds(1),
            category: DiagnosticErrorCategory.Timeout, code: "put_timeout"));
        for (var index = 2; index < 8; index++)
        {
            collector.RecordEvent(runId, Event($"evt-{index:00}", started.AddMilliseconds(index)));
        }

        var complete = collector.CompleteRun(Initial(runId, started: started) with
        {
            FinishedAtUtc = started.AddSeconds(1),
            Succeeded = false,
            FirstErrorCode = "put_timeout",
            FirstErrorCategory = DiagnosticErrorCategory.Timeout
        });
        Assert.NotNull(complete);
        Assert.Equal(4, complete!.Events.Count);
        Assert.Equal(4, complete.DroppedEvents);
        Assert.Equal(new[] { "evt-01", "evt-05", "evt-06", "evt-07" },
            complete.Events.Select(item => item.EventId).ToArray());
        Assert.DoesNotContain(complete.Events, item => item.EventId == "evt-00");
        Assert.Equal("put_timeout", complete.FirstErrorCode);

        var stats = collector.GetRetentionStats("W3DB_6v3_alpha");
        Assert.Equal(3, stats.MaxRuns);
        Assert.Equal(4, stats.MaxEventsPerRun);
        Assert.Equal(1, stats.RetainedRuns);
        Assert.Equal(4, stats.DroppedEvents);
        Assert.Equal("process_memory_bounded", stats.RetentionScope);

        for (var index = 0; index < 5; index++)
        {
            var id = $"run-evict-{index}";
            var at = BaseTime.AddMinutes(index);
            collector.BeginRun(Initial(id, started: at));
            collector.CompleteRun(Initial(id, started: at) with
            {
                FinishedAtUtc = at.AddSeconds(1),
                Succeeded = true
            });
        }

        Assert.Null(collector.GetRun(runId));
        Assert.Null(collector.GetRun("run-evict-1"));
        var remaining = collector.ListRuns("W3DB_6v3_alpha", 100);
        Assert.Equal(new[] { "run-evict-4", "run-evict-3", "run-evict-2" },
            remaining.Select(run => run.RunId).ToArray());
        Assert.Equal(2, collector.ListRuns("W3DB_6v3_alpha", 2).Count);
        Assert.Equal("run-evict-4", collector.ListRuns("W3DB_6v3_alpha", 2)[0].RunId);
    }

    [Fact]
    public async Task WebTaskSnapshot_CarriesRunIdFirstErrorAndStageSummary()
    {
        using var manager = new WebTaskManager();
        var collector = new RunDiagnosticsCollector();
        manager.AttachRunDiagnostics(collector);
        string? createdRunId = null;

        var task = manager.Start("sync-inc", "orders_sync", async ct =>
        {
            await Task.Yield();
            var runId = RunDiagnosticsScope.NewRunId();
            createdRunId = runId;
            using var lease = RunDiagnosticsScope.Begin(collector, Initial(runId, started: BaseTime));
            RunDiagnosticsScope.RecordStage(new RunStageSample
            {
                Stage = RunStageKind.Read, DurationMs = 12.5
            });
            RunDiagnosticsScope.RecordEvent(new DiagnosticEvent
            {
                EventId = "evt-web-task",
                OccurredAtUtc = BaseTime.AddSeconds(1),
                Stage = DiagnosticStage.Response,
                ErrorCategory = DiagnosticErrorCategory.Timeout,
                ErrorCode = "load_put_timeout",
                Summary = "code=load_put_timeout"
            });
            lease.Complete(lease.Initial with
            {
                FinishedAtUtc = BaseTime.AddSeconds(2),
                Succeeded = false,
                FirstErrorCode = "load_put_timeout",
                FirstErrorCategory = DiagnosticErrorCategory.Timeout
            });
            return "done";
        });

        WebTaskSnapshot? snapshot = null;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            snapshot = manager.ListRecent(10).SingleOrDefault(item => item.TaskId == task.TaskId);
            if (snapshot is not null && snapshot.Status != "Running")
            {
                break;
            }

            await Task.Delay(10);
        }

        Assert.NotNull(snapshot);
        Assert.Equal("Succeeded", snapshot!.Status);
        Assert.NotNull(createdRunId);
        Assert.Equal(createdRunId, snapshot.RunId);
        Assert.Equal("load_put_timeout", snapshot.FirstErrorCode);
        Assert.NotNull(snapshot.StageSummary);
        Assert.Contains("Read=12.5ms", snapshot.StageSummary!, StringComparison.Ordinal);
    }

    [Fact]
    public void StageMetrics_OnlyUseLowCardinalityStageTag()
    {
        var captured = new List<(string Instrument, KeyValuePair<string, object?>[] Tags, double Value)>();
        var gate = new object();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "LetheWake.Pipelines")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, state) =>
        {
            var copy = new KeyValuePair<string, object?>[tags.Length];
            tags.CopyTo(copy);
            lock (gate) captured.Add((instrument.Name, copy, value));
        });
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
        {
            var copy = new KeyValuePair<string, object?>[tags.Length];
            tags.CopyTo(copy);
            lock (gate) captured.Add((instrument.Name, copy, value));
        });
        listener.Start();

        var collector = new RunDiagnosticsCollector();
        var runId = "run-metric-probe";
        collector.BeginRun(Initial(runId, project: "secret-project-metric", table: "secret-table-metric",
            started: BaseTime));
        collector.RecordStage(runId, new RunStageSample
        {
            Stage = RunStageKind.Upload, DurationMs = 37.25, Label = "secret-label-metric"
        });
        collector.CompleteRun(Initial(runId, project: "secret-project-metric", table: "secret-table-metric",
            started: BaseTime) with
        {
            FinishedAtUtc = BaseTime.AddSeconds(1),
            Succeeded = false,
            FirstErrorCode = "metric_probe_error",
            FirstErrorCategory = DiagnosticErrorCategory.Timeout
        });

        KeyValuePair<string, object?>[] tags;
        lock (gate)
        {
            var ours = captured.Where(item =>
                item.Instrument == "lethewake.run.stage.duration" &&
                Math.Abs(item.Value - 37.25) < 0.0001).ToArray();
            Assert.NotEmpty(ours);
            var upload = ours.Single(item =>
                item.Tags.Any(tag => tag.Key == "stage" && Equals(tag.Value, "upload")));
            tags = upload.Tags;
        }

        Assert.Single(tags);
        Assert.Equal("stage", tags[0].Key);
        Assert.Equal("upload", tags[0].Value?.ToString());

        List<(string Instrument, KeyValuePair<string, object?>[] Tags, double Value)> metrics;
        lock (gate)
        {
            metrics = captured.Where(item => item.Instrument == "lethewake.run.stage.duration" ||
                item.Instrument == "lethewake.run.completed").ToList();
        }

        Assert.NotEmpty(metrics);
        foreach (var measurement in metrics)
        {
            foreach (var tag in measurement.Tags)
            {
                Assert.Contains(tag.Key, new[] { "stage", "mode", "outcome" });
                var value = tag.Value?.ToString() ?? string.Empty;
                Assert.DoesNotContain("secret-", value, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("orders_sync", value, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void Export_EnforcesLimits_AndPreviewAndDownloadShareTheSameReport()
    {
        var clock = new FixedTimeProvider(BaseTime.AddHours(5));
        var collector = new RunDiagnosticsCollector(clock);
        for (var runIndex = 0; runIndex < 4; runIndex++)
        {
            var id = $"run-export-{runIndex}";
            var started = BaseTime.AddMinutes(runIndex);
            collector.BeginRun(Initial(id, started: started));
            for (var eventIndex = 0; eventIndex < 10; eventIndex++)
            {
                var failure = eventIndex == 3;
                collector.RecordEvent(id, new DiagnosticEvent
                {
                    EventId = $"evt-{runIndex}-{eventIndex}",
                    OccurredAtUtc = started.AddMilliseconds(eventIndex * 10),
                    Stage = failure ? DiagnosticStage.Response : DiagnosticStage.QueryState,
                    ErrorCategory = failure ? DiagnosticErrorCategory.Timeout : DiagnosticErrorCategory.None,
                    ErrorCode = failure ? "load_put_timeout" : null,
                    Summary = failure ? "code=load_put_timeout" : "state=UNKNOWN",
                    Label = $"orders_sync__inc__{eventIndex:0000}",
                    Attempt = 1
                });
            }

            collector.RecordStage(id, new RunStageSample { Stage = RunStageKind.Upload, DurationMs = 100 + runIndex });
            collector.CompleteRun(Initial(id, started: started) with
            {
                FinishedAtUtc = started.AddSeconds(1),
                Succeeded = false,
                FirstErrorCode = "load_put_timeout",
                FirstErrorCategory = DiagnosticErrorCategory.Timeout
            });
        }

        var limited = RunDiagnosticsExporter.Export(collector, "W3DB_6v3_alpha", new RunDiagnosticsExportOptions
        {
            MaxRuns = 1,
            MaxEvents = 2,
            MaxBytes = RunDiagnosticsExporter.DefaultMaxBytes,
            TimeoutMs = 5000
        }, clock);
        Assert.True(limited.Succeeded);
        Assert.Equal(1, limited.IncludedRuns);
        Assert.Equal(2, limited.IncludedEvents);
        Assert.True(limited.TruncatedRuns);
        Assert.True(limited.TruncatedEvents);
        Assert.Equal(1, JsonNode.Parse(limited.Json)!["schemaVersion"]!.GetValue<int>());
        var limitedDoc = JsonNode.Parse(limited.Json)!.AsObject();
        var limitedRuns = limitedDoc["runs"]!.AsArray();
        Assert.Single(limitedRuns);
        var firstRun = limitedRuns[0]!.AsObject();
        Assert.Equal("run-export-3", firstRun["runId"]!.GetValue<string>());
        var events = firstRun["events"]!.AsArray();
        Assert.Equal(2, events.Count);
        Assert.Contains(events.OfType<JsonObject>(),
            item => item["eventId"]!.GetValue<string>() == "evt-3-3");
        Assert.Contains(events.OfType<JsonObject>(),
            item => item["eventId"]!.GetValue<string>() == "evt-3-0");
        Assert.True(limited.Utf8Bytes.Length <= RunDiagnosticsExporter.DefaultMaxBytes);

        var full = RunDiagnosticsExporter.Export(collector, "W3DB_6v3_alpha", new RunDiagnosticsExportOptions
        {
            MaxRuns = 4, MaxEvents = 100, MaxBytes = RunDiagnosticsExporter.DefaultMaxBytes, TimeoutMs = 5000
        }, clock);
        Assert.True(full.Succeeded);
        Assert.Equal(4, full.IncludedRuns);
        Assert.Equal(40, full.IncludedEvents);
        Assert.False(full.Truncated);
        var fullAgain = RunDiagnosticsExporter.Export(collector, "W3DB_6v3_alpha", new RunDiagnosticsExportOptions
        {
            MaxRuns = 4, MaxEvents = 100, MaxBytes = RunDiagnosticsExporter.DefaultMaxBytes, TimeoutMs = 5000
        }, clock);
        Assert.Equal(full.Json, fullAgain.Json);

        var tight = RunDiagnosticsExporter.Export(collector, "W3DB_6v3_alpha", new RunDiagnosticsExportOptions
        {
            MaxRuns = 4, MaxEvents = 1000, MaxBytes = 4096, TimeoutMs = 5000
        }, clock);
        Assert.True(tight.Succeeded, tight.ErrorCode);
        Assert.True(tight.TruncatedBytes);
        Assert.True(tight.Utf8Bytes.Length <= 4096);
        var tightAgain = RunDiagnosticsExporter.Export(collector, "W3DB_6v3_alpha", new RunDiagnosticsExportOptions
        {
            MaxRuns = 4, MaxEvents = 1000, MaxBytes = 4096, TimeoutMs = 5000
        }, clock);
        Assert.Equal(tight.Json, tightAgain.Json);
    }

    [Fact]
    public void Export_Timeout_ReturnsTimedOutStatus_InsteadOfThrowing()
    {
        var clock = new FixedTimeProvider(BaseTime.AddHours(6));
        var inner = new RunDiagnosticsCollector(clock);
        inner.BeginRun(Initial("run-timeout", started: BaseTime));
        inner.CompleteRun(Initial("run-timeout", started: BaseTime) with
        {
            FinishedAtUtc = BaseTime.AddSeconds(1),
            Succeeded = true
        });
        var slow = new SlowListCollector(inner, delayMs: 100);
        var result = RunDiagnosticsExporter.Export(slow, "W3DB_6v3_alpha", new RunDiagnosticsExportOptions
        {
            MaxRuns = 1, MaxEvents = 10, MaxBytes = RunDiagnosticsExporter.DefaultMaxBytes, TimeoutMs = 50
        }, clock);

        Assert.Equal(RunDiagnosticsExportStatus.TimedOut, result.Status);
        Assert.True(result.TimedOut);
        Assert.Equal("diagnostics_export_timeout", result.ErrorCode);
    }

    [Fact]
    public void W308D_CatalogKeys_AreBilingual()
    {
        var zh = Messages.GetCatalog(AppLanguage.ZhCn);
        var en = Messages.GetCatalog(AppLanguage.EnUs);
        string[] keys =
        [
            "w3.diagnostics.title", "w3.diagnostics.stage.query_state",
            "w3.diagnostics.export.busy", "w3.diagnostics.cli.usage.export",
            "w3.diagnostics.suggestion.do_not_force_success", "w3.diagnostics.projectMismatch"
        ];
        foreach (var key in keys)
        {
            Assert.True(zh.ContainsKey(key), "missing zh-CN " + key);
            Assert.True(en.ContainsKey(key), "missing en-US " + key);
            Assert.False(string.IsNullOrWhiteSpace(zh[key]));
            Assert.False(string.IsNullOrWhiteSpace(en[key]));
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ThrowingCollector : IRunDiagnosticsCollector
    {
        public void BeginRun(RunDiagnosticSummary summary) => throw new InvalidOperationException("collector");

        public void RecordEvent(string runId, DiagnosticEvent diagnosticEvent) =>
            throw new InvalidOperationException("collector");

        public void RecordStage(string runId, RunStageSample sample) =>
            throw new InvalidOperationException("collector");

        public RunDiagnosticSummary? CompleteRun(RunDiagnosticSummary summary) =>
            throw new InvalidOperationException("collector");

        public RunDiagnosticSummary? GetRun(string runId) => throw new InvalidOperationException("collector");

        public IReadOnlyList<RunDiagnosticSummary> ListRuns(string? projectName = null, int limit = 100) =>
            throw new InvalidOperationException("collector");

        public RunMetricsSnapshot GetMetricsSnapshot(string? projectName = null, DateTimeOffset? fromUtc = null,
            DateTimeOffset? toUtc = null) => throw new InvalidOperationException("collector");
    }

    private sealed class SlowListCollector(IRunDiagnosticsCollector inner, int delayMs) : IRunDiagnosticsCollector
    {
        public void BeginRun(RunDiagnosticSummary summary) => inner.BeginRun(summary);

        public void RecordEvent(string runId, DiagnosticEvent diagnosticEvent) =>
            inner.RecordEvent(runId, diagnosticEvent);

        public void RecordStage(string runId, RunStageSample sample) => inner.RecordStage(runId, sample);

        public RunDiagnosticSummary? CompleteRun(RunDiagnosticSummary summary) => inner.CompleteRun(summary);

        public RunDiagnosticSummary? GetRun(string runId) => inner.GetRun(runId);

        public IReadOnlyList<RunDiagnosticSummary> ListRuns(string? projectName = null, int limit = 100)
        {
            Thread.Sleep(delayMs);
            return inner.ListRuns(projectName, limit);
        }

        public RunMetricsSnapshot GetMetricsSnapshot(string? projectName = null, DateTimeOffset? fromUtc = null,
            DateTimeOffset? toUtc = null) => inner.GetMetricsSnapshot(projectName, fromUtc, toUtc);
    }
}
