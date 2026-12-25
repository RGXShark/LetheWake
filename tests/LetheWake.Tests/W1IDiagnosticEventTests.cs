using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W1-01 T12 base: diagnostic event whitelist redaction, correlation ids, first-error vs follow-up
/// separation and bounded retention. Synthetic decoys only; no real customer data.
/// </summary>
public sealed class W1IDiagnosticEventTests
{
    private static DiagnosticEvent Event(string id,
        DiagnosticStage stage = DiagnosticStage.Request,
        DiagnosticErrorCategory category = DiagnosticErrorCategory.None,
        string? errorCode = null, string? summary = null) => new()
    {
        EventId = id,
        OccurredAtUtc = DateTimeOffset.UnixEpoch,
        Stage = stage,
        ErrorCategory = category,
        ErrorCode = errorCode,
        Summary = summary
    };

    [Fact]
    public void Redactor_KeepsOnlyWhitelistedSummaryTokens()
    {
        Assert.Equal("code=state_query_timeout; state=UNKNOWN; node=be-node-1; http=504",
            DiagnosticEventRedactor.RedactSummary("code=state_query_timeout; state=UNKNOWN; node=be-node-1; http=504"));
        Assert.Equal("state_query_timeout", DiagnosticEventRedactor.RedactSummary("state_query_timeout"));
        Assert.Equal("state=UNKNOWN", DiagnosticEventRedactor.RedactSummary("state=UNKNOWN"));

        // Sensitive decoys: headers, secrets, token URLs, raw bodies and data rows are dropped, not masked.
        Assert.Null(DiagnosticEventRedactor.RedactSummary("Authorization: Bearer SECRET-TOKEN-123"));
        Assert.Null(DiagnosticEventRedactor.RedactSummary("password=hunter2"));
        Assert.Null(DiagnosticEventRedactor.RedactSummary("https://doris.example.com/api?token=SECRET123"));
        Assert.Null(DiagnosticEventRedactor.RedactSummary("{\"ORDER_ID\":123,\"STATUS\":\"PAID\",\"CUSTOMER\":\"ACME\"}"));
        Assert.Null(DiagnosticEventRedactor.RedactSummary("ORDER_ID=1 QTY=2 STATUS=PAID"));
        Assert.Null(DiagnosticEventRedactor.RedactSummary("raw response body: <html>internal gateway</html>"));
        Assert.Null(DiagnosticEventRedactor.RedactSummary("node=10.0.0.1:8030"));
        Assert.Null(DiagnosticEventRedactor.RedactSummary("Data Source=db.example;User Id=mes;Password=hunter2"));

        var mixed = "code=state_query_timeout; password=hunter2; Authorization: Bearer SECRET-TOKEN-123; state=UNKNOWN";
        var redacted = DiagnosticEventRedactor.RedactSummary(mixed);
        Assert.Equal("code=state_query_timeout; state=UNKNOWN", redacted);
        Assert.DoesNotContain("hunter2", redacted);
        Assert.DoesNotContain("SECRET", redacted);
    }

    [Fact]
    public void RedactedSummary_IsBounded_AndIdempotent()
    {
        var longSummary = string.Join("; ", Enumerable.Repeat("code=state_query_timeout", 40));
        var once = DiagnosticEventRedactor.RedactSummary(longSummary);
        Assert.NotNull(once);
        Assert.True(once!.Length <= DiagnosticEventLimits.MaxSummaryLength);
        Assert.Equal(once, DiagnosticEventRedactor.RedactSummary(once));
    }

