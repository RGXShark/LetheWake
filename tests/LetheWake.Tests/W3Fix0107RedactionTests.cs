using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Host.Web;
using LetheWake.Storage.Sqlite;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W3 Fix01 / 07: delimiter- and quote-aware redaction of complete values before truncation, plus
/// collector, exporter and Web diagnostics endpoints that never retain or return the raw fragment.
/// All values are synthetic markers; no external service or credential is used.
/// </summary>
public sealed class W3Fix0107RedactionTests : IDisposable
{
    private const string MarkerPrefix = "W3F07-";
    private static readonly DateTimeOffset At = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w3fix07-");

    public void Dispose()
    {
        try
        {
            _directory.Delete(recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ---------------------------------------------------------------------
    // Original independent counters: quoted values with spaces/semicolons
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("password=SENTINEL77")]
    [InlineData("password=\"example SENTINEL77\"")]
    [InlineData("Password='dummy;SENTINEL77'")]
    public void OriginalQuotedPasswordCounterexamples_DoNotSurviveExport(string note)
    {
        var collector = new RunDiagnosticsCollector();
        var run = Initial("run-original-counterexample");
        collector.BeginRun(run);
        collector.CompleteRun(run with
        {
            FinishedAtUtc = At.AddSeconds(1),
            Succeeded = false,
            FirstErrorCode = "sync_failed",
            FirstErrorCategory = DiagnosticErrorCategory.Validation,
            FirstErrorAtUtc = At.AddSeconds(1),
            FirstErrorSummary = note
        });

        var export = RunDiagnosticsExporter.Export(collector, "proj-a", new RunDiagnosticsExportOptions(),
            new FixedTimeProvider(At.AddMinutes(1)));
        Assert.True(export.Succeeded, export.ErrorCode);
        Assert.Equal(1, export.IncludedRuns);
        Assert.DoesNotContain("SENTINEL77", export.Json, StringComparison.OrdinalIgnoreCase);
        var doc = JsonNode.Parse(export.Json)!.AsObject();
        Assert.Equal(1, doc["schemaVersion"]!.GetValue<int>());
        Assert.Equal("sync_failed", doc["runs"]![0]!["firstErrorCode"]!.GetValue<string>());
    }

    // ---------------------------------------------------------------------
    // Quoted values, commas, doubled and backslash escapes
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("""password="alpha W3F07-QUOTED,beta;gamma" """, "W3F07-QUOTED")]
    [InlineData("""Password='alpha W3F07-SINGLE;beta,gamma'""", "W3F07-SINGLE")]
    [InlineData("""password="alpha \"W3F07-ESCAPED-DQ\" omega" """, "W3F07-ESCAPED-DQ")]
    [InlineData("""Password='alpha \'W3F07-ESCAPED-SQ\' omega'""", "W3F07-ESCAPED-SQ")]
    [InlineData("""password="alpha ""W3F07-DOUBLED-DQ"" omega" """, "W3F07-DOUBLED-DQ")]
    [InlineData("""Password='alpha ''W3F07-DOUBLED-SQ'' omega'""", "W3F07-DOUBLED-SQ")]
    [InlineData("""password="alpha \\W3F07-BACKSLASH omega" """, "W3F07-BACKSLASH")]
    public void QuotedValues_ConsumeCommasSemicolonsAndEscapes_AndKeepAdjacentFields(string rawValue,
        string marker)
    {
        var raw = rawValue +
                  "; stage=Upload; errorCode=stage_sync_failed; state=UNKNOWN; table=orders";
        var redacted = DiagnosticEventRedactor.RedactText(raw);
        Assert.NotNull(redacted);
        Assert.DoesNotContain(marker, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(MarkerPrefix, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[redacted]", redacted, StringComparison.Ordinal);
        if (raw.Contains("stage=Upload", StringComparison.Ordinal))
        {
            Assert.Contains("stage=Upload", redacted, StringComparison.Ordinal);
        }

        Assert.Contains("errorCode=stage_sync_failed", redacted, StringComparison.Ordinal);
        Assert.Contains("state=UNKNOWN", redacted, StringComparison.Ordinal);
        Assert.Contains("table=orders", redacted, StringComparison.Ordinal);
        Assert.Equal(redacted, DiagnosticEventRedactor.RedactText(redacted));
    }

    [Fact]
    public void QuotedValues_WithConsecutiveBackslashEscapes_DoNotCloseEarly()
    {
        // Raw content contains three backslashes followed by a quote (odd -> escaped quote), so the
        // marker stays inside the quoted value until the real closing quote.
        const string raw = """sync_failed: password="alpha \\\"W3F07-CHAIN-ESCAPED\\\" omega"; stage=Upload""";
        var redacted = DiagnosticEventRedactor.RedactText(raw);
        Assert.NotNull(redacted);
        Assert.DoesNotContain(MarkerPrefix, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sync_failed", redacted, StringComparison.Ordinal);
        Assert.Contains("stage=Upload", redacted, StringComparison.Ordinal);
        Assert.Equal(redacted, DiagnosticEventRedactor.RedactText(redacted));
    }

    // ---------------------------------------------------------------------
    // Unterminated quotes / brackets / ambiguous boundaries
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("""Password='dummy;SENTINEL77""", "SENTINEL77", "Password", "dummy")]
    [InlineData("""password="abc; SENTINEL77""", "SENTINEL77", "password", "abc")]
    [InlineData("""sync_failed: Password='dummy;W3F07-OPEN-SEMI""", "W3F07-OPEN-SEMI", "sync_failed",
        "dummy")]
    [InlineData("state=UNKNOWN; password=\"unterminated; W3F07-OPEN\nstage=Upload", "W3F07-OPEN",
        "state=UNKNOWN", "unterminated")]
    [InlineData("""sync_failed: password={unclosed; W3F07-BRACE""", "W3F07-BRACE", "sync_failed",
        "unclosed")]
    [InlineData("""state=UNKNOWN; password=abc"unclosed; W3F07-MIXED""", "W3F07-MIXED", "state=UNKNOWN",
        "unclosed")]
    [InlineData("sync_failed: password={unclosed; W3F07-BRACE\nstage=Upload", "W3F07-BRACE",
        "sync_failed", "unclosed")]
    [InlineData("state=UNKNOWN; password=abc\"unclosed; W3F07-MIXED\nstage=Upload", "W3F07-MIXED",
        "state=UNKNOWN", "unclosed")]
    public void UnterminatedValues_AreShieldedToLineEnd_NotStoppedAtSemicolon(string raw, string marker,
        string keptBefore, string hiddenTail)
    {
        var redacted = DiagnosticEventRedactor.RedactText(raw);
        Assert.NotNull(redacted);
        Assert.DoesNotContain(marker, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(MarkerPrefix, redacted, StringComparison.OrdinalIgnoreCase);
        // Everything between the unterminated key and the line end is hidden, including the
        // decoy after the semicolon and any literal before the unmatched opening quote.
        Assert.DoesNotContain(hiddenTail, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[redacted]", redacted, StringComparison.Ordinal);
        Assert.Contains(keptBefore, redacted, StringComparison.Ordinal);
        if (raw.Contains("stage=Upload", StringComparison.Ordinal))
        {
            // A line break ends the shield; the next line (and its normal fields) survives.
            Assert.Contains("stage=Upload", redacted, StringComparison.Ordinal);
        }

        if (raw.Contains("sync_failed", StringComparison.Ordinal))
        {
            Assert.Contains("sync_failed", redacted, StringComparison.Ordinal);
        }

        if (raw.Contains("state=UNKNOWN", StringComparison.Ordinal))
        {
            Assert.Contains("state=UNKNOWN", redacted, StringComparison.Ordinal);
        }

        Assert.Equal(redacted, DiagnosticEventRedactor.RedactText(redacted));
    }

    // ---------------------------------------------------------------------
    // Oracle / MySQL / ODBC connection strings and nested TNS values
    // ---------------------------------------------------------------------

    [Fact]
    public void NestedConnectionStringValues_AreConsumedAsWholeValues()
    {
        const string oracle =
            "sync_failed: Data Source=(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=db.example)(PORT=1521))" +
            "(CONNECT_DATA=(SERVICE_NAME=orcl)));User Id=demo_user;Password=W3F07-ORACLE;stage=Upload";
        var oracleRedacted = DiagnosticEventRedactor.RedactText(oracle);
        AssertNoMarker(oracleRedacted);
        AssertNoSecrets(oracleRedacted, "db.example", "demo_user", "PROTOCOL=TCP", "SERVICE_NAME", "orcl");
        Assert.Contains("sync_failed", oracleRedacted!, StringComparison.Ordinal);
        Assert.Contains("stage=Upload", oracleRedacted!, StringComparison.Ordinal);

        const string mysql =
            "sync_failed: Server=db.example;Database=orders_db;Uid=demo_user;Pwd=W3F07-MYSQL;" +
            "SslMode=None;stage=Upload";
        var mysqlRedacted = DiagnosticEventRedactor.RedactText(mysql);
        AssertNoMarker(mysqlRedacted);
        AssertNoSecrets(mysqlRedacted, "db.example", "orders_db", "demo_user");
        Assert.Contains("SslMode=None", mysqlRedacted!, StringComparison.Ordinal);
        Assert.Contains("stage=Upload", mysqlRedacted!, StringComparison.Ordinal);

        const string odbc =
            "Driver={ODBC Driver 18 for SQL Server};Server=db.example;Database=orders_db;Uid=demo_user;" +
            "Pwd={braced;W3F07-ODBC};stage=Upload";
        var odbcRedacted = DiagnosticEventRedactor.RedactText(odbc);
        AssertNoMarker(odbcRedacted);
        AssertNoSecrets(odbcRedacted, "db.example", "orders_db", "demo_user", "braced");
        Assert.Contains("Driver={ODBC Driver 18 for SQL Server}", odbcRedacted!, StringComparison.Ordinal);
        Assert.Contains("stage=Upload", odbcRedacted!, StringComparison.Ordinal);

        const string nestedParens = "sync_failed: Password=(a(b)W3F07-NESTED) ; stage=Upload; table=orders";
        var nestedRedacted = DiagnosticEventRedactor.RedactText(nestedParens);
        AssertNoMarker(nestedRedacted);
        Assert.Contains("stage=Upload", nestedRedacted!, StringComparison.Ordinal);
        Assert.Contains("table=orders", nestedRedacted!, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------
    // Authorization / Proxy-Authorization / schemes
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("Authorization: Bearer W3F07-BEARER; stage=Upload", "W3F07-BEARER")]
    [InlineData("Proxy-Authorization: Basic W3F07-BASIC; stage=Upload", "W3F07-BASIC")]
    [InlineData(
        "authorization=Digest username=\"W3F07-DIGEST\", realm=\"W3F07-REALM\", nonce=\"W3F07-NONCE\", response=\"W3F07-RESPONSE\"; stage=Upload",
        "W3F07-DIGEST")]
    [InlineData("Authorization: Token W3F07-TOKEN; stage=Upload", "W3F07-TOKEN")]
    [InlineData("Authorization: \"Bearer W3F07-QUOTED\"; stage=Upload", "W3F07-QUOTED")]
    [InlineData("Proxy-Authorization: Bearer W3F07-MULTI, W3F07-MULTI2; stage=Upload", "W3F07-MULTI")]
    [InlineData("authorization: bearer W3F07-LOWER; stage=Upload", "W3F07-LOWER")]
    public void AuthorizationHeaders_ConsumeSchemesQuotesCommasAndDigestParameters(string raw, string marker)
    {
        var redacted = DiagnosticEventRedactor.RedactText(raw);
        Assert.NotNull(redacted);
        Assert.DoesNotContain(marker, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(MarkerPrefix, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[redacted]", redacted, StringComparison.Ordinal);
        Assert.Contains("stage=Upload", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void StandaloneAuthSchemes_AreRedactedToo()
    {
        var redacted = DiagnosticEventRedactor.RedactText(
            "probe: Bearer W3F07-STANDALONE rejected; stage=Upload; state=UNKNOWN");
        AssertNoMarker(redacted);
        Assert.Contains("stage=Upload", redacted!, StringComparison.Ordinal);
        Assert.Contains("state=UNKNOWN", redacted!, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------
    // Phrase form, unquoted commas / spaces
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("sync_failed: password is W3F07-PHRASE; stage=Upload; table=orders", "W3F07-PHRASE")]
    [InlineData("token was 'W3F07-PHRASE-QUOTED'; state=UNKNOWN", "W3F07-PHRASE-QUOTED")]
    [InlineData("Password=abc,W3F07-COMMA,def; stage=Upload", "W3F07-COMMA")]
    [InlineData("password=abc W3F07-SPACE nextStage=Confirm; table=orders", "W3F07-SPACE")]
    public void PhraseAndUnquotedValues_ConsumeCommasAndSpacesToClearBoundaries(string raw, string marker)
    {
        var redacted = DiagnosticEventRedactor.RedactText(raw);
        Assert.NotNull(redacted);
        Assert.DoesNotContain(marker, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(MarkerPrefix, redacted, StringComparison.OrdinalIgnoreCase);
        if (raw.Contains("stage=Upload", StringComparison.Ordinal))
        {
            Assert.Contains("stage=Upload", redacted, StringComparison.Ordinal);
        }

        if (raw.Contains("table=orders", StringComparison.Ordinal))
        {
            Assert.Contains("table=orders", redacted, StringComparison.Ordinal);
        }

        if (raw.Contains("state=UNKNOWN", StringComparison.Ordinal))
        {
            Assert.Contains("state=UNKNOWN", redacted, StringComparison.Ordinal);
        }

        if (raw.Contains("nextStage=Confirm", StringComparison.Ordinal))
        {
            Assert.Contains("nextStage=Confirm", redacted, StringComparison.Ordinal);
        }
    }

    // ---------------------------------------------------------------------
    // Adjacent non-sensitive diagnostics survive
    // ---------------------------------------------------------------------

    [Fact]
    public void AdjacentNormalDiagnostics_AndCounts_ArePreserved()
    {
        const string raw = "sync_failed: password=\"W3F07-ADJ\"; stage=Upload; " +
                           "errorCode=target_permission_denied; state=UNKNOWN; table=orders; " +
                           "retry=2; rowsRead=5; rowsLoaded=5; batch=1; elapsedMs=12.5; nextStage=Confirm";
        var redacted = DiagnosticEventRedactor.RedactText(raw);
        AssertNoMarker(redacted);
        Assert.Contains("sync_failed", redacted!, StringComparison.Ordinal);
        Assert.Contains("password=\"[redacted]\"", redacted!, StringComparison.Ordinal);
        string[] expected =
        [
            "stage=Upload", "errorCode=target_permission_denied", "state=UNKNOWN", "table=orders",
            "retry=2", "rowsRead=5", "rowsLoaded=5", "batch=1", "elapsedMs=12.5", "nextStage=Confirm"
        ];
        foreach (var value in expected)
        {
            Assert.Contains(value, redacted!, StringComparison.Ordinal);
        }
    }

    // ---------------------------------------------------------------------
    // URLs, query, absolute paths
    // ---------------------------------------------------------------------

    [Fact]
    public void UrlCredentialsAndQueries_AreRedacted_WithAdjacentFieldsIntact()
    {
        const string raw = "sync_failed: https://demo:W3F07-URL@db.example/api?token=W3F07-QUERY&pwd=W3F07-QUERY2; " +
                           "stage=Upload; table=orders";
        var redacted = DiagnosticEventRedactor.RedactText(raw);
        AssertNoMarker(redacted);
        AssertNoSecrets(redacted, "demo:", "W3F07-URL", "W3F07-QUERY");
        Assert.Contains("sync_failed", redacted!, StringComparison.Ordinal);
        Assert.Contains("stage=Upload", redacted!, StringComparison.Ordinal);
        Assert.Contains("table=orders", redacted!, StringComparison.Ordinal);
        Assert.Contains("https://[redacted]@db.example/api?[redacted]", redacted!, StringComparison.Ordinal);

        const string postgres =
            "sync_failed: postgres://demo:W3F07-PG@db.invalid/x; stage=Upload; table=orders";
        var postgresRedacted = DiagnosticEventRedactor.RedactText(postgres);
        AssertNoMarker(postgresRedacted);
        AssertNoSecrets(postgresRedacted, "demo:", "W3F07-PG");
        Assert.Contains("stage=Upload", postgresRedacted!, StringComparison.Ordinal);
        Assert.Contains("table=orders", postgresRedacted!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"probe C:\Users\alice\W3F07-WIN\note.txt", "W3F07-WIN")]
    [InlineData(@"probe \\fileserver\share\W3F07-UNC.txt", "W3F07-UNC")]
    [InlineData("probe /home/alice/W3F07-UNIX.txt", "W3F07-UNIX")]
    public void AbsolutePaths_AreReplacedWithPathMarker(string raw, string marker)
    {
        var redacted = DiagnosticEventRedactor.RedactText(raw);
        Assert.NotNull(redacted);
        Assert.DoesNotContain(marker, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alice", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[redacted-path]", redacted, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------
    // SQL / HTML / JSON body / row data classes
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("sync_failed: SELECT id, name FROM orders WHERE name='W3F07-SQL'", "W3F07-SQL",
        "[redacted-sql]")]
    [InlineData("sync_failed: insert into orders values ('W3F07-SQL2')", "W3F07-SQL2",
        "[redacted-sql]")]
    [InlineData("sync_failed: <html><body>W3F07-HTML</body></html>", "W3F07-HTML",
        "[redacted-body]")]
    [InlineData("sync_failed: {\"ORDER_ID\":1,\"CUSTOMER\":\"W3F07-JSON\"}", "W3F07-JSON",
        "[redacted-body]")]
    [InlineData("{\"ORDER_ID\":1,\"CUSTOMER\":\"W3F07-JSON-ONLY\"}", "W3F07-JSON-ONLY",
        "[redacted-body]")]
    [InlineData("sync_failed: ORDER_ID=1 QTY=2 STATUS=W3F07-ROW", "W3F07-ROW",
        "[redacted-rows]")]
    public void BodySqlAndRowData_AreReplaced_ButLeadingCodeIsKept(string raw, string marker, string expected)
    {
        var redacted = DiagnosticEventRedactor.RedactText(raw);
        Assert.NotNull(redacted);
        Assert.DoesNotContain(marker, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(MarkerPrefix, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expected, redacted, StringComparison.Ordinal);
        if (raw.StartsWith("sync_failed:", StringComparison.Ordinal))
        {
            Assert.Contains("sync_failed", redacted, StringComparison.Ordinal);
        }
    }

    // ---------------------------------------------------------------------
    // Redact-before-truncate, large payloads, idempotence after truncation
    // ---------------------------------------------------------------------

    [Fact]
    public void LongQuotedValue_IsRedactedBeforeTruncation_NotAtTheSliceBoundary()
    {
        var raw = "stage=Upload; " + new string('x', 30) +
                  " password=\"a W3F07-BOUNDARY " + new string('y', 6000) +
                  "\" nextStage=Confirm; table=orders";
        var redacted = DiagnosticEventRedactor.RedactText(raw, maxLength: 128);
        AssertNoMarker(redacted);
        Assert.NotNull(redacted);
        Assert.True(redacted!.Length <= 128);
        Assert.Contains("stage=Upload", redacted, StringComparison.Ordinal);
        Assert.Contains("password=\"[redacted]\"", redacted, StringComparison.Ordinal);
        Assert.Contains("nextStage=Confirm", redacted, StringComparison.Ordinal);
        Assert.Contains("table=orders", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void LargePayloads_AreBounded_AndDoNotLeakMarkersAtEitherEnd()
    {
        var raw = "sync_failed: password=\"W3F07-BIG-START\"; " + new string('a', 64 * 1024) +
                  " password=\"W3F07-BIG-END\"; state=UNKNOWN";
        var redacted = DiagnosticEventRedactor.RedactText(raw);
        AssertNoMarker(redacted);
        Assert.NotNull(redacted);
        Assert.True(redacted!.Length <= DiagnosticEventLimits.MaxExportTextLength);
        Assert.Contains("sync_failed", redacted, StringComparison.Ordinal);
        Assert.Contains("password=\"[redacted]\"", redacted, StringComparison.Ordinal);

        var repeated = string.Join("; ", Enumerable.Repeat("password=\"W3F07-REPEAT\"", 1024));
        var repeatedRedacted = DiagnosticEventRedactor.RedactText(repeated);
        AssertNoMarker(repeatedRedacted);
        Assert.NotNull(repeatedRedacted);
        Assert.True(repeatedRedacted!.Length <= DiagnosticEventLimits.MaxExportTextLength);
        Assert.StartsWith("password=\"[redacted]\"", repeatedRedacted, StringComparison.Ordinal);
    }

    [Fact]
    public void TextTruncatedAfterRedaction_RemainsSafeWhenSanitizedAgain()
    {
        var once = DiagnosticEventRedactor.RedactText("password=\"W3F07-TRUNCATED\"", maxLength: 16);
        Assert.NotNull(once);
        Assert.DoesNotContain(MarkerPrefix, once, StringComparison.OrdinalIgnoreCase);
        Assert.True(once!.Length <= 16);

        // The bounded prefix now ends inside the quoted marker replacement. A second pass must still
        // shield the unknown value boundary and must never reintroduce the original secret.
        var twice = DiagnosticEventRedactor.RedactText(once);
        AssertNoMarker(twice);
        Assert.Equal(twice, DiagnosticEventRedactor.RedactText(twice!));
    }

    // ---------------------------------------------------------------------
    // Exception chains (nested + AggregateException branches)
    // ---------------------------------------------------------------------

    [Fact]
    public void ExceptionChain_RedactsEveryNestedLayer_AndAggregateBranches()
    {
        Exception chain = new TimeoutException("deep password=W3F07-E-DEEP");
        for (var index = 7; index >= 0; index--)
        {
            chain = new InvalidOperationException("L" + index + " token=W3F07-E-" + index, chain);
        }

        var text = DiagnosticEventRedactor.RedactExceptionChain(chain);
        AssertNoMarker(text);
        Assert.NotNull(text);
        Assert.Contains("InvalidOperationException", text, StringComparison.Ordinal);
        Assert.Contains("TimeoutException", text, StringComparison.Ordinal);
        Assert.True(text!.Length <= DiagnosticEventLimits.MaxExceptionChainLength);

        var aggregate = new AggregateException(
            "aggregate Authorization: Bearer W3F07-AGG0; stage=Upload",
            new InvalidOperationException("branch-a password=\"W3F07-AGG1\""),
            new TimeoutException("branch-b token=W3F07-AGG2"));
        var aggregateText = DiagnosticEventRedactor.RedactExceptionChain(aggregate);
        AssertNoMarker(aggregateText);
        Assert.NotNull(aggregateText);
        Assert.Contains("AggregateException", aggregateText, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", aggregateText, StringComparison.Ordinal);
        Assert.Contains("TimeoutException", aggregateText, StringComparison.Ordinal);
        Assert.Contains("stage=Upload", aggregateText, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------
    // Summary whitelist and JSON tree redaction
    // ---------------------------------------------------------------------

    [Fact]
    public void SummaryWhitelist_DoesNotBorrowFragmentsFromQuotedSecrets()
    {
        Assert.Equal("code=state_query_timeout",
            DiagnosticEventRedactor.RedactSummary(
                "code=state_query_timeout; password='x; state=UNKNOWN'"));
        Assert.Null(DiagnosticEventRedactor.RedactSummary("Password='dummy;SENTINEL77'"));
        Assert.Null(DiagnosticEventRedactor.RedactSummary(
            "password=\"example SENTINEL77\""));
        Assert.Equal("state=UNKNOWN",
            DiagnosticEventRedactor.RedactSummary("state=UNKNOWN; password=\"a;b\""));

        var sanitized = DiagnosticEventRedactor.Sanitize(new DiagnosticEvent
        {
            EventId = "evt-w3f07-summary",
            OccurredAtUtc = At,
            Stage = DiagnosticStage.Response,
            Summary = "stage=upload; password=\"a; state=UNKNOWN\""
        });
        Assert.Equal("stage=upload", sanitized.Summary);
    }

    [Fact]
    public void RedactTree_NewSensitivePropertyNames_AndIdempotentText()
    {
        var tree = new JsonObject
        {
            ["client_secret"] = "W3F07-TREE1",
            ["refresh_token"] = "W3F07-TREE2",
            ["apiKey"] = "W3F07-TREE3",
            ["proxy-authorization"] = "W3F07-TREE4",
            ["detail"] = "sync_failed: password=\"W3F07-TREE5\"; stage=Upload; table=orders",
            ["events"] = new JsonArray(new JsonObject
            {
                ["summary"] = "stage=Upload; token=W3F07-TREE6; state=UNKNOWN",
                ["label"] = "orders_sync__inc__0001; token=W3F07-TREE7"
            })
        };

        var redacted = DiagnosticEventRedactor.RedactTree(tree);
        Assert.NotNull(redacted);
        var json = redacted!.ToJsonString();
        AssertNoMarker(json);
        Assert.Contains("stage=Upload", json, StringComparison.Ordinal);
        Assert.Contains("state=UNKNOWN", json, StringComparison.Ordinal);

        const string raw = "sync_failed: password=\"W3F07-IDEM\"; stage=Upload; table=orders";
        var once = DiagnosticEventRedactor.RedactText(raw);
        Assert.NotNull(once);
        Assert.Equal(once, DiagnosticEventRedactor.RedactText(once));
    }

    // ---------------------------------------------------------------------
    // Collector: free text is redacted before retention in memory
    // ---------------------------------------------------------------------

    [Fact]
    public void Collector_RedactsAtBeginRecordAndComplete_BeforeRetention()
    {
        var collector = new RunDiagnosticsCollector();
        var runId = "run-w3f07-collector";
        var initial = Initial(runId) with
        {
            FirstErrorCode = "sync_failed",
            FirstErrorCategory = DiagnosticErrorCategory.Validation,
            FirstErrorSummary = "sync_failed: password=\"W3F07-BEGIN\"; stage=Upload; table=orders",
            CompressionIntent = "token=W3F07-COMPRESS; stage=Upload",
            CompressionDegradedReason = "password=\"W3F07-DEGRADED\"; state=UNKNOWN"
        };
        collector.BeginRun(initial);

        var afterBegin = collector.GetRun(runId);
        Assert.NotNull(afterBegin);
        AssertNoMarker(afterBegin!.FirstErrorSummary);
        AssertNoMarker(afterBegin.CompressionIntent);
        AssertNoMarker(afterBegin.CompressionDegradedReason);
        Assert.Contains("sync_failed", afterBegin.FirstErrorSummary!, StringComparison.Ordinal);
        Assert.Contains("stage=Upload", afterBegin.FirstErrorSummary!, StringComparison.Ordinal);
        Assert.Contains("table=orders", afterBegin.FirstErrorSummary!, StringComparison.Ordinal);

        collector.RecordEvent(runId, new DiagnosticEvent
        {
            EventId = "evt-w3f07-raw",
            OccurredAtUtc = At.AddSeconds(1),
            Stage = DiagnosticStage.Response,
            ErrorCategory = DiagnosticErrorCategory.Validation,
            ErrorCode = "sync_failed",
            Summary = "stage=upload; password=\"W3F07-EVENT\"; state=UNKNOWN",
            RetryReason = "token=W3F07-RETRY",
            CancelReason = "password=\"W3F07-CANCEL\"",
            Label = "orders_sync__inc__0001; token=W3F07-LABEL",
            TransactionId = @"C:\Users\alice\W3F07-TX\tx.bin",
            RemoteState = "https://doris.example/api?token=W3F07-REMOTE",
            NodeCode = "be-node-1",
            ExceptionType = "System.InvalidOperationException: password=W3F07-TYPE",
            Attempt = 1
        });
        collector.RecordEvent(runId, new DiagnosticEvent
        {
            EventId = "evt-w3f07-follow",
            OccurredAtUtc = At.AddSeconds(1).AddMilliseconds(100),
            Stage = DiagnosticStage.QueryState,
            Summary = "state=UNKNOWN",
            RemoteState = "success"
        });

        var afterEvent = collector.GetRun(runId);
        Assert.NotNull(afterEvent);
        var evt = Assert.Single(afterEvent!.Events, item => item.EventId == "evt-w3f07-raw");
        AssertNoMarker(evt.Summary);
        AssertNoMarker(evt.RetryReason);
        AssertNoMarker(evt.CancelReason);
        AssertNoMarker(evt.Label);
        AssertNoMarker(evt.TransactionId);
        AssertNoMarker(evt.RemoteState);
        Assert.Equal("sync_failed", evt.ErrorCode);
        Assert.Equal("be-node-1", evt.NodeCode);
        Assert.Null(evt.ExceptionType);
        Assert.Contains("stage=upload", evt.Summary!, StringComparison.Ordinal);
        Assert.Contains("state=UNKNOWN", evt.Summary!, StringComparison.Ordinal);
        Assert.Equal("sync_failed", afterEvent.FirstErrorCode);
        AssertNoMarker(afterEvent.FirstErrorSummary);

        var completeCollector = new RunDiagnosticsCollector();
        var completeId = "run-w3f07-complete";
        var completeInitial = Initial(completeId) with { StartedAtUtc = At.AddMinutes(1) };
        completeCollector.BeginRun(completeInitial);
        var completed = completeCollector.CompleteRun(completeInitial with
        {
            FinishedAtUtc = At.AddMinutes(1).AddSeconds(2),
            Succeeded = false,
            FirstErrorCode = "sync_failed",
            FirstErrorCategory = DiagnosticErrorCategory.Validation,
            FirstErrorAtUtc = At.AddMinutes(1).AddSeconds(2),
            FirstErrorSummary = "sync_failed: password=\"W3F07-COMPLETE\"; stage=Upload; table=orders; state=UNKNOWN",
            CompressionDegradedReason = "token=W3F07-COMPLETE-REASON; state=UNKNOWN"
        });
        Assert.NotNull(completed);
        AssertNoMarker(completed!.FirstErrorSummary);
        AssertNoMarker(completed.CompressionDegradedReason);
        Assert.Equal("sync_failed", completed.FirstErrorCode);
        Assert.Contains("stage=Upload", completed.FirstErrorSummary!, StringComparison.Ordinal);
        Assert.Contains("table=orders", completed.FirstErrorSummary!, StringComparison.Ordinal);
        AssertNoMarker(completeCollector.GetRun(completeId)!.FirstErrorSummary);
    }

    // ---------------------------------------------------------------------
    // Exporter: even an unredacted collector output passes RedactTree; failures are generic
    // ---------------------------------------------------------------------

    [Fact]
    public void Exporter_RedactsRawCollectorOutput_InAllViews_AndNeverEchoesFailureException()
    {
        var rawRun = RawRun();
        var collector = new RawSummaryCollector([rawRun]);
        var capturedAt = At.AddHours(3);

        var runs = RunDiagnosticsExporter.DescribeRuns(collector, "proj-a", null, 10, capturedAt);
        var runsJson = runs.ToJsonString();
        AssertNoMarker(runsJson);
        Assert.Contains("sync_failed", runsJson, StringComparison.Ordinal);
        Assert.Contains("stage=Upload", runsJson, StringComparison.Ordinal);
        Assert.Contains("table=orders", runsJson, StringComparison.Ordinal);
        Assert.Contains("state=UNKNOWN", runsJson, StringComparison.Ordinal);

        var detail = RunDiagnosticsExporter.DescribeRun(rawRun, capturedAt);
        var detailJson = detail.ToJsonString();
        AssertNoMarker(detailJson);
        Assert.Contains("sync_failed", detailJson, StringComparison.Ordinal);
        Assert.Contains("stage=Upload", detailJson, StringComparison.Ordinal);
        Assert.Contains("[redacted", detailJson, StringComparison.Ordinal);
        Assert.Contains("[redacted]", detailJson, StringComparison.Ordinal);
        AssertNoSecrets(detailJson, "W3F07-RAW-EVENT", "W3F07-RAW-ERROR", "W3F07-RAW-DEGRADED",
            "W3F07-RAW-REMOTE", "W3F07-RAW-LABEL", "W3F07-RAW-TX", "W3F07-raw-key");

        var metrics = RunDiagnosticsExporter.DescribeMetrics(collector, "proj-a", null, null, capturedAt);
        var metricsJson = metrics.ToJsonString();
        AssertNoMarker(metricsJson);
        Assert.Equal("nearest_rank", metrics["methodology"]!.GetValue<string>());

        var export = RunDiagnosticsExporter.Export(collector, "proj-a", new RunDiagnosticsExportOptions
        {
            MaxRuns = 10,
            MaxEvents = 100,
            MaxBytes = RunDiagnosticsExporter.DefaultMaxBytes,
            TimeoutMs = 5000
        }, new FixedTimeProvider(capturedAt));
        Assert.True(export.Succeeded, export.ErrorCode);
        AssertNoMarker(export.Json);
        Assert.Equal(1, export.IncludedRuns);
        Assert.True(export.IncludedEvents >= 1);
        var document = JsonNode.Parse(export.Json)!.AsObject();
        Assert.Equal(1, document["schemaVersion"]!.GetValue<int>());
        Assert.Equal("sync_failed", document["runs"]![0]!["firstErrorCode"]!.GetValue<string>());
        Assert.Contains("stage=Upload",
            document["runs"]![0]!["firstErrorSummary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("table=orders",
            document["runs"]![0]!["firstErrorSummary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("rowsRead", export.Json, StringComparison.OrdinalIgnoreCase);

        var failure = RunDiagnosticsExporter.Export(new ThrowingCollector(), "proj-a",
            new RunDiagnosticsExportOptions(), new FixedTimeProvider(capturedAt));
        Assert.Equal(RunDiagnosticsExportStatus.Failed, failure.Status);
        Assert.Equal("diagnostics_export_failed", failure.ErrorCode);
        AssertNoMarker(failure.ErrorCode);
        AssertNoMarker(failure.Json);
        Assert.Empty(failure.Utf8Bytes);
        Assert.DoesNotContain(ThrowingCollector.Marker, failure.ErrorCode, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------
    // Web API: list/detail, export preview/download, failure routes
    // ---------------------------------------------------------------------

    [Fact]
    public async Task WebDiagnosticsReadPreviewAndDownload_AreRedacted()
    {
        await WithHostAsync(null, async (client, engine) =>
        {
            var collector = Assert.IsType<RunDiagnosticsCollector>(engine.RunDiagnostics);
            const string runId = "run-diag-web";
            var initial = Initial(runId) with { ProjectName = "test-proj", TableName = "mes_work_order" };
            collector.BeginRun(initial);
            collector.RecordEvent(runId, new DiagnosticEvent
            {
                EventId = "evt-diag-web",
                OccurredAtUtc = At.AddSeconds(1),
                Stage = DiagnosticStage.Response,
                ErrorCategory = DiagnosticErrorCategory.Validation,
                ErrorCode = "sync_failed",
                Summary = "stage=upload; password=\"W3F07-WEB-EVENT\"; state=UNKNOWN; " +
                          "attempt=2; rows=5; reason=target_permission_denied",
                RemoteState = "https://doris.example/api?token=W3F07-WEB-REMOTE",
                Attempt = 1
            });
            collector.CompleteRun(initial with
            {
                FinishedAtUtc = At.AddSeconds(2),
                Succeeded = false,
                FirstErrorCode = "sync_failed",
                FirstErrorCategory = DiagnosticErrorCategory.Validation,
                FirstErrorAtUtc = At.AddSeconds(2),
                FirstErrorSummary = "sync_failed: password=\"W3F07-WEB-RUN\"; stage=Upload; " +
                                    "errorCode=target_permission_denied; table=orders; state=UNKNOWN; " +
                                    "retry=2; rowsRead=5; rowsLoaded=5; batch=1; elapsedMs=12.5"
            });

            var runsText = await client.GetStringAsync("/api/diagnostics/runs?limit=10");
            AssertNoMarker(runsText);
            Assert.Contains(runId, runsText, StringComparison.Ordinal);
            Assert.Contains("sync_failed", runsText, StringComparison.Ordinal);
            Assert.Contains("stage=upload", runsText, StringComparison.Ordinal);
            Assert.Contains("reason=target_permission_denied", runsText, StringComparison.Ordinal);
            Assert.Contains("mes_work_order", runsText, StringComparison.Ordinal);
            Assert.Contains("state=UNKNOWN", runsText, StringComparison.Ordinal);
            Assert.Contains("attempt=2", runsText, StringComparison.Ordinal);
            Assert.Contains("rows=5", runsText, StringComparison.Ordinal);
            var runsDoc = JsonNode.Parse(runsText)!.AsObject();
            Assert.Equal(1, runsDoc["schemaVersion"]!.GetValue<int>());

            var detailText = await client.GetStringAsync("/api/diagnostics/runs/" + runId);
            AssertNoMarker(detailText);
            Assert.Contains("sync_failed", detailText, StringComparison.Ordinal);
            Assert.Contains("stage=upload", detailText, StringComparison.Ordinal);
            Assert.Contains("state=UNKNOWN", detailText, StringComparison.Ordinal);
            Assert.Contains("[redacted", detailText, StringComparison.Ordinal);
            var detailDoc = JsonNode.Parse(detailText)!.AsObject();
            Assert.Equal(runId, detailDoc["runId"]!.GetValue<string>());
            Assert.Equal("nearest_rank", detailDoc["methodology"]!.GetValue<string>());

            var metricsText = await client.GetStringAsync("/api/diagnostics/metrics");
            AssertNoMarker(metricsText);
            Assert.Contains("nearest_rank", metricsText, StringComparison.Ordinal);

            using var previewResponse = await client.PostAsync("/api/diagnostics/export/preview",
                JsonBody("{}"));
            Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
            var previewText = await previewResponse.Content.ReadAsStringAsync();
            AssertNoMarker(previewText);
            var previewDoc = JsonNode.Parse(previewText)!.AsObject();
            Assert.Equal(1, previewDoc["schemaVersion"]!.GetValue<int>());
            Assert.Equal("test-proj", previewDoc["projectName"]!.GetValue<string>());
            Assert.Equal(1, previewDoc["counts"]!["includedRuns"]!.GetValue<int>());
            Assert.Equal("sync_failed",
                previewDoc["runs"]![0]!["firstErrorCode"]!.GetValue<string>());
            Assert.Contains("stage=upload",
                previewDoc["runs"]![0]!["firstErrorSummary"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Contains("reason=target_permission_denied",
                previewDoc["runs"]![0]!["firstErrorSummary"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Equal("mes_work_order",
                previewDoc["runs"]![0]!["tableName"]!.GetValue<string>());

            using var downloadResponse = await client.PostAsync("/api/diagnostics/export", JsonBody("{}"));
            Assert.Equal(HttpStatusCode.OK, downloadResponse.StatusCode);
            var downloadBytes = await downloadResponse.Content.ReadAsByteArrayAsync();
            var downloadText = Encoding.UTF8.GetString(downloadBytes);
            AssertNoMarker(downloadText);
            var downloadDoc = JsonNode.Parse(downloadText)!.AsObject();
            Assert.Equal(1, downloadDoc["schemaVersion"]!.GetValue<int>());
            Assert.Equal("test-proj", downloadDoc["projectName"]!.GetValue<string>());
            Assert.Equal(1, downloadDoc["counts"]!["includedRuns"]!.GetValue<int>());
            Assert.Equal("sync_failed",
                downloadDoc["runs"]![0]!["firstErrorCode"]!.GetValue<string>());

            using var invalidLimits = await client.PostAsync("/api/diagnostics/export/preview",
                JsonBody("{\"maxRuns\":0,\"tableName\":\"W3F07-WEB-INPUT\"}"));
            Assert.Equal(HttpStatusCode.BadRequest, invalidLimits.StatusCode);
            var invalidLimitsBody = await invalidLimits.Content.ReadAsStringAsync();
            AssertNoMarker(invalidLimitsBody);
            Assert.Contains("diagnostics_invalid_limits", invalidLimitsBody, StringComparison.Ordinal);

            using var invalidJson = await client.PostAsync("/api/diagnostics/export",
                JsonBody("{\"maxRuns\": W3F07-WEB-BADJSON}"));
            Assert.Equal(HttpStatusCode.BadRequest, invalidJson.StatusCode);
            var invalidJsonBody = await invalidJson.Content.ReadAsStringAsync();
            AssertNoMarker(invalidJsonBody);
            Assert.Contains("diagnostics_invalid_json", invalidJsonBody, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task WebDiagnosticsExportFailurePaths_DoNotEchoRawException()
    {
        var injected = new ThrowingCollector();
        await WithHostAsync(injected, async (client, engine) =>
        {
            Assert.Same(injected, engine.RunDiagnostics);

            using var previewResponse = await client.PostAsync("/api/diagnostics/export/preview", JsonBody("{}"));
            Assert.Equal(HttpStatusCode.InternalServerError, previewResponse.StatusCode);
            var previewBody = await previewResponse.Content.ReadAsStringAsync();
            AssertNoMarker(previewBody);
            Assert.Contains("diagnostics_export_failed", previewBody, StringComparison.Ordinal);

            using var downloadResponse = await client.PostAsync("/api/diagnostics/export", JsonBody("{}"));
            Assert.Equal(HttpStatusCode.InternalServerError, downloadResponse.StatusCode);
            var downloadBody = await downloadResponse.Content.ReadAsStringAsync();
            AssertNoMarker(downloadBody);
            Assert.Contains("diagnostics_export_failed", downloadBody, StringComparison.Ordinal);

            using var runsResponse = await client.GetAsync("/api/diagnostics/runs?limit=1");
            Assert.Equal(HttpStatusCode.InternalServerError, runsResponse.StatusCode);
            var runsBody = await runsResponse.Content.ReadAsStringAsync();
            AssertNoMarker(runsBody);
            Assert.Contains("diagnostics_read_failed", runsBody, StringComparison.Ordinal);
        });
    }

    // ---------------------------------------------------------------------
    // Support
    // ---------------------------------------------------------------------

    private static RunDiagnosticSummary Initial(string runId) => new()
    {
        RunId = runId,
        ProjectName = "proj-a",
        TableName = "orders",
        PipelineId = "orders",
        Mode = SyncMode.Full,
        StartedAtUtc = At
    };

    private static RunDiagnosticSummary RawRun() => new()
    {
        RunId = "run-diag-raw",
        ProjectName = "proj-a",
        TableName = "orders",
        PipelineId = "orders",
        Mode = SyncMode.Full,
        StartedAtUtc = At,
        FinishedAtUtc = At.AddSeconds(1),
        Succeeded = false,
        FirstErrorCode = "sync_failed",
        FirstErrorCategory = DiagnosticErrorCategory.Validation,
        FirstErrorAtUtc = At.AddSeconds(1),
        FirstErrorSummary = "sync_failed: password=\"W3F07-RAW-ERROR\"; stage=Upload; table=orders; " +
                            "state=UNKNOWN; errorCode=target_permission_denied",
        CompressionDegradedReason = "token=W3F07-RAW-DEGRADED; stage=Upload",
        Retries = 2,
        RowsRead = 5,
        RowsLoaded = 5,
        Events =
        [
            new DiagnosticEvent
            {
                EventId = "evt-diag-raw",
                OccurredAtUtc = At.AddMilliseconds(100),
                Stage = DiagnosticStage.Response,
                ErrorCategory = DiagnosticErrorCategory.Validation,
                ErrorCode = "sync_failed",
                Summary = "stage=Upload; password=\"W3F07-RAW-EVENT\"; state=UNKNOWN",
                RemoteState = "https://doris.example/api?token=W3F07-RAW-REMOTE",
                Label = "orders_sync__inc__0001; token=W3F07-RAW-LABEL",
                TransactionId = @"C:\Users\alice\W3F07-RAW-TX.bin",
                RetryReason = "/home/alice/W3F07-raw-key",
                Attempt = 1
            }
        ],
        StageSummaries =
        [
            new RunStageMetricSummary
            {
                Stage = RunStageKind.Read,
                Collected = true,
                SampleCount = 1,
                TotalDurationMs = 12.5,
                P50Ms = 12.5,
                P95Ms = 12.5,
                P99Ms = 12.5
            }
        ]
    };

    private static StringContent JsonBody(string body) =>
        new(body, Encoding.UTF8, "application/json");

    private static void AssertNoMarker(string? text) =>
        AssertNoSecrets(text, MarkerPrefix);

    private static void AssertNoSecrets(string? text, params string[] secrets)
    {
        if (text is null)
        {
            return;
        }

        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    private async Task WithHostAsync(IRunDiagnosticsCollector? injected,
        Func<HttpClient, SyncEngineService, Task> check)
    {
        var hostDirectory = _directory.CreateSubdirectory("host-" + Guid.NewGuid().ToString("N"));
        var config = SyncEngineServiceTests.CreateConfig(Path.Combine(hostDirectory.FullName, "state.db"));
        var store = new SqliteStateStore(config.StateDbPath);
        await store.InitializeAsync(default);
        try
        {
            var source = new SyncEngineServiceTests.FakeSourceAdapter();
            var target = new SyncEngineServiceTests.FakeDorisSink();
            var engine = injected is null
                ? new SyncEngineService([source], target, store)
                : new SyncEngineService([source], target, store, alertNotifier: null, diagnosticLog: null,
                    progress: null, runDiagnostics: injected);

            await using var app = LetheWakeWebApp.Create(
                ["--urls", "http://127.0.0.1:0", "--Logging:EventLog:LogLevel:Default", "None"],
                config, engine, store, ["Oracle"], [source], target);
            await app.StartAsync();
            try
            {
                using var client = new HttpClient
                {
                    BaseAddress = new Uri(app.Urls.First()),
                    Timeout = TimeSpan.FromSeconds(20)
                };
                await check(client, engine);
            }
            finally
            {
                await app.StopAsync();
            }
        }
        finally
        {
            TestDatabase.Release(config.StateDbPath);
            try
            {
                hostDirectory.Delete(recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RawSummaryCollector(IReadOnlyList<RunDiagnosticSummary> runs) : IRunDiagnosticsCollector
    {
        public void BeginRun(RunDiagnosticSummary summary) => throw new NotSupportedException();

        public void RecordEvent(string runId, DiagnosticEvent diagnosticEvent) =>
            throw new NotSupportedException();

        public void RecordStage(string runId, RunStageSample sample) => throw new NotSupportedException();

        public RunDiagnosticSummary? CompleteRun(RunDiagnosticSummary summary) =>
            throw new NotSupportedException();

        public RunDiagnosticSummary? GetRun(string runId) =>
            runs.FirstOrDefault(run => string.Equals(run.RunId, runId, StringComparison.Ordinal));

        public IReadOnlyList<RunDiagnosticSummary> ListRuns(string? projectName = null, int limit = 100) =>
            runs.Where(run => string.IsNullOrWhiteSpace(projectName) ||
                              string.Equals(run.ProjectName, projectName, StringComparison.Ordinal))
                .OrderByDescending(run => run.StartedAtUtc)
                .Take(limit)
                .ToArray();

        public RunMetricsSnapshot GetMetricsSnapshot(string? projectName = null, DateTimeOffset? fromUtc = null,
            DateTimeOffset? toUtc = null) => new()
        {
            ProjectName = projectName,
            FromUtc = fromUtc,
            ToUtc = toUtc,
            CapturedAtUtc = At,
            TotalRuns = 1,
            FailedRuns = 1,
            RetentionScope = RunDiagnosticsCollector.RetentionScope,
            FormatVersion = 1
        };
    }

    private sealed class ThrowingCollector : IRunDiagnosticsCollector
    {
        public const string Marker = "W3F07-THROW";

        private static InvalidOperationException Failure() =>
            new("diagnostics collector failed password=\"W3F07-THROW\"; token=W3F07-THROW-TOKEN");

        public void BeginRun(RunDiagnosticSummary summary) => throw Failure();

        public void RecordEvent(string runId, DiagnosticEvent diagnosticEvent) => throw Failure();

        public void RecordStage(string runId, RunStageSample sample) => throw Failure();

        public RunDiagnosticSummary? CompleteRun(RunDiagnosticSummary summary) => throw Failure();

        public RunDiagnosticSummary? GetRun(string runId) => throw Failure();

        public IReadOnlyList<RunDiagnosticSummary> ListRuns(string? projectName = null, int limit = 100) =>
            throw Failure();

        public RunMetricsSnapshot GetMetricsSnapshot(string? projectName = null, DateTimeOffset? fromUtc = null,
            DateTimeOffset? toUtc = null) => throw Failure();
    }
}
