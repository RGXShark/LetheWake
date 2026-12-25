using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Core.Recovery;
using LetheWake.Host.Cli;
using LetheWake.Host.Web;
using LetheWake.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W3 Fix01 / 08 private blind variants. These markers and fixture shapes are intentionally not
/// copied from the four developer test files; they exercise the same public product boundaries
/// with fresh comma/quote/escape, nested-exception, mixed-classification, session and file inputs.
/// Only synthetic local data is used; no external service or real credential is referenced.
/// </summary>
public sealed class W3Fix01QBlindTests
{
    private const string QProject = "w3fix01q-private-project";
    private const string QMapping = "w3fix01q-mapping";
    private const string QTargetKey = "w3fix01q-target";
    private const string QConfigVersion = "w3fix01q-config";
    private const long QExpectedRows = 50_000;
    private const string QDigest =
        "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";
    private static readonly DateTimeOffset s_qNow = new(2026, 12, 22, 11, 0, 0, TimeSpan.Zero);

    // ------------------------------------------------------------------------------------------
    // 07 private redaction variants
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Q07_CommaQuotesEscapesNestedConnectionStringsAndLongText_LeaveNoPrivateMarker()
    {
        var cases = new (string Raw, string Marker, string Keep)[]
        {
            ("""password="alpha,beta LWFX01Q07_COMMA; still"; stage=Upload; errorCode=load_put_timeout""",
                "LWFX01Q07_COMMA", "stage=Upload"),
            ("""Password='alpha'';semi LWFX01Q07_DOUBLE; still'; stage=Upload; errorCode=load_put_timeout""",
                "LWFX01Q07_DOUBLE", "stage=Upload"),
            ("""password="esc \" LWFX01Q07_ESC \" tail"; stage=Confirm; state=UNKNOWN""",
                "LWFX01Q07_ESC", "stage=Confirm"),
            ("""sync_failed: Data Source=fake;User Id=demo;Password=LWFX01Q07_ORACLE;stage=Upload""",
                "LWFX01Q07_ORACLE", "sync_failed"),
            ("""Server=fake;Port=3306;Database=orders;Uid=demo;Pwd=LWFX01Q07_MYSQL;SslMode=None;stage=Upload""",
                "LWFX01Q07_MYSQL", "stage=Upload"),
            ("""sync_failed: Authorization: Bearer LWFX01Q07_BEARER; stage=Upload; errorCode=load_put_timeout""",
                "LWFX01Q07_BEARER", "stage=Upload"),
            ("""sync_failed: postgres://demo:LWFX01Q07_URL@db.invalid/orders; stage=Upload""",
                "LWFX01Q07_URL", "stage=Upload"),
            ("""sync_failed: password=LWFX01Q07_PLAIN; stage=Upload; errorCode=load_put_timeout""",
                "LWFX01Q07_PLAIN", "stage=Upload")
        };

        foreach (var (raw, marker, keep) in cases)
        {
            var redacted = DiagnosticEventRedactor.RedactText(raw);
            Assert.NotNull(redacted);
            Assert.DoesNotContain(marker, redacted, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("LWFX01Q07_", redacted, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[redacted", redacted, StringComparison.Ordinal);
            Assert.Contains(keep, redacted, StringComparison.Ordinal);
            Assert.Equal(redacted, DiagnosticEventRedactor.RedactText(redacted));
        }

        const string bigMarker = "LWFX01Q07_LONGTAIL";
        var longRaw = "sync_failed: " + new string('a', 400) + """ password="alpha; """ + bigMarker +
                      " " + new string('z', 6000) + """ "; stage=Upload""";
        var bounded = DiagnosticEventRedactor.RedactText(longRaw, 512);
        Assert.NotNull(bounded);
        Assert.DoesNotContain(bigMarker, bounded, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LWFX01Q07_", bounded, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[redacted", bounded, StringComparison.Ordinal);
        Assert.True(bounded.Length <= 512, "redacted output exceeded the requested bound");
    }

    [Fact]
    public void Q07_NestedExceptions_AndEveryExportPath_RedactPrivateMarkers()
    {
        var branchA = new InvalidOperationException("branch-a password=LWFX01Q07_NEST_A;");
        var branchB = new TimeoutException("""branch-b Password='dummy; LWFX01Q07_NEST_B'""");
        var wrapped = new Exception("wrapper password=LWFX01Q07_NEST_W", branchA);
        var aggregate = new AggregateException("outer password=LWFX01Q07_NEST_OUT", wrapped, branchB);
        var flattened = DiagnosticEventRedactor.RedactExceptionChain(aggregate);
        Assert.NotNull(flattened);
        Assert.DoesNotContain("LWFX01Q07_", flattened, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[redacted", flattened, StringComparison.Ordinal);

        var collector = new RunDiagnosticsCollector();
        var started = DateTimeOffset.UtcNow;
        var run = new RunDiagnosticSummary
        {
            RunId = "run-w3fix01q-07-export",
            ProjectName = "project-q",
            TableName = "orders",
            PipelineId = "orders",
            Mode = SyncMode.Full,
            StartedAtUtc = started
        };
        collector.BeginRun(run);
        collector.RecordEvent(run.RunId, new DiagnosticEvent
        {
            EventId = "evt-w3fix01q-07",
            OccurredAtUtc = started.AddSeconds(1),
            Stage = DiagnosticStage.Response,
            ErrorCategory = DiagnosticErrorCategory.Validation,
            ErrorCode = "load_put_timeout",
            Summary = """stage=Upload; password="LWFX01Q07_EVENT"; state=UNKNOWN""",
            RemoteState = "UNKNOWN",
            Label = "q-label-07",
            Attempt = 1
        });
        collector.CompleteRun(run with
        {
            FinishedAtUtc = started.AddSeconds(2),
            Succeeded = false,
            FirstErrorCode = "load_put_timeout",
            FirstErrorSummary = """sync_failed: password="LWFX01Q07_RUN"; stage=Upload; errorCode=load_put_timeout; rowsRead=5; rowsLoaded=5""",
            FirstErrorAtUtc = started.AddSeconds(2)
        });

        var export = RunDiagnosticsExporter.Export(collector, "project-q",
            new RunDiagnosticsExportOptions(), TimeProvider.System, CancellationToken.None);
        Assert.True(export.Succeeded, export.ErrorCode);
        Assert.Equal(1, export.IncludedRuns);
        Assert.DoesNotContain("LWFX01Q07_", export.Json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LWFX01Q07_", Encoding.UTF8.GetString(export.Utf8Bytes),
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("state=UNKNOWN", export.Json, StringComparison.Ordinal);
        Assert.Contains("load_put_timeout", export.Json, StringComparison.Ordinal);
        Assert.Contains("rowsRead", export.Json, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------------------------------
    // 05 private session/write-boundary variants
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Q05_TwoSessionsSameOperator_CrossSessionProjectReplayExpiry_AreRejectedWithZeroSideEffects()
    {
        await using var host = await RecoveryHost.CreateAsync(enableEditing: true);
        await host.Store.InitializeAsync(default);
        const string label = "w3fix01q-blind-session-flow";
        var seeded = await host.SeedAllowedBatchAsync(label);
        var beforeState = await host.Store.ReadStateAsync(seeded.Anchor.Stream, default);
        var beforeCheckpoint = await host.Store.GetCheckpointAsync(seeded.Binding.Identity, default);
        Assert.NotNull(beforeState);

        var sessionA = await host.CreateSessionAsync("alice");
        var sessionB = await host.CreateSessionAsync("alice");
        Assert.Equal("alice", sessionA.DisplayName);
        Assert.Equal("alice", sessionB.DisplayName);
        Assert.NotEqual(sessionA.SessionId, sessionB.SessionId);
        Assert.NotEqual(sessionA.Secret, sessionB.Secret);

        var approvePath = $"/api/recovery/batches/{Uri.EscapeDataString(label)}/approve";
        var executePath = $"/api/recovery/batches/{Uri.EscapeDataString(label)}/execute";
        var issued = await host.ApproveAsync(approvePath, sessionA);
        var token = issued["token"]!.GetValue<string>();
        Assert.Matches("^[0-9a-f]{64}$", token);

        using (var cross = await host.ExecuteAsync(executePath, sessionB, token))
        {
            Assert.Equal(HttpStatusCode.Forbidden, cross.StatusCode);
            Assert.Equal(RecoveryApprovalCodes.SessionMismatch,
                (await JsonAsync(cross))["code"]!.GetValue<string>());
        }

        await AssertRecoverySideEffectsZeroAsync(host, seeded, label, beforeState!.Version,
            beforeCheckpoint);
        Assert.Contains(await AuditAsync(host, label), audit => audit.Outcome == "denied" &&
            audit.ReasonCode == RecoveryApprovalCodes.SessionMismatch &&
            (audit.Detail ?? "").Contains("SessionId=" + sessionB.SessionId, StringComparison.Ordinal));

        using (var wrongProject = await host.ExecuteAsync(executePath, sessionA, token, "another-project"))
        {
            Assert.Equal(HttpStatusCode.Conflict, wrongProject.StatusCode);
            Assert.Equal("recovery_project_mismatch",
                (await JsonAsync(wrongProject))["code"]!.GetValue<string>());
        }

        await AssertRecoverySideEffectsZeroAsync(host, seeded, label, beforeState.Version, beforeCheckpoint);
        Assert.Contains(await AuditAsync(host, label), audit => audit.Outcome == "denied" &&
            audit.ReasonCode == "recovery_project_mismatch");

        using (var executed = await host.ExecuteAsync(executePath, sessionA, token))
        {
            Assert.Equal(HttpStatusCode.OK, executed.StatusCode);
            var applied = await JsonAsync(executed);
            Assert.True(applied["executed"]!.GetValue<bool>());
            Assert.True(applied["applied"]!.GetValue<bool>());
            Assert.True(applied["tokenConsumed"]!.GetValue<bool>());
            Assert.False(applied["remoteWritesIssued"]!.GetValue<bool>());
        }

        Assert.Equal("Verified", (await host.GetBatchAsync(label))["localStage"]!.GetValue<string>());
        Assert.Equal(beforeState.Version, (await host.Store.ReadStateAsync(seeded.Anchor.Stream, default))!.Version);
        Assert.Equal(beforeCheckpoint, await host.Store.GetCheckpointAsync(seeded.Binding.Identity, default));
        Assert.Equal(0, host.Sink.QueryAttempts);
        Assert.Equal(0, host.Sink.WriteAttempts);
        var auditText = string.Join("|", (await AuditAsync(host, label))
            .Select(a => $"{a.Detail}|{a.OperatorId}|{a.ReasonCode}"));
        Assert.DoesNotContain(sessionA.Secret, auditText, StringComparison.Ordinal);
        Assert.DoesNotContain(sessionB.Secret, auditText, StringComparison.Ordinal);
        Assert.DoesNotContain(token, auditText, StringComparison.Ordinal);

        using (var replay = await host.ExecuteAsync(executePath, sessionA, token))
        {
            Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
            Assert.Equal(RecoveryApprovalCodes.Replayed,
                (await JsonAsync(replay))["code"]!.GetValue<string>());
        }

        Assert.Equal(beforeState.Version, (await host.Store.ReadStateAsync(seeded.Anchor.Stream, default))!.Version);
        Assert.Equal(beforeCheckpoint, await host.Store.GetCheckpointAsync(seeded.Binding.Identity, default));
        Assert.Equal("Verified", (await host.GetBatchAsync(label))["localStage"]!.GetValue<string>());
        Assert.Contains(await AuditAsync(host, label), audit => audit.Outcome == "denied" &&
            audit.ReasonCode == RecoveryApprovalCodes.Replayed);

        // A fresh session ages out exactly like the contract: 403 expired, still zero ledger effects.
        await using var expiryHost = await RecoveryHost.CreateAsync(enableEditing: true);
        await expiryHost.Store.InitializeAsync(default);
        const string expiryLabel = "w3fix01q-blind-session-expiry";
        var expirySeed = await expiryHost.SeedAllowedBatchAsync(expiryLabel);
        var expiryState = await expiryHost.Store.ReadStateAsync(expirySeed.Anchor.Stream, default);
        var expiryCheckpoint = await expiryHost.Store.GetCheckpointAsync(expirySeed.Binding.Identity, default);
        var expiring = await expiryHost.CreateSessionAsync("alice");
        expiryHost.Clock.Advance(TimeSpan.FromMinutes(31));
        using (var expired = await expiryHost.SendAsync(HttpMethod.Post,
                   $"/api/recovery/batches/{Uri.EscapeDataString(expiryLabel)}/recheck", "{}",
                   expiring.Cookie, ("X-LetheWake-Editor", "1"),
                   ("X-LetheWake-Session-Id", expiring.SessionId)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, expired.StatusCode);
            Assert.Equal(LocalOperatorSessionStore.ExpiredCode,
                (await JsonAsync(expired))["code"]!.GetValue<string>());
        }

        await AssertRecoverySideEffectsZeroAsync(expiryHost, expirySeed, expiryLabel, expiryState!.Version,
            expiryCheckpoint);
        Assert.Contains(await AuditAsync(expiryHost, expiryLabel), audit => audit.Outcome == "denied" &&
            audit.ReasonCode == LocalOperatorSessionStore.ExpiredCode &&
            (audit.Detail ?? "").Contains("SessionId=" + expiring.SessionId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Q05_MissingSessionWrongOriginAndEditingDisabled_Are403_WithDeniedAuditAndZeroState()
    {
        await using var host = await RecoveryHost.CreateAsync(enableEditing: true);
        await host.Store.InitializeAsync(default);
        const string label = "w3fix01q-blind-origin-session";
        var seeded = await host.SeedAllowedBatchAsync(label);
        var beforeState = await host.Store.ReadStateAsync(seeded.Anchor.Stream, default);
        var beforeCheckpoint = await host.Store.GetCheckpointAsync(seeded.Binding.Identity, default);
        var recheckPath = $"/api/recovery/batches/{Uri.EscapeDataString(label)}/recheck";
        var approvePath = $"/api/recovery/batches/{Uri.EscapeDataString(label)}/approve";

        using (var missing = await host.SendAsync(HttpMethod.Post, recheckPath, "{}", null,
                   ("X-LetheWake-Editor", "1"), ("X-Operator-Id", "alice")))
        {
            Assert.Equal(HttpStatusCode.Forbidden, missing.StatusCode);
            Assert.Equal(LocalOperatorSessionStore.RequiredCode,
                (await JsonAsync(missing))["code"]!.GetValue<string>());
        }

        var session = await host.CreateSessionAsync("alice");
        using (var wrongOrigin = await host.SendAsync(HttpMethod.Post, approvePath, "{}", session.Cookie,
                   ("X-LetheWake-Editor", "1"), ("X-Operator-Id", "alice"),
                   ("X-LetheWake-Session-Id", session.SessionId),
                   ("Origin", "https://other.example")))
        {
            Assert.Equal(HttpStatusCode.Forbidden, wrongOrigin.StatusCode);
            Assert.Equal("local_editor_only",
                (await JsonAsync(wrongOrigin))["code"]!.GetValue<string>());
        }

        await AssertRecoverySideEffectsZeroAsync(host, seeded, label, beforeState!.Version, beforeCheckpoint);
        var audits = await AuditAsync(host, label);
        Assert.Contains(audits, audit => audit.Outcome == "denied" &&
            audit.ReasonCode == LocalOperatorSessionStore.RequiredCode);
        Assert.Contains(audits, audit => audit.Outcome == "denied" &&
            audit.ReasonCode == "local_editor_only");

        await using var disabledHost = await RecoveryHost.CreateAsync(enableEditing: false);
        await disabledHost.Store.InitializeAsync(default);
        const string disabledLabel = "w3fix01q-blind-editing-disabled";
        var disabledSeed = await disabledHost.SeedAllowedBatchAsync(disabledLabel);
        var disabledState = await disabledHost.Store.ReadStateAsync(disabledSeed.Anchor.Stream, default);
        var disabledCheckpoint = await disabledHost.Store.GetCheckpointAsync(disabledSeed.Binding.Identity, default);
        using (var issuing = await disabledHost.SendAsync(HttpMethod.Post, "/api/recovery/session", null, null,
                   ("X-LetheWake-Editor", "1")))
        {
            Assert.Equal(HttpStatusCode.Forbidden, issuing.StatusCode);
            Assert.Equal("editing_disabled",
                (await JsonAsync(issuing))["code"]!.GetValue<string>());
            Assert.False(issuing.Headers.TryGetValues("Set-Cookie", out _));
        }

        using (var disabled = await disabledHost.SendAsync(HttpMethod.Post,
                   $"/api/recovery/batches/{Uri.EscapeDataString(disabledLabel)}/recheck", "{}", null,
                   ("X-LetheWake-Editor", "1")))
        {
            Assert.Equal(HttpStatusCode.Forbidden, disabled.StatusCode);
            Assert.Equal("editing_disabled",
                (await JsonAsync(disabled))["code"]!.GetValue<string>());
        }

        await AssertRecoverySideEffectsZeroAsync(disabledHost, disabledSeed, disabledLabel,
            disabledState!.Version, disabledCheckpoint);
        Assert.Contains(await AuditAsync(disabledHost, disabledLabel), audit =>
            audit.Outcome == "denied" && audit.ReasonCode == "editing_disabled");
    }

    // ------------------------------------------------------------------------------------------
    // 06 private mixed-count / stale-response variants
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Q06_ConflictFailureUnknownAndIndependentOperations_StaySeparate_AndVersionIsStable()
    {
        var config = QConfig("orders", "customers");
        var batches = new List<RecoveryReviewBatch>();
        for (var i = 0; i < 3; i++)
        {
            batches.Add(QBatch("orders", $"q-verified-{i}", RecoveryBatchOutcome.Verified, "verified"));
        }

        for (var i = 0; i < 2; i++)
        {
            batches.Add(QBatch("orders", $"q-missing-{i}", RecoveryBatchOutcome.VisibleCountsMissing,
                "pending"));
        }

        for (var i = 0; i < 4; i++)
        {
            batches.Add(QBatch("orders", $"q-unknown-{i}", RecoveryBatchOutcome.Unknown, "unknown"));
        }

        for (var i = 0; i < 2; i++)
        {
            batches.Add(QBatch("orders", $"q-conflict-{i}", RecoveryBatchOutcome.Conflict, "conflict"));
        }

        for (var i = 0; i < 2; i++)
        {
            batches.Add(QBatch("orders", $"q-failed-{i}", RecoveryBatchOutcome.Failed, "failed"));
        }

        var pending = new Dictionary<string, IReadOnlyList<PendingOperation>>(StringComparer.OrdinalIgnoreCase)
        {
            ["orders"] =
            [
                new PendingOperation("q-op-refresh", OperationKind.Refresh, "q_dws_orders_wide"),
                new PendingOperation("q-op-script", OperationKind.Script, "q_manual_reconcile",
                    OperationState.Manual)
            ],
            ["customers"] = [new PendingOperation("q-op-customers", OperationKind.Repair, "q_customer_repair")]
        };

        var projected = RecoveryEvidenceSummaryProjector.ProjectByTable(config, batches, pending);
        var orders = projected["orders"];
        Assert.Equal(13, orders.TotalBatches);
        Assert.Equal(3, orders.VerifiedCount);
        Assert.Equal(0, orders.ArchivedCount);
        Assert.Equal(150_000, orders.VerifiedRows);
        Assert.Equal(650_000, orders.ExpectedRows);
        Assert.Equal(6, orders.PendingReviewCount);
        Assert.Equal(4, orders.UnknownCount);
        Assert.Equal(2, orders.ConflictCount);
        Assert.Equal(2, orders.FailedCount);
        Assert.Equal(2, orders.PendingOperationCount);
        Assert.Equal(10, orders.UnresolvedBatchCount);
        Assert.Equal(orders.TotalBatches, orders.VerifiedCount + orders.UnresolvedBatchCount);
        Assert.Equal(10, orders.PendingReviewCount + orders.ConflictCount + orders.FailedCount);
        Assert.True(orders.UnknownCount < orders.PendingReviewCount);
        Assert.Matches("^[0-9a-f]{64}$", orders.EvidenceStateVersion);
        Assert.Equal(0, projected["customers"].TotalBatches);
        Assert.Equal(1, projected["customers"].PendingOperationCount);

        var reversed = RecoveryEvidenceSummaryProjector.ProjectByTable(config, batches.AsEnumerable().Reverse().ToArray(),
            pending);
        Assert.Equal(orders.EvidenceStateVersion, reversed["orders"].EvidenceStateVersion);
        var changedPending = new Dictionary<string, IReadOnlyList<PendingOperation>>(StringComparer.OrdinalIgnoreCase)
        {
            ["orders"] =
            [
                new PendingOperation("q-op-refresh", OperationKind.Refresh, "q_dws_orders_wide"),
                new PendingOperation("q-op-script", OperationKind.Script, "q_other_manual", OperationState.Manual)
            ]
        };
        var changedVersion = RecoveryEvidenceSummaryProjector.ProjectByTable(config, batches, changedPending);
        Assert.NotEqual(orders.EvidenceStateVersion, changedVersion["orders"].EvidenceStateVersion);

        var missingRow = QBatch("orders", "q-verified-missing", RecoveryBatchOutcome.Verified, "verified",
            confirmedRows: 0);
        var nullSummary = RecoveryEvidenceSummaryProjector.ProjectByTable(config,
            [QBatch("orders", "q-known", RecoveryBatchOutcome.Verified, "verified"),
             QBatch("orders", "q-known-2", RecoveryBatchOutcome.Verified, "verified"), missingRow],
            new Dictionary<string, IReadOnlyList<PendingOperation>>(StringComparer.OrdinalIgnoreCase))["orders"];
        Assert.Equal(3, nullSummary.VerifiedCount);
        Assert.Equal(1, nullSummary.VerifiedRowsUnknownCount);
        Assert.Equal(100_000, nullSummary.VerifiedRowsKnown);
        Assert.Null(nullSummary.VerifiedRows);
    }

    [Fact]
    public void Q06_WebConsole_UsesServerSummaryAndGuardsStaleResponses()
    {
        var web = QWebRoot();
        var app = File.ReadAllText(Path.Combine(web, "app.js"));
        var views = File.ReadAllText(Path.Combine(web, "views.js"));
        var detail = File.ReadAllText(Path.Combine(web, "detail-tabs.js"));
        var model = File.ReadAllText(Path.Combine(web, "model.js"));
        Assert.Contains("const loadTables = createTableLoader(", app, StringComparison.Ordinal);
        Assert.Contains("const applied = await loadTables()", app, StringComparison.Ordinal);
        Assert.Contains("request === latest", model, StringComparison.Ordinal);
        Assert.Contains("project === state.overview?.projectName", model, StringComparison.Ordinal);
        Assert.Contains("event.detail?.source === 'recovery'", app, StringComparison.Ordinal);
        Assert.Contains("batchSummary(row.openBatches, row.pending, row.recoverySummary)", views,
            StringComparison.Ordinal);
        Assert.Contains("batchSummary(batches, pending, row.recoverySummary)", detail,
            StringComparison.Ordinal);
        Assert.Contains("recoverySummary", model, StringComparison.Ordinal);
        Assert.Contains("evidenceStateVersion", model, StringComparison.Ordinal);
        Assert.Contains("pendingReviewCount", model, StringComparison.Ordinal);
        Assert.Contains("pendingOperationCount", model, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------------------------------
    // 02 private hostile-report and file-safety variants
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Q02_PrivateReport_ChineseSpacePath_ReadWrite_NoOverwrite_AndHostileRejection()
    {
        using var temp = new QTempWorkspace();
        var directory = Path.Combine(temp.Root, "中文 空格 目录 (盲测)");
        var target = Path.Combine(directory, "诊断 报告 副本.json");
        var goodCollector = QCollector(QSummary("run-w3fix01q-02", QProject, "orders", rowsRead: 5,
            rowsLoaded: 5));
        var good = RunDiagnosticsExporter.Export(goodCollector, QProject,
            new RunDiagnosticsExportOptions(), TimeProvider.System, CancellationToken.None);
        Assert.True(good.Succeeded, good.ErrorCode);
        Assert.Equal(1, good.IncludedRuns);

        var first = await DiagnosticsReportFileStore.WriteAtomicNoOverwriteAsync(target,
            good.Utf8Bytes, default);
        Assert.True(first.Succeeded, first.ErrorCode);
        Assert.Equal(good.Utf8Bytes.Length, first.BytesWritten);
        Assert.Equal(good.Utf8Bytes, await File.ReadAllBytesAsync(target));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));

        var original = await File.ReadAllBytesAsync(target);
        var secondBytes = Encoding.UTF8.GetBytes("""{"schemaVersion":1,"projectName":"replacement","runs":[]}""");
        var second = await DiagnosticsReportFileStore.WriteAtomicNoOverwriteAsync(target, secondBytes, default);
        Assert.False(second.Succeeded);
        Assert.Equal(DiagnosticsReportFileStore.FileExistsCode, second.ErrorCode);
        Assert.Equal(original, await File.ReadAllBytesAsync(target));

        var loaded = DiagnosticsReportFileStore.LoadAndValidateReport(target, QProject, null,
            RunDiagnosticsExporter.MaximumMaxBytes, RunDiagnosticsExporter.DefaultTimeoutMs, default);
        Assert.True(loaded.Succeeded, loaded.ErrorCode);
        Assert.Contains("run-w3fix01q-02", loaded.Json, StringComparison.Ordinal);
        Assert.Contains("\"rowsRead\":5", loaded.Json, StringComparison.Ordinal);

        var wrongProject = DiagnosticsReportFileStore.LoadAndValidateReport(target, "another-project", null,
            RunDiagnosticsExporter.MaximumMaxBytes, RunDiagnosticsExporter.DefaultTimeoutMs, default);
        Assert.False(wrongProject.Succeeded);
        Assert.Equal(DiagnosticsReportFileStore.ProjectMismatchCode, wrongProject.ErrorCode);

        var tooLarge = DiagnosticsReportFileStore.LoadAndValidateReport(target, QProject, null, 16,
            RunDiagnosticsExporter.DefaultTimeoutMs, default);
        Assert.False(tooLarge.Succeeded);
        Assert.Equal(DiagnosticsReportFileStore.InputTooLargeCode, tooLarge.ErrorCode);

        var corrupt = Path.Combine(directory, "损坏 报告.json");
        await File.WriteAllTextAsync(corrupt, """{"schemaVersion":1,"projectName":""",
            new UTF8Encoding(false));
        var invalid = DiagnosticsReportFileStore.LoadAndValidateReport(corrupt, QProject, null,
            RunDiagnosticsExporter.MaximumMaxBytes, RunDiagnosticsExporter.DefaultTimeoutMs, default);
        Assert.False(invalid.Succeeded);
        Assert.Equal(DiagnosticsReportFileStore.InputInvalidCode, invalid.ErrorCode);

        var wrongVersion = Path.Combine(directory, "版本 报告.json");
        await File.WriteAllTextAsync(wrongVersion,
            """{"schemaVersion":2,"projectName":"w3fix01q-private-project","runs":[]}""",
            new UTF8Encoding(false));
        var unsupported = DiagnosticsReportFileStore.LoadAndValidateReport(wrongVersion, QProject, null,
            RunDiagnosticsExporter.MaximumMaxBytes, RunDiagnosticsExporter.DefaultTimeoutMs, default);
        Assert.False(unsupported.Succeeded);
        Assert.Equal(DiagnosticsReportFileStore.InputVersionUnsupportedCode, unsupported.ErrorCode);

        var blocker = Path.Combine(temp.Root, "不是 目录.txt");
        await File.WriteAllTextAsync(blocker, "not-a-directory", Encoding.UTF8);
        var blockedTarget = Path.Combine(blocker, "不可写 报告.json");
        var blocked = await DiagnosticsReportFileStore.WriteAtomicNoOverwriteAsync(blockedTarget,
            good.Utf8Bytes, default);
        Assert.False(blocked.Succeeded);
        Assert.Equal(DiagnosticsReportFileStore.WriteFailedCode, blocked.ErrorCode);
        Assert.False(File.Exists(blockedTarget));
        Assert.Empty(Directory.GetFiles(temp.Root, "*.tmp", SearchOption.AllDirectories));
    }

    // ------------------------------------------------------------------------------------------
    // 05/06/02 minimal local helpers (mirroring the real test host contracts)
    // ------------------------------------------------------------------------------------------

    private static LetheWakeConfig QConfig(params string[] tables) => new()
    {
        ProjectName = QProject,
        StateDbPath = "not-used-by-the-pure-projector.db",
        Tables = tables.Select(name => new TableSyncConfig
        {
            Name = name,
            PipelineId = "pipe-" + name,
            SourceName = "source",
            SourceTable = name.ToUpperInvariant(),
            TargetTable = "ods_" + name
        }).ToList()
    };

    private static RecoveryReviewBatch QBatch(string table, string label, RecoveryBatchOutcome outcome,
        string status, long? confirmedRows = null, BatchStage stage = BatchStage.Dispatched)
    {
        var identity = new PipelineIdentity(QProject, "pipe-" + table, QMapping, QTargetKey, table);
        var target = new BatchEvidenceTarget
        {
            TargetKey = QTargetKey,
            TargetInstance = "q-instance",
            TargetDatabase = "q-database",
            TargetTable = "ods_" + table
        };
        var transfer = new TransferBatch(label, "run-q06", SyncMode.Full, "split-q06", 1, QDigest,
            QExpectedRows, null, null, stage);
        var anchor = RecoveryBatchAnchor.FromBatch(identity, target, transfer);
        return new RecoveryReviewBatch
        {
            Label = label,
            TableName = table,
            TrustedBinding = true,
            Anchor = anchor,
            LocalStage = stage,
            Outcome = outcome,
            Status = status,
            ReasonCode = "q_private_fixture",
            ConfirmedRows = confirmedRows ?? (outcome == RecoveryBatchOutcome.Verified ? QExpectedRows : 0),
            ExpectedRows = QExpectedRows,
            Decision = new RecoveryDecision
            {
                NextAction = RecoveryNextAction.None,
                ReasonCode = "q_private_fixture"
            },
            EvidenceVersion = QHash(label),
            ConfigVersion = QConfigVersion,
            Availability = new RecoveryReviewAvailability
            {
                CanRecheck = false,
                CanPreviewReplacement = true,
                CanExecuteSafeAction = false
            },
            Prohibitions = new RecoveryReviewProhibitions { Mask = 0, Names = [] }
        };
    }

    private static string QHash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string QWebRoot()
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

    private static RunDiagnosticSummary QSummary(string runId, string project, string table,
        bool succeeded = true, string? firstErrorCode = null, string? firstErrorSummary = null,
        long rowsRead = 0, long rowsLoaded = 0)
    {
        return new RunDiagnosticSummary
        {
            RunId = runId,
            ProjectName = project,
            TableName = table,
            PipelineId = table,
            Mode = SyncMode.Full,
            StartedAtUtc = s_qNow,
            FinishedAtUtc = s_qNow.AddMilliseconds(500),
            Succeeded = succeeded,
            FirstErrorCode = firstErrorCode,
            FirstErrorCategory = succeeded ? null : DiagnosticErrorCategory.Timeout,
            FirstErrorSummary = firstErrorSummary,
            FirstErrorAtUtc = succeeded ? null : s_qNow.AddMilliseconds(50),
            BatchesAttempted = 1,
            BatchesVerified = succeeded ? 1 : 0,
            RowsRead = rowsRead,
            RowsLoaded = rowsLoaded
        };
    }

    private static RunDiagnosticsCollector QCollector(params RunDiagnosticSummary[] summaries)
    {
        var collector = new RunDiagnosticsCollector();
        foreach (var summary in summaries)
        {
            collector.BeginRun(summary);
            collector.CompleteRun(summary);
        }

        return collector;
    }

    private sealed class QTempWorkspace : IDisposable
    {
        public QTempWorkspace()
        {
            Root = Path.Combine(Path.GetTempPath(), "lethewake-w3fix01q-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (Exception)
            {
                // Best-effort cleanup in a unique temp directory.
            }
        }
    }

    // ------------------------------------------------------------------------------------------
    // 05 real loopback host helpers (same product calls as the public tests, fresh labels).
    // ------------------------------------------------------------------------------------------

    private const long ExpectedRows = 50_000;
    private const string Digest =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly DateTimeOffset s_now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static async Task AssertRecoverySideEffectsZeroAsync(RecoveryHost host, SeededBatch seeded,
        string label, long expectedStateVersion, SyncWatermark? expectedCheckpoint)
    {
        var detail = await host.GetBatchAsync(label);
        Assert.Equal("Dispatched", detail["localStage"]!.GetValue<string>());
        Assert.Equal(expectedStateVersion,
            (await host.Store.ReadStateAsync(seeded.Anchor.Stream, default))!.Version);
        Assert.Equal(expectedCheckpoint, await host.Store.GetCheckpointAsync(seeded.Binding.Identity, default));
        Assert.Equal(0, host.Sink.QueryAttempts);
        Assert.Equal(0, host.Sink.WriteAttempts);
    }

    private static async Task<IReadOnlyList<RecoveryAuditEntry>> AuditAsync(RecoveryHost host, string label) =>
        await ((IRecoveryAuditStore)host.Store).ListRecoveryAuditAsync(host.Config.ProjectName, null, label, 100,
            default);

    private static async Task<JsonNode> JsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.False(string.IsNullOrWhiteSpace(text), $"Expected JSON body, got HTTP {(int)response.StatusCode}");
        return JsonNode.Parse(text)!;
    }

    private sealed record SeededBatch(ExecutionPlanBinding Binding, TransferBatch Batch, RecoveryBatchAnchor Anchor);

    private sealed record SessionInfo(string SessionId, string Secret, string Cookie, string DisplayName,
        DateTimeOffset IssuedAtUtc, DateTimeOffset ExpiresAtUtc);

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class CountingDorisSink : SyncEngineServiceTests.FakeDorisSink, IDorisTransportDetailProvider
    {
        public int QueryAttempts { get; private set; }
        public int WriteAttempts { get; private set; }

        public override Task<StreamLoadResult> WriteStreamLoadAsync(DorisSinkConfig sink, TableSyncConfig table,
            ReadOnlyMemory<byte> payload, string label, CompressionKind compression,
            string? temporaryPartitionName, CancellationToken ct)
        {
            WriteAttempts++;
            throw new InvalidOperationException("unexpected_remote_put");
        }

        public Task<BatchTransportOutcome> WriteStreamLoadDetailedAsync(DorisSinkConfig sink,
            TableSyncConfig table, ReadOnlyMemory<byte> payload, string label, CompressionKind compression,
            string? temporaryPartitionName, CancellationToken ct)
        {
            WriteAttempts++;
            throw new InvalidOperationException("unexpected_remote_put");
        }

        public Task<BatchTransportOutcome> QueryLoadDetailedAsync(DorisSinkConfig sink, string label,
            CancellationToken ct)
        {
            QueryAttempts++;
            throw new InvalidOperationException("unexpected_remote_query");
        }
    }

    private sealed class RecoveryHost : IAsyncDisposable
    {
        private readonly string _directory;

        private RecoveryHost(string directory)
        {
            _directory = directory;
            DbPath = Path.Combine(directory, "state.db");
        }

        internal string DbPath { get; }
        internal ManualClock Clock { get; } = new(s_now);
        internal CountingDorisSink Sink { get; } = new();
        internal SqliteStateStore Store { get; private set; } = null!;
        internal SyncEngineService Engine { get; private set; } = null!;
        internal LetheWakeConfig Config { get; private set; } = null!;
        internal WebApplication App { get; private set; } = null!;
        internal HttpClient Client { get; private set; } = null!;

        internal static async Task<RecoveryHost> CreateAsync(bool enableEditing)
        {
            var directory = Path.Combine(Path.GetTempPath(),
                "lw-w3fix01q-rec-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var host = new RecoveryHost(directory);
            host.Config = SyncEngineServiceTests.CreateConfig(host.DbPath);
            host.Store = new SqliteStateStore(host.DbPath);
            var registry = ConnectorRegistry.Create(Array.Empty<ISourceAdapter>(), host.Sink, null);
            host.Engine = new SyncEngineService(registry, host.Store);
            var args = new List<string>
            {
                "--urls", "http://127.0.0.1:0", "--Logging:EventLog:LogLevel:Default", "None"
            };
            if (!enableEditing)
            {
                args.Add("--disable-v2-edit");
            }

            host.App = LetheWakeWebApp.Create(registry, args.ToArray(), host.Config, host.Engine, host.Store, [],
                Array.Empty<ISourceAdapter>(), host.Sink, host.Clock);
            await host.App.StartAsync();
            host.Client = new HttpClient(new HttpClientHandler { UseCookies = false })
            {
                BaseAddress = new Uri(host.App.Urls.First())
            };
            host.Client.DefaultRequestHeaders.TryAddWithoutValidation("X-LetheWake-Format", "2");
            return host;
        }

        internal async Task<SeededBatch> SeedAllowedBatchAsync(string label)
        {
            var binding = ExecutionSnapshot.Create(Config).Bind(0);
            var batch = new TransferBatch(label, "w3-run", SyncMode.Full, "w3-split", 1, Digest, ExpectedRows,
                null, null, BatchStage.Dispatched)
            {
                SourceRowEnd = ExpectedRows
            };
            var anchor = RecoveryBatchAnchor.FromBatch(binding.Identity, binding.ExpectedTarget, batch);
            var now = Clock.GetUtcNow();
            var rows = new BatchRowCounts
            {
                LoadedRows = ExpectedRows,
                FilteredRows = 0,
                TotalRows = ExpectedRows,
                UnselectedRows = 0
            };
            var evidence = new BatchEvidence
            {
                ProjectName = anchor.Identity.ProjectName,
                PipelineId = anchor.Identity.PipelineId,
                MappingHash = anchor.Identity.MappingHash,
                TargetKey = anchor.Identity.TargetKey,
                TargetInstance = anchor.Target.TargetInstance,
                TargetDatabase = anchor.Target.TargetDatabase,
                TargetTable = anchor.Target.TargetTable,
                Label = anchor.Label,
                Digest = anchor.Digest,
                Range = anchor.Range,
                Attempt = 1,
                Stage = BatchEvidenceStage.Observed,
                Source = BatchEvidenceSource.LoadStateQuery,
                ObservedAtUtc = now,
                RemoteState = "VISIBLE",
                TransactionId = "q-txn-" + label,
                Rows = rows
            };
            var result = await Store.CommitAsync(new BatchEvidenceCommit
            {
                Identity = binding.Identity,
                Batch = batch,
                Evidence = evidence,
                ExpectedTarget = binding.ExpectedTarget,
                ExpectedVersion = 0,
                IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(
                    label, 1, "w3fix01q-" + Guid.NewGuid().ToString("N"))
            }, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
            await Store.InitializeCheckpointAsync(binding.Identity,
                new SyncWatermark(now.AddHours(-2), 42, now.AddHours(-2)), false, default);
            return new SeededBatch(binding, batch, anchor);
        }

        internal async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? json = null,
            string? cookie = null, params (string Name, string Value)[] headers)
        {
            using var request = new HttpRequestMessage(method, path);
            if (json is not null)
            {
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            foreach (var (name, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }

            if (!string.IsNullOrEmpty(cookie))
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }

            return await Client.SendAsync(request);
        }

        internal async Task<SessionInfo> CreateSessionAsync(string? operatorId = "alice",
            string? displayName = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/recovery/session");
            request.Headers.TryAddWithoutValidation("X-LetheWake-Editor", "1");
            if (operatorId is not null)
            {
                request.Headers.TryAddWithoutValidation("X-Operator-Id", operatorId);
            }

            if (displayName is not null)
            {
                request.Content = new StringContent(JsonSerializer.Serialize(new { displayName }),
                    Encoding.UTF8, "application/json");
            }

            using var response = await Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.TryGetValues("Set-Cookie", out var setCookies));
            var raw = Assert.Single(setCookies);
            Assert.StartsWith("lw_recovery_session=", raw, StringComparison.Ordinal);
            var cookie = raw.Split(';', 2)[0];
            var secret = cookie["lw_recovery_session=".Length..];
            Assert.Matches("^[0-9a-f]{64}$", secret);
            var json = await JsonAsync(response);
            return new SessionInfo(json["sessionId"]!.GetValue<string>(), secret, cookie,
                json["displayName"]!.GetValue<string>(), json["issuedAtUtc"]!.GetValue<DateTimeOffset>(),
                json["expiresAtUtc"]!.GetValue<DateTimeOffset>());
        }

        internal async Task<JsonNode> ApproveAsync(string path, SessionInfo session)
        {
            using var response = await SendAsync(HttpMethod.Post, path, "{}", session.Cookie,
                ("X-LetheWake-Editor", "1"), ("X-Operator-Id", "alice"),
                ("X-LetheWake-Session-Id", session.SessionId));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await JsonAsync(response);
        }

        internal async Task<HttpResponseMessage> ExecuteAsync(string path, SessionInfo session, string token,
            string? expectedProject = null)
        {
            object? expectation = expectedProject is null ? null : new { projectName = expectedProject };
            var body = JsonSerializer.Serialize(new { token, expectation });
            return await SendAsync(HttpMethod.Post, path, body, session.Cookie,
                ("X-LetheWake-Editor", "1"), ("X-Operator-Id", "alice"),
                ("X-LetheWake-Session-Id", session.SessionId));
        }

        internal async Task<JsonNode> GetBatchAsync(string label)
        {
            using var response = await Client.GetAsync(
                $"/api/recovery/batches/{Uri.EscapeDataString(label)}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await JsonAsync(response);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                Client?.Dispose();
                if (App is not null)
                {
                    try
                    {
                        await App.StopAsync();
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    await App.DisposeAsync();
                }
            }
            finally
            {
                TestDatabase.Release(DbPath);
                try
                {
                    Directory.Delete(_directory, true);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }
}