    [Fact]
    public void Sanitize_DropsSensitiveFields_AndCapsLength()
    {
        var evt = new DiagnosticEvent
        {
            EventId = "evt-1",
            OccurredAtUtc = DateTimeOffset.UnixEpoch,
            Stage = DiagnosticStage.Response,
            ErrorCategory = DiagnosticErrorCategory.Authentication,
            ErrorCode = "http_401",
            Summary = "Authorization: Bearer SECRET-TOKEN-123",
            ProjectName = new string('p', 500),
            PipelineId = "pipe\0line\nbreak",
            NodeCode = "10.0.0.1:8030",
            ExceptionType = "System.TimeoutException: secret message",
            RemoteState = new string('R', 200),
            TransactionId = new string('t', 300),
            RetryReason = new string('r', 100),
            CancelReason = new string('c', 100),
            Label = new string('l', 500)
        };

        var clean = DiagnosticEventRedactor.Sanitize(evt);
        Assert.Null(clean.Summary);
        Assert.Equal(DiagnosticEventLimits.MaxIdentifierLength, clean.ProjectName!.Length);
        Assert.DoesNotContain('\n', clean.PipelineId!);
        Assert.Null(clean.NodeCode);
        Assert.Null(clean.ExceptionType);
        Assert.Equal(DiagnosticEventLimits.MaxRemoteStateLength, clean.RemoteState!.Length);
        Assert.Equal(DiagnosticEventLimits.MaxTransactionIdLength, clean.TransactionId!.Length);
        Assert.Equal(DiagnosticEventLimits.MaxReasonCodeLength, clean.RetryReason!.Length);
        Assert.Equal(DiagnosticEventLimits.MaxReasonCodeLength, clean.CancelReason!.Length);
        Assert.Equal(DiagnosticEventLimits.MaxLabelLength, clean.Label!.Length);

        Assert.Equal("TimeoutException",
            DiagnosticEventRedactor.Sanitize(evt with { ExceptionType = "System.TimeoutException" }).ExceptionType);
        Assert.Equal("be-node-1",
            DiagnosticEventRedactor.Sanitize(evt with { NodeCode = "be-node-1" }).NodeCode);
        Assert.Equal("code=state_query_timeout",
            DiagnosticEventRedactor.Sanitize(evt with { Summary = "code=state_query_timeout" }).Summary);
        Assert.Throws<ArgumentException>(() => DiagnosticEventRedactor.Sanitize(evt with { EventId = " " }));
    }

    [Fact]
    public void Buffer_PinsFirstError_AndKeepsFollowUpsSeparate()
    {
        var buffer = new DiagnosticEventBuffer(capacity: 4);
        buffer.Record(Event("evt-success-0", DiagnosticStage.Read));
        buffer.Record(Event("evt-first-fail", DiagnosticStage.Request, DiagnosticErrorCategory.Timeout,
            "state_query_timeout", "code=state_query_timeout"));
        buffer.Record(Event("evt-follow-1", DiagnosticStage.QueryState));
        buffer.Record(Event("evt-follow-2", DiagnosticStage.QueryHistory));

        buffer.Record(Event("evt-follow-3", DiagnosticStage.Persist));

        Assert.Equal("evt-first-fail", buffer.FirstErrorRef);
        Assert.Equal("evt-first-fail", buffer.FirstError!.EventId);
        Assert.Equal(5, buffer.Recorded);
        Assert.Equal(1, buffer.Dropped);
        var snapshot = buffer.Snapshot();
        Assert.Equal(4, snapshot.Count);
        Assert.Equal(["evt-first-fail", "evt-follow-1", "evt-follow-2", "evt-follow-3"],
            snapshot.Select(e => e.EventId).ToArray());
        Assert.DoesNotContain(snapshot, e => e.EventId == "evt-success-0");

        var followUps = buffer.FollowUps();
        Assert.DoesNotContain(followUps, e => e.EventId == "evt-first-fail");
        Assert.Equal(3, followUps.Count);

        // Later successes/retries never overwrite or replace the first failure.
        buffer.Record(Event("evt-follow-4", DiagnosticStage.Validate));
        Assert.Equal("evt-first-fail", buffer.FirstErrorRef);
        Assert.Contains(buffer.Snapshot(), e => e.EventId == "evt-first-fail");
    }

    [Fact]
    public void Buffer_BoundsEventCount_AndReturnsDefensiveSnapshots()
    {
        var buffer = new DiagnosticEventBuffer(capacity: 4);
        for (var i = 0; i < 10; i++)
        {
            buffer.Record(Event($"evt-{i}", DiagnosticStage.Read));
        }

        Assert.Equal(4, buffer.Count);
        Assert.Equal(10, buffer.Recorded);
        Assert.Equal(6, buffer.Dropped);
        Assert.Null(buffer.FirstError);

        var snapshot = buffer.Snapshot();
        Assert.Equal(["evt-6", "evt-7", "evt-8", "evt-9"], snapshot.Select(e => e.EventId).ToArray());
        ((DiagnosticEvent[])snapshot)[0] = Event("evil");
        Assert.Equal("evt-6", buffer.Snapshot()[0].EventId);

        Assert.Throws<ArgumentOutOfRangeException>(() => new DiagnosticEventBuffer(1));
    }

