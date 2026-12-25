using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// 08-Q independent first-error / redaction adversarial probes: Authorization, passwords, raw response
/// bodies, data rows, ErrorURL and token URLs must all be dropped; first error stays pinned through later
/// failures; the buffer stays bounded and returns defensive copies.
/// </summary>
public sealed class W1QDiagnosticsRedactionTests
{
    private const string Token = "W1Q-TOKEN-9f3a7c21";
    private const string Password = "W1Q-Password-5d2e";

    private static DiagnosticEvent Evt(string id, DiagnosticErrorCategory category = DiagnosticErrorCategory.None,
        string? code = null, string? summary = null) => new()
    {
        EventId = id,
        OccurredAtUtc = DateTimeOffset.UnixEpoch,
        Stage = DiagnosticStage.Response,
        ErrorCategory = category,
        ErrorCode = code,
        Summary = summary
    };

    [Theory]
    [InlineData("Authorization: Bearer W1Q-TOKEN-9f3a7c21")]
    [InlineData("authorization=Basic W1Q-TOKEN-9f3a7c21")]
    [InlineData("password=W1Q-Password-5d2e")]
    [InlineData("secret=W1Q-Password-5d2e")]
    [InlineData("{\"ORDER_ID\":123,\"STATUS\":\"PAID\",\"CUSTOMER\":\"ACME\"}")]
    [InlineData("ORDER_ID=1 QTY=2 STATUS=PAID")]
    [InlineData("http://127.0.0.1:8040/api/_load_error_log?token=W1Q-TOKEN-9f3a7c21")]
    [InlineData("ErrorURL: http://10.0.0.1:8040/err?token=W1Q-TOKEN-9f3a7c21")]
    [InlineData("raw response body: <html>internal gateway</html>")]
    [InlineData("Data Source=db.example;User Id=mes;Password=W1Q-Password-5d2e")]
    [InlineData("node=10.0.0.1:8030")]
    public void W1Q_Redactor_BlocksSecretsBodiesRowsAndErrorUrls(string raw)
    {
        var redacted = DiagnosticEventRedactor.RedactSummary(raw);
        Assert.Null(redacted);
    }

    [Fact]
    public void W1Q_Redactor_KeepsWhitelist_AndDropsMixedSecrets()
    {
        const string safe = "code=state_query_timeout; state=UNKNOWN; node=be-node-1; http=504";
        Assert.Equal(safe, DiagnosticEventRedactor.RedactSummary(safe));

        var mixed = "code=state_query_timeout; credential=W1Q-TOKEN-9f3a7c21; state=UNKNOWN; " +
                    "Authorization: Bearer W1Q-TOKEN-9f3a7c21";
        var redacted = DiagnosticEventRedactor.RedactSummary(mixed);
        Assert.Equal("code=state_query_timeout; state=UNKNOWN", redacted);
        Assert.DoesNotContain(Token, redacted, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void W1Q_Sanitize_DropsSensitiveFields_AfterRawEventContainsThem()
    {
        var raw = new DiagnosticEvent
        {
            EventId = "evt-w1q-raw",
            OccurredAtUtc = DateTimeOffset.UnixEpoch,
            Stage = DiagnosticStage.Response,
            ErrorCategory = DiagnosticErrorCategory.Authentication,
            ErrorCode = "http_401",
            Summary = "Authorization: Bearer " + Token,
            NodeCode = "10.0.0.1:8030",
            ExceptionType = "System.TimeoutException: password=" + Password,
            RemoteState = new string('R', 200),
            TransactionId = new string('t', 300),
            Label = new string('l', 500),
            ProjectName = new string('p', 500)
        };

        var clean = DiagnosticEventRedactor.Sanitize(raw);
        Assert.Null(clean.Summary);
        Assert.Null(clean.NodeCode);
        Assert.Null(clean.ExceptionType);
        Assert.Equal(DiagnosticEventLimits.MaxRemoteStateLength, clean.RemoteState!.Length);
        Assert.Equal(DiagnosticEventLimits.MaxTransactionIdLength, clean.TransactionId!.Length);
        Assert.Equal(DiagnosticEventLimits.MaxLabelLength, clean.Label!.Length);
        Assert.Equal(DiagnosticEventLimits.MaxIdentifierLength, clean.ProjectName!.Length);

        var text = string.Join(" ", clean.Summary, clean.NodeCode, clean.ExceptionType, clean.RemoteState,
            clean.TransactionId, clean.Label, clean.ProjectName);
        Assert.DoesNotContain(Token, text);
        Assert.DoesNotContain(Password, text);
        Assert.Equal("TimeoutException",
            DiagnosticEventRedactor.Sanitize(raw with { ExceptionType = "System.TimeoutException" }).ExceptionType);
        Assert.Equal("be-node-1", DiagnosticEventRedactor.Sanitize(raw with { NodeCode = "be-node-1" }).NodeCode);
        Assert.Throws<ArgumentException>(() => DiagnosticEventRedactor.Sanitize(raw with { EventId = " " }));
    }

    [Fact]
    public void W1Q_Buffer_PinsFirstError_AndEveryRecordedSummaryIsRedacted()
    {
        var buffer = new DiagnosticEventBuffer(capacity: 4);
        buffer.Record(Evt("evt-w1q-ok", summary: "code=state_query_timeout"));
        buffer.Record(Evt("evt-w1q-first", DiagnosticErrorCategory.Timeout, "state_query_timeout",
            "Authorization: Bearer " + Token));
        buffer.Record(Evt("evt-w1q-second", DiagnosticErrorCategory.HttpStatus, "http_503",
            "password=" + Password));
        buffer.Record(Evt("evt-w1q-third", DiagnosticErrorCategory.ResponseParse, "bad_body",
            "{\"ORDER_ID\":123,\"STATUS\":\"PAID\"}"));
        buffer.Record(Evt("evt-w1q-fourth", DiagnosticErrorCategory.Validation, "validation_failed",
            "ErrorURL: http://10.0.0.1:8040/api/_load_error_log?token=" + Token));

        Assert.Equal("evt-w1q-first", buffer.FirstErrorRef);
        Assert.Equal("evt-w1q-first", buffer.FirstError!.EventId);
        Assert.Null(buffer.FirstError.Summary);
        Assert.Equal(5, buffer.Recorded);
        Assert.Equal(1, buffer.Dropped);
        Assert.Equal(4, buffer.Count);

        var snapshot = buffer.Snapshot();
        Assert.Equal(4, snapshot.Count);
        Assert.DoesNotContain(snapshot, e => e.EventId == "evt-w1q-ok"); // oldest non-first error dropped
        Assert.DoesNotContain(buffer.FollowUps(), e => e.EventId == "evt-w1q-first");
        Assert.Equal(3, buffer.FollowUps().Count);
        foreach (var e in snapshot)
        {
            Assert.Null(e.Summary);
        }

        var snapshotText = string.Join(" ", snapshot.Select(e => string.Join("|",
            e.EventId, e.Summary, e.ErrorCode, e.RemoteState, e.TransactionId)));
        Assert.DoesNotContain(Token, snapshotText);
        Assert.DoesNotContain(Password, snapshotText);

        // Later successes never overwrite the pinned first failure.
        buffer.Record(Evt("evt-w1q-fifth", summary: "state=UNKNOWN"));
        Assert.Equal("evt-w1q-first", buffer.FirstErrorRef);
        Assert.Equal("evt-w1q-first", buffer.FirstError!.EventId);
    }
}