    [Fact]
    public void Buffer_SanitizesEvents_AndRejectsMissingEventId()
    {
        var buffer = new DiagnosticEventBuffer();
        buffer.Record(Event("evt-1", DiagnosticStage.Response, DiagnosticErrorCategory.Authentication,
            "http_401", "Authorization: Bearer SECRET-TOKEN-123"));

        var stored = Assert.Single(buffer.Snapshot());
        Assert.Null(stored.Summary);
        Assert.Equal("evt-1", stored.EventId);
        Assert.Throws<ArgumentException>(() => buffer.Record(Event(" ")));
        Assert.Throws<ArgumentNullException>(() => buffer.Record(null!));
    }

    [Fact]
    public void Correlation_StampsAllIds_AndEventIdsAreUnique()
    {
        var correlation = DiagnosticEventCorrelation.ForRun("proj", "pipe", "run-1")
            .WithSplit("split-4", "lw_label", 2)
            .WithTransaction("264");
        var first = correlation.Apply(Event("evt-1", DiagnosticStage.Request,
            DiagnosticErrorCategory.Timeout, "state_query_timeout"));

        Assert.Equal("proj", first.ProjectName);
        Assert.Equal("pipe", first.PipelineId);
        Assert.Equal("run-1", first.RunId);
        Assert.Equal("split-4", first.SplitId);
        Assert.Equal("lw_label", first.Label);
        Assert.Equal(2, first.Attempt);
        Assert.Equal("264", first.TransactionId);
        Assert.Equal(DiagnosticStage.Request, first.Stage);

        var follow = correlation.Apply(Event("evt-2", DiagnosticStage.QueryState));
        Assert.Equal(first.RunId, follow.RunId);
        Assert.Equal(first.Label, follow.Label);
        Assert.True(DiagnosticEventRoles.IsFailure(first));
        Assert.False(DiagnosticEventRoles.IsFailure(follow));

        var id1 = DiagnosticEventIds.NewEventId();
        var id2 = DiagnosticEventIds.NewEventId();
        Assert.StartsWith("evt-", id1);
        Assert.NotEqual(id1, id2);
    }

    [Fact]
    public void W1ErrorCodes_HaveBilingualCatalogEntries()
    {
        string[] codes =
        [
            "execution_binding_same", "execution_binding_pipeline_mismatch", "execution_binding_mapping_mismatch",
            "execution_binding_target_key_mismatch", "execution_binding_target_scope_mismatch",
            "execution_binding_reference_incomplete", "execution_binding_reference_format_unsupported",
            "execution_binding_legacy_unverified", "execution_binding_detached", "snapshot_table_missing",
            "duplicate_table", "compression_explicit", "compression_auto_verified", "compression_auto_unsupported",
            "compression_auto_unverified", "compression_auto_permission_denied", "compression_auto_mixed_capability",
            "compression_result_invalid", "source_capability_unobserved", "diagnostic_event_id_required",
            "evidence_version_conflict", "evidence_idempotency_conflict", "evidence_commit_identity_mismatch",
            "evidence_decision_stale_or_mismatched", "evidence_legacy_unverified"
        ];
        var zh = Messages.GetCatalog(AppLanguage.ZhCn);
        var en = Messages.GetCatalog(AppLanguage.EnUs);
        foreach (var code in codes)
        {
            Assert.True(zh.ContainsKey("error." + code), "missing zh-CN error." + code);
            Assert.True(en.ContainsKey("error." + code), "missing en-US error." + code);
        }

        Assert.StartsWith("持久化身份与当前配置快照一致",
            Messages.ExplainFailure(AppLanguage.ZhCn, "execution_binding_same: detail"));
        Assert.StartsWith("The persisted identity matches",
            Messages.ExplainFailure(AppLanguage.EnUs, "execution_binding_same: detail"));
        Assert.StartsWith("压缩能力未核实",
            Messages.ExplainFailure(AppLanguage.ZhCn, "compression_auto_unverified: detail"));
    }
}