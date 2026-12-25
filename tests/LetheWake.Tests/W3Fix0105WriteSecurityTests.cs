using System.Collections;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Mapping;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Core.Recovery;
using LetheWake.Host.Web;
using LetheWake.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W3 Fix01 P0-2: the shared local-write boundary, server-verifiable local operator sessions and
/// the read-only-preview / explicit-approval split of recovery writes. All hosts are real loopback
/// Kestrel instances with synthetic SQLite state, synthetic evidence and a counting fake sink.
/// </summary>
public sealed class W3Fix0105WriteSecurityTests
{
    private const string MappingTable = "orders_ext";
    private const string MappingFingerprint = "w305-unit-ext-fingerprint";
    private const long ExpectedRows = 50_000;
    private const string Digest =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly DateTimeOffset s_now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    // ---------------------------------------------------------------- mapping guard

    [Fact]
    public async Task MappingSave_LegalLocalEditorRequestSucceeds_AndEveryGuardVariationIs403WithZeroConfigByteChange()
    {
        await using var host = await MappingHost.CreateAsync();
        JsonNode view;
        using (var get = await host.Client.GetAsync($"/api/tables/{MappingTable}/mapping"))
        {
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
            view = await JsonAsync(get);
        }

        var body = JsonSerializer.Serialize(new
        {
            schemaFingerprint = view["schemaFingerprint"]!.GetValue<string>(),
            overrides = Array.Empty<MappingOverride>()
        });
        var confirmedBody = JsonSerializer.Serialize(new
        {
            schemaFingerprint = view["schemaFingerprint"]!.GetValue<string>(),
            overrides = ConfirmedOverrides()
        });
        var configVersion = view["configVersion"]!.GetValue<string>();
        var catalogVersion = view["catalogVersion"]!.GetValue<string>();
        var beforeBytes = Convert.ToHexString(await File.ReadAllBytesAsync(host.ConfigPath));

        static void AddEditor(HttpRequestMessage request) =>
            request.Headers.TryAddWithoutValidation("X-LetheWake-Editor", "1");

        var variants = new (string Name, Action<HttpRequestMessage> Configure)[]
        {
            ("missing_editor", _ => { }),
            ("wrong_origin", request =>
            {
                AddEditor(request);
                request.Headers.TryAddWithoutValidation("Origin", "http://evil.example");
            }),
            ("forwarded", request =>
            {
                AddEditor(request);
                request.Headers.TryAddWithoutValidation("Forwarded", "for=127.0.0.1");
            }),
            ("x_forwarded_for", request =>
            {
                AddEditor(request);
                request.Headers.TryAddWithoutValidation("X-Forwarded-For", "127.0.0.1");
            }),
            ("wrong_referer_host", request =>
            {
                AddEditor(request);
                request.Headers.TryAddWithoutValidation("Referer", "http://evil.example/console/");
            }),
            ("wrong_referer_port", request =>
            {
                AddEditor(request);
                request.Headers.TryAddWithoutValidation("Referer", "http://127.0.0.1:1/console/");
            }),
            ("wrong_referer_scheme", request =>
            {
                AddEditor(request);
                request.Headers.TryAddWithoutValidation("Referer",
                    "https://" + host.Client.BaseAddress!.Authority + "/console/");
            }),
            ("wrong_host", request =>
            {
                AddEditor(request);
                request.Headers.Host = "evil.example";
            })
        };

        foreach (var (name, configure) in variants)
        {
            using var denied = await host.PutMappingAsync(body, configVersion, catalogVersion, configure);
            Assert.True(denied.StatusCode == HttpStatusCode.Forbidden, $"{name}: expected 403, got {(int)denied.StatusCode}");
            var deniedJson = await JsonAsync(denied);
            Assert.Equal("local_editor_only", deniedJson["error"]!.GetValue<string>());
            Assert.Equal("local_editor_only", deniedJson["code"]!.GetValue<string>());
            Assert.True(denied.Headers.CacheControl?.NoStore ?? false, $"{name}: Cache-Control must be no-store");
            Assert.Equal(beforeBytes,
                Convert.ToHexString(await File.ReadAllBytesAsync(host.ConfigPath)));
            Assert.Equal(configVersion, (await host.GetMappingAsync())["configVersion"]!.GetValue<string>());
        }

        // The unmodified, legal local editor request (no Origin/Referer is allowed) saves with 200.
        using (var saved = await host.PutMappingAsync(confirmedBody, configVersion, catalogVersion, AddEditor))
        {
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            var savedJson = await JsonAsync(saved);
            Assert.True(savedJson["saved"]!.GetValue<bool>());
            Assert.NotEqual(configVersion, savedJson["configVersion"]!.GetValue<string>());
        }

        // A same-origin Referer and Origin (including a console path) stay legal and reach 200.
        var fresh = await host.GetMappingAsync();
        var authority = host.Client.BaseAddress!.GetLeftPart(UriPartial.Authority);
        using (var saved = await host.PutMappingAsync(body, fresh["configVersion"]!.GetValue<string>(),
                   fresh["catalogVersion"]!.GetValue<string>(), request =>
                   {
                       AddEditor(request);
                       request.Headers.TryAddWithoutValidation("Origin", authority);
                       request.Headers.TryAddWithoutValidation("Referer", authority + "/console/index.html");
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            Assert.True((await JsonAsync(saved))["saved"]!.GetValue<bool>());
        }
    }

    // ---------------------------------------------------------------- read-only preview

    [Fact]
    public async Task RecoveryPlan_IsReadOnlyPreview_AndNeverIssuesTokenOrAudit()
    {
        await using var host = await RecoveryHost.CreateAsync(enableEditing: true);
        await host.Store.InitializeAsync(default);
        const string label = "fix05__lw_preview_only";
        var seeded = await host.SeedAllowedBatchAsync(label);
        var beforeState = await host.Store.ReadStateAsync(seeded.Anchor.Stream, default);
        Assert.NotNull(beforeState);
        var beforeCheckpoint = await host.Store.GetCheckpointAsync(seeded.Binding.Identity, default);
        Assert.Equal("Dispatched", (await host.GetBatchAsync(label))["localStage"]!.GetValue<string>());

        using var response = await host.SendAsync(HttpMethod.Post,
            $"/api/recovery/batches/{Uri.EscapeDataString(label)}/plan", "{}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore ?? false);
        var plan = await JsonAsync(response);
        Assert.False(plan["issuedApproval"]!.GetValue<bool>());
        Assert.Null(plan["token"]);
        Assert.Null(plan["issuedAtUtc"]);
        Assert.Null(plan["expiresAtUtc"]);
        Assert.False(plan["executedAnySwitch"]!.GetValue<bool>());
        Assert.True(plan["safeAction"]!["allowed"]!.GetValue<bool>());
        Assert.Equal(RecoverySafeActionCodes.AcknowledgeVerifiedBatch,
            plan["safeAction"]!["action"]!.GetValue<string>());
        Assert.Equal("local-console", plan["operatorId"]!.GetValue<string>());
        Assert.Equal(ExpectedRows, plan["batch"]!["confirmedRows"]!.GetValue<long>());

        Assert.Empty(await AuditAsync(host, label));
        Assert.Equal(beforeState!.Version, (await host.Store.ReadStateAsync(seeded.Anchor.Stream, default))!.Version);
        Assert.Equal(beforeCheckpoint,
            await host.Store.GetCheckpointAsync(seeded.Binding.Identity, default));
        Assert.Equal(0, host.Sink.QueryAttempts);
        Assert.Equal(0, host.Sink.WriteAttempts);
        Assert.Equal("Dispatched", (await host.GetBatchAsync(label))["localStage"]!.GetValue<string>());
    }

    // ---------------------------------------------------------------- session binding / full flow

    [Fact]
    public async Task RecoveryApproval_BindsVerifiedSession_SameOperatorAcrossSessionsIs403_CrossProject409_Replay409_AndFullFlowSucceeds()
    {
        await using var host = await RecoveryHost.CreateAsync(enableEditing: true);
        await host.Store.InitializeAsync(default);
        const string label = "fix05__lw_session_bound_flow";
        var seeded = await host.SeedAllowedBatchAsync(label);
        var beforeState = await host.Store.ReadStateAsync(seeded.Anchor.Stream, default);
        var beforeCheckpoint = await host.Store.GetCheckpointAsync(seeded.Binding.Identity, default);
        Assert.Equal(BatchStage.Dispatched, seeded.Batch.Stage);
        Assert.Equal(0, host.Sink.QueryAttempts);
        Assert.Equal(0, host.Sink.WriteAttempts);

        // Two independent sessions with the same display/operator claim "alice" remain distinct.
        var sessionA = await host.CreateSessionAsync("alice");
        var sessionB = await host.CreateSessionAsync("alice");
        Assert.NotEqual(sessionA.SessionId, sessionB.SessionId);
        Assert.Equal("alice", sessionA.DisplayName);
        Assert.Equal("alice", sessionB.DisplayName);
        Assert.Equal("local-console", (await host.CreateSessionAsync(null)).DisplayName);
        Assert.Equal("body-display", (await host.CreateSessionAsync(null, "body-display")).DisplayName);

        var approvePath = $"/api/recovery/batches/{Uri.EscapeDataString(label)}/approve";
        var executePath = $"/api/recovery/batches/{Uri.EscapeDataString(label)}/execute";
        var issued = await host.ApproveAsync(approvePath, sessionA);
        Assert.True(issued["issuedApproval"]!.GetValue<bool>());
        var token = issued["token"]!.GetValue<string>();
        Assert.Matches("^[0-9a-f]{64}$", token);
        Assert.Equal(RecoveryApprovalStore.DefaultLifetime,
            issued["expiresAtUtc"]!.GetValue<DateTimeOffset>() - issued["issuedAtUtc"]!.GetValue<DateTimeOffset>());

        // Cross-session, same operator claim: 403 recovery_session_mismatch, token NOT consumed.
        using (var cross = await host.ExecuteAsync(executePath, sessionB, token))
        {
            Assert.Equal(HttpStatusCode.Forbidden, cross.StatusCode);
            var denied = await JsonAsync(cross);
            Assert.Equal(RecoveryApprovalCodes.SessionMismatch, denied["code"]!.GetValue<string>());
            Assert.Equal("recovery_session_mismatch", denied["error"]!.GetValue<string>());
            Assert.False(denied["executed"]!.GetValue<bool>());
        }

        await AssertZeroRecoverySideEffectsAsync(host, seeded, label, beforeState!.Version, beforeCheckpoint);
        var mismatchAudits = await AuditAsync(host, label);
        Assert.Contains(mismatchAudits, a => a.Outcome == "denied" &&
            a.ReasonCode == RecoveryApprovalCodes.SessionMismatch &&
            (a.Detail ?? "").Contains("SessionId=" + sessionB.SessionId, StringComparison.Ordinal));

        // Cross-project expectation: 409 and the same still-unconsumed token remains usable.
        using (var wrongProject = await host.ExecuteAsync(executePath, sessionA, token, "some-other-project"))
        {
            Assert.Equal(HttpStatusCode.Conflict, wrongProject.StatusCode);
            Assert.Equal("recovery_project_mismatch",
                (await JsonAsync(wrongProject))["code"]!.GetValue<string>());
        }

        await AssertZeroRecoverySideEffectsAsync(host, seeded, label, beforeState!.Version, beforeCheckpoint);
        Assert.Contains(await AuditAsync(host, label), a => a.Outcome == "denied" &&
            a.ReasonCode == "recovery_project_mismatch");

        // The legitimate session-bound execute consumes the one-shot token and reconciles locally.
        JsonNode applied;
        using (var executed = await host.ExecuteAsync(executePath, sessionA, token))
        {
            Assert.Equal(HttpStatusCode.OK, executed.StatusCode);
            applied = await JsonAsync(executed);
        }

        Assert.True(applied["executed"]!.GetValue<bool>());
        Assert.True(applied["applied"]!.GetValue<bool>());
        Assert.True(applied["tokenConsumed"]!.GetValue<bool>());
        Assert.False(applied["executedAnySwitch"]!.GetValue<bool>());
        Assert.False(applied["remoteWritesIssued"]!.GetValue<bool>());
        Assert.Equal(RecoverySafeActionCodes.AcknowledgeVerifiedBatch, applied["action"]!.GetValue<string>());
        Assert.Equal("local_batch_stage_verified_and_audit", applied["localEffect"]!.GetValue<string>());
        Assert.Equal("Verified", (await host.GetBatchAsync(label))["localStage"]!.GetValue<string>());
        // Only the local stage moved: evidence stream version, checkpoint and remote calls are unchanged.
        Assert.Equal(beforeState.Version, (await host.Store.ReadStateAsync(seeded.Anchor.Stream, default))!.Version);
        Assert.Equal(beforeCheckpoint,
            await host.Store.GetCheckpointAsync(seeded.Binding.Identity, default));
        Assert.Equal(0, host.Sink.QueryAttempts);
        Assert.Equal(0, host.Sink.WriteAttempts);

        var audits = await AuditAsync(host, label);
        Assert.Contains(audits, a => a.Outcome == "applied" &&
            a.Action == "recovery.acknowledge_verified_batch" &&
            a.AuditId == applied["auditId"]!.GetValue<string>());
        var text = string.Join("|", audits.Select(a => $"{a.Detail}|{a.OperatorId}|{a.ReasonCode}"));
        Assert.DoesNotContain(sessionA.Secret, text, StringComparison.Ordinal);
        Assert.DoesNotContain(sessionB.Secret, text, StringComparison.Ordinal);
        Assert.DoesNotContain(token, text, StringComparison.Ordinal);

        // Replaying the consumed token is a 409 and leaves the stage/evidence untouched.
        using (var replay = await host.ExecuteAsync(executePath, sessionA, token))
        {
            Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
            Assert.Equal(RecoveryApprovalCodes.Replayed,
                (await JsonAsync(replay))["code"]!.GetValue<string>());
        }

        Assert.Equal("Verified", (await host.GetBatchAsync(label))["localStage"]!.GetValue<string>());
        Assert.Contains(await AuditAsync(host, label), a => a.Outcome == "denied" &&
            a.ReasonCode == RecoveryApprovalCodes.Replayed);
    }

    [Fact]
    public async Task RecoveryApprove_AcceptsAValidCookieWithoutSessionIdHeader_WhenNoHeaderIsSupplied()
    {
        await using var host = await RecoveryHost.CreateAsync(enableEditing: true);
        await host.Store.InitializeAsync(default);
        const string label = "fix05__lw_cookie_only_approval";
        await host.SeedAllowedBatchAsync(label);
        var session = await host.CreateSessionAsync("alice");

        using var approve = await host.SendAsync(HttpMethod.Post,
            $"/api/recovery/batches/{Uri.EscapeDataString(label)}/approve", "{}", session.Cookie,
            ("X-LetheWake-Editor", "1"), ("X-Operator-Id", "alice"));
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        var json = await JsonAsync(approve);
        Assert.True(json["issuedApproval"]!.GetValue<bool>());
        Assert.Matches("^[0-9a-f]{64}$", json["token"]!.GetValue<string>());
    }

    // ---------------------------------------------------------------- missing / expired / invalid / disabled

    [Fact]
    public async Task RecoveryWrites_RequireVerifiedSession_AndMissingExpiredInvalidAndWrongOriginAre403WithDeniedAuditAndZeroState()
    {
        await using var host = await RecoveryHost.CreateAsync(enableEditing: true);
        await host.Store.InitializeAsync(default);
        const string label = "fix05__lw_denied_sessions";
        var seeded = await host.SeedAllowedBatchAsync(label);
        var beforeState = await host.Store.ReadStateAsync(seeded.Anchor.Stream, default);
        var beforeCheckpoint = await host.Store.GetCheckpointAsync(seeded.Binding.Identity, default);
        var recheckPath = $"/api/recovery/batches/{Uri.EscapeDataString(label)}/recheck";
        var approvePath = $"/api/recovery/batches/{Uri.EscapeDataString(label)}/approve";

        // 1) Editor marker but no session cookie at all → 403 recovery_session_required + unverified audit.
        using (var missing = await host.SendAsync(HttpMethod.Post, recheckPath, "{}", null,
                   ("X-LetheWake-Editor", "1"), ("X-Operator-Id", "alice")))
        {
            Assert.Equal(HttpStatusCode.Forbidden, missing.StatusCode);
            Assert.True(missing.Headers.CacheControl?.NoStore ?? false);
            var json = await JsonAsync(missing);
            Assert.Equal(LocalOperatorSessionStore.RequiredCode, json["code"]!.GetValue<string>());
            Assert.Equal(LocalOperatorSessionStore.RequiredCode, json["error"]!.GetValue<string>());
            Assert.NotNull(json["auditId"]?.GetValue<string>());
        }

        var audits = await AuditAsync(host, label);
        var missingAudit = Assert.Single(audits, a => a.ReasonCode == LocalOperatorSessionStore.RequiredCode);
        Assert.Equal("denied", missingAudit.Outcome);
        Assert.Contains("SessionId=unverified", missingAudit.Detail ?? "", StringComparison.Ordinal);

        // 2) Valid session, but wrong Origin: local-write guard fails before session validation.
        var session = await host.CreateSessionAsync("alice");
        using (var badOrigin = await host.SendAsync(HttpMethod.Post, approvePath, "{}", session.Cookie,
                   ("X-LetheWake-Editor", "1"), ("X-Operator-Id", "alice"),
                   ("X-LetheWake-Session-Id", session.SessionId),
                   ("Origin", "http://evil.example")))
        {
            Assert.Equal(HttpStatusCode.Forbidden, badOrigin.StatusCode);
            var json = await JsonAsync(badOrigin);
            Assert.Equal("local_editor_only", json["code"]!.GetValue<string>());
            Assert.Equal("local_editor_only", json["error"]!.GetValue<string>());
            Assert.True(badOrigin.Headers.CacheControl?.NoStore ?? false);
        }

        Assert.Contains(await AuditAsync(host, label), a => a.Outcome == "denied" &&
            a.ReasonCode == "local_editor_only" && (a.Detail ?? "").Contains("SessionId=unverified"));

        // 3) A cookie-bound session can be presented with the wrong (or absent) server session id.
        using (var wrongSid = await host.SendAsync(HttpMethod.Post, approvePath, "{}", session.Cookie,
                   ("X-LetheWake-Editor", "1"), ("X-Operator-Id", "alice"),
                   ("X-LetheWake-Session-Id", "sess_0000000000000000")))
        {
            Assert.Equal(HttpStatusCode.Forbidden, wrongSid.StatusCode);
            var json = await JsonAsync(wrongSid);
            Assert.Equal(LocalOperatorSessionStore.InvalidCode, json["code"]!.GetValue<string>());
        }

        Assert.Contains(await AuditAsync(host, label), a => a.Outcome == "denied" &&
            a.ReasonCode == LocalOperatorSessionStore.InvalidCode &&
            (a.Detail ?? "").Contains("SessionId=" + session.SessionId, StringComparison.Ordinal));

        // A tampered cookie secret is invalid, not a silent pass.
        var tampered = session.Cookie[..^1] + (session.Cookie.EndsWith('0') ? "1" : "0");
        using (var badCookie = await host.SendAsync(HttpMethod.Post, approvePath, "{}", tampered,
                   ("X-LetheWake-Editor", "1"), ("X-Operator-Id", "alice"),
                   ("X-LetheWake-Session-Id", session.SessionId)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, badCookie.StatusCode);
            Assert.Equal(LocalOperatorSessionStore.InvalidCode,
                (await JsonAsync(badCookie))["code"]!.GetValue<string>());
        }

        // 4) Advance beyond the 30-minute lifetime → 403 recovery_session_expired (still audited).
        host.Clock.Advance(TimeSpan.FromMinutes(31));
        using (var expired = await host.SendAsync(HttpMethod.Post, approvePath, "{}", session.Cookie,
                   ("X-LetheWake-Editor", "1"), ("X-Operator-Id", "alice"),
                   ("X-LetheWake-Session-Id", session.SessionId)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, expired.StatusCode);
            var json = await JsonAsync(expired);
            Assert.Equal(LocalOperatorSessionStore.ExpiredCode, json["code"]!.GetValue<string>());
        }

        Assert.Contains(await AuditAsync(host, label), a => a.Outcome == "denied" &&
            a.ReasonCode == LocalOperatorSessionStore.ExpiredCode &&
            (a.Detail ?? "").Contains("SessionId=" + session.SessionId, StringComparison.Ordinal));

        // 5) Execute without any session is refused before touching the approval store or ledger.
        using (var noSessionExecute = await host.SendAsync(HttpMethod.Post,
                   $"/api/recovery/batches/{Uri.EscapeDataString(label)}/execute",
                   JsonSerializer.Serialize(new { token = "not-a-real-token" }), null,
                   ("X-LetheWake-Editor", "1"), ("X-Operator-Id", "alice")))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noSessionExecute.StatusCode);
            Assert.Equal(LocalOperatorSessionStore.RequiredCode,
                (await JsonAsync(noSessionExecute))["code"]!.GetValue<string>());
        }

        // Every rejection above left the ledger, evidence version, checkpoint and remote sink untouched.
        await AssertZeroRecoverySideEffectsAsync(host, seeded, label, beforeState!.Version, beforeCheckpoint);
        Assert.Equal(0, host.Sink.QueryAttempts);
        Assert.Equal(0, host.Sink.WriteAttempts);
    }

    [Fact]
    public async Task RecoveryWrites_WhenEditingDisabled_Return403EditingDisabled_AndStillAuditDenialWithZeroState()
    {
        await using var host = await RecoveryHost.CreateAsync(enableEditing: false);
        await host.Store.InitializeAsync(default);
        const string label = "fix05__lw_editing_disabled";
        var seeded = await host.SeedAllowedBatchAsync(label);
        var beforeState = await host.Store.ReadStateAsync(seeded.Anchor.Stream, default);
        var beforeCheckpoint = await host.Store.GetCheckpointAsync(seeded.Binding.Identity, default);

        // Session issuance itself obeys EnableV2Edit.
        using (var sessionAttempt = await host.SendAsync(HttpMethod.Post, "/api/recovery/session", null, null,
                   ("X-LetheWake-Editor", "1"), ("X-Operator-Id", "alice")))
        {
            Assert.Equal(HttpStatusCode.Forbidden, sessionAttempt.StatusCode);
            Assert.Equal("editing_disabled",
                (await JsonAsync(sessionAttempt))["code"]!.GetValue<string>());
            Assert.False(sessionAttempt.Headers.TryGetValues("Set-Cookie", out _));
        }

        using (var denied = await host.SendAsync(HttpMethod.Post,
                   $"/api/recovery/batches/{Uri.EscapeDataString(label)}/recheck", "{}", null,
                   ("X-LetheWake-Editor", "1"), ("X-Operator-Id", "alice")))
        {
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.True(denied.Headers.CacheControl?.NoStore ?? false);
            var json = await JsonAsync(denied);
            Assert.Equal("editing_disabled", json["code"]!.GetValue<string>());
            Assert.Equal("editing_disabled", json["error"]!.GetValue<string>());
        }

        var audits = await AuditAsync(host, label);
        var audit = Assert.Single(audits, a => a.ReasonCode == "editing_disabled");
        Assert.Equal("denied", audit.Outcome);
        Assert.Equal("recovery.recheck", audit.Action);
        Assert.Contains("SessionId=unverified", audit.Detail ?? "", StringComparison.Ordinal);

        await AssertZeroRecoverySideEffectsAsync(host, seeded, label, beforeState!.Version, beforeCheckpoint);
        Assert.Equal(0, host.Sink.QueryAttempts);
        Assert.Equal(0, host.Sink.WriteAttempts);
    }

    [Fact]
    public async Task ClassifyProjectBatchesReadOnlyAsync_SkipsMissingProviderTable_FailClosedWithoutThrowing()
    {
        var directory = Path.Combine(Path.GetTempPath(), "lw-w3fix05-missing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var dbPath = Path.Combine(directory, "state.db");
        var store = new SqliteStateStore(dbPath);
        try
        {
            await store.InitializeAsync(default);
            using var options = JsonDocument.Parse("{}");
            var connection = new PluginConnection("mes_oracle", "source", "example.absent", "missing-01",
                options.RootElement.Clone(), Path.GetTempPath());
            var config = SyncEngineServiceTests.CreateConfig(dbPath) with
            {
                Connections = new Dictionary<string, PluginConnection>(StringComparer.OrdinalIgnoreCase)
                {
                    ["mes_oracle"] = connection
                }
            };
            var registry = ConnectorRegistry.Create(Array.Empty<ISourceAdapter>(),
                new SyncEngineServiceTests.FakeDorisSink(), null);
            var service = new RecoveryReviewService(store, registry, new ManualClock(s_now));

            // Seed one batch for the table so the fail-closed projection is observable.
            const string label = "fix05__lw_missing_provider";
            var table = config.Tables.Single();
            var plan = TablePlan.Create(config, table);
            var target = BatchEvidenceTarget.FromConfig(plan.Identity, config, table);
            var batch = new TransferBatch(label, "w3-run", SyncMode.Full, "w3-split", 1, Digest, ExpectedRows,
                null, null, BatchStage.Dispatched)
            {
                SourceRowEnd = ExpectedRows
            };
            var anchor = RecoveryBatchAnchor.FromBatch(plan.Identity, target, batch);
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
                ObservedAtUtc = s_now,
                RemoteState = "VISIBLE",
                TransactionId = "txn-missing-provider",
                Rows = rows
            };
            var committed = await store.CommitAsync(new BatchEvidenceCommit
            {
                Identity = plan.Identity,
                Batch = batch,
                Evidence = evidence,
                ExpectedTarget = target,
                ExpectedVersion = 0,
                IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(
                    label, 1, "w3fix05-missing-" + Guid.NewGuid().ToString("N"))
            }, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, committed.Outcome);

            // Before the fix PlanCompiler.Binding threw for "example.absent", so the whole
            // classification returned 500. Now the table is skipped from the trusted plan index.
            var items = await service.ClassifyProjectBatchesReadOnlyAsync(config, "cfg-fix05-missing", default);
            var item = Assert.Single(items);
            Assert.Equal(label, item.Label);
            Assert.False(item.TrustedBinding);
            Assert.Equal("recovery_trusted_target_unavailable", item.BindingWarning);
            Assert.Equal(RecoveryBatchOutcome.Invalid, item.Outcome);
            Assert.False(item.Availability.CanExecuteSafeAction);
            Assert.Empty(item.AllowedSafeActions);
        }
        finally
        {
            TestDatabase.Release(dbPath);
            try
            {
                Directory.Delete(directory, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    // ---------------------------------------------------------------- session store unit boundary

    [Fact]
    public void LocalOperatorSessionStore_IssuesOpaqueIdsAndHashesSecretOnly_AndIsExpiringAndBounded()
    {
        var clock = new ManualClock(s_now);
        var store = new LocalOperatorSessionStore(clock, capacity: 2);
        var first = store.Issue("alice");
        var second = store.Issue("bob");
        Assert.Matches("^sess_[0-9a-f]{16}$", first.SessionId);
        Assert.Matches("^[0-9a-f]{64}$", first.Secret);
        Assert.Matches("^[0-9a-f]{64}$", second.Secret);
        Assert.NotEqual(first.SessionId, second.SessionId);
        Assert.NotEqual(first.Secret, second.Secret);
        Assert.Equal(TimeSpan.FromMinutes(30), store.Lifetime);
        Assert.Equal(s_now + TimeSpan.FromMinutes(30), first.ExpiresAtUtc);
        Assert.Equal("alice", first.DisplayName);
        Assert.DoesNotContain(first.Secret, first.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(first.Secret, second.ToString(), StringComparison.Ordinal);

        // The in-memory records contain only the SHA-256 hash, never the plaintext secret.
        var field = typeof(LocalOperatorSessionStore)
            .GetField("_records", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var records = Assert.IsAssignableFrom<IDictionary>(field!.GetValue(store));
        Assert.Equal(2, records.Count);
        foreach (DictionaryEntry entry in records)
        {
            Assert.DoesNotContain(first.Secret, entry.Key!.ToString() ?? "", StringComparison.Ordinal);
            var record = entry.Value!;
            foreach (var property in record.GetType().GetFields(BindingFlags.Instance |
                                                                BindingFlags.NonPublic | BindingFlags.Public))
            {
                var value = property.GetValue(record);
                if (value is string text)
                {
                    Assert.DoesNotContain(first.Secret, text, StringComparison.Ordinal);
                    Assert.DoesNotContain(second.Secret, text, StringComparison.Ordinal);
                }

                if (value is byte[] bytes)
                {
                    var hex = Convert.ToHexStringLower(bytes);
                    Assert.DoesNotContain(first.Secret, hex, StringComparison.Ordinal);
                    Assert.DoesNotContain(second.Secret, hex, StringComparison.Ordinal);
                }
            }
        }

        // Fixed-time comparison accepts the cookie and the exact header id, rejects the rest.
        var valid = store.Validate(first.Secret, first.SessionId);
        Assert.True(valid.IsValid);
        Assert.Equal(first.SessionId, valid.Session!.SessionId);
        Assert.Equal(LocalOperatorSessionStore.RequiredCode, store.Validate(null).Code);
        Assert.Equal(LocalOperatorSessionStore.RequiredCode, store.Validate("").Code);
        Assert.Equal(LocalOperatorSessionStore.InvalidCode, store.Validate("not-a-session").Code);
        Assert.Equal(LocalOperatorSessionStore.InvalidCode, store.Validate(first.Secret, second.SessionId).Code);
        Assert.True(store.Validate(first.Secret, null).IsValid);

        // Capacity 2: the oldest session is evicted and no longer validates.
        var third = store.Issue("carol");
        Assert.Equal(2, store.Count);
        Assert.Equal(LocalOperatorSessionStore.InvalidCode, store.Validate(first.Secret).Code);
        Assert.True(store.Validate(second.Secret).IsValid);
        Assert.True(store.Validate(third.Secret).IsValid);

        // Expiry is precise up to the configured lifetime and is reported as expired, not invalid.
        clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(LocalOperatorSessionStore.ExpiredCode, store.Validate(second.Secret).Code);
        Assert.Equal(LocalOperatorSessionStore.ExpiredCode, store.Validate(third.Secret).Code);
    }

    // ---------------------------------------------------------------- shared helpers

    private static async Task AssertZeroRecoverySideEffectsAsync(RecoveryHost host, SeededBatch seeded,
        string label, long expectedStateVersion, SyncWatermark? expectedCheckpoint)
    {
        var detail = await host.GetBatchAsync(label);
        Assert.Equal("Dispatched", detail["localStage"]!.GetValue<string>());
        Assert.Equal(expectedStateVersion,
            (await host.Store.ReadStateAsync(seeded.Anchor.Stream, default))!.Version);
        Assert.Equal(expectedCheckpoint,
            await host.Store.GetCheckpointAsync(seeded.Binding.Identity, default));
        Assert.Equal(0, host.Sink.QueryAttempts);
        Assert.Equal(0, host.Sink.WriteAttempts);
    }

    private static async Task<IReadOnlyList<RecoveryAuditEntry>> AuditAsync(RecoveryHost host, string label) =>
        await ((IRecoveryAuditStore)host.Store).ListRecoveryAuditAsync(host.Config.ProjectName, null, label, 100,
            default);

    private static async Task<JsonNode> JsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.False(string.IsNullOrWhiteSpace(text),
            $"Expected a JSON body, got HTTP {(int)response.StatusCode}");
        return JsonNode.Parse(text)!;
    }

    private static MappingOverride[] ConfirmedOverrides() =>
    [
        new MappingOverride
        {
            SourceColumn = "UNIT_EXT",
            TargetType = "DECIMAL(38, 20)",
            Confirmed = true,
            Reason = "ops-verified unit range"
        },
        new MappingOverride
        {
            SourceColumn = "QTY_EXT",
            TargetType = "DECIMAL(38, 6)",
            Confirmed = true,
            Reason = "ops-verified quantity range"
        },
        new MappingOverride
        {
            SourceColumn = "AMOUNT_EXT",
            TargetType = "DECIMAL(38, 6)",
            Confirmed = true,
            Reason = "ops-verified amount range"
        }
    ];

    private static TableSchema MappingSchema() => new(
        "MES",
        "ORDERS_EXT",
        [
            new ColumnSchema("ORDER_ID", CanonicalType.Decimal, "NUMBER", false, 18, 0, IsPrimaryKey: true),
            new ColumnSchema("UNIT_EXT", CanonicalType.Decimal, "NUMBER", true, null, 20),
            new ColumnSchema("QTY_EXT", CanonicalType.Decimal, "NUMBER", true, null, null),
            new ColumnSchema("AMOUNT_EXT", CanonicalType.Decimal, "NUMBER", true, null, 6),
            new ColumnSchema("NOTE", CanonicalType.String, "VARCHAR2", true, MaxLength: 100),
            new ColumnSchema("CREATE_TIME", CanonicalType.DateTime, "DATE", false)
        ],
        MappingFingerprint);

    private static string MappingConfigJson() => """
        {
          "FormatVersion": 1,
          "ProjectName": "w305-project",
          "StateDbPath": "__STATE_DB__",
          "Doris": {
            "Database": "w305_db",
            "PasswordEnv": "LETHEWAKE_W305_FIX05_DORIS",
            "Username": "root",
            "QueryHost": "127.0.0.1",
            "QueryPort": 9030,
            "FeHttpEndpoints": "http://127.0.0.1:8030",
            "Compression": "None"
          },
          "Sources": {
            "src": {
              "Kind": "Oracle",
              "InstanceId": "w305-oracle",
              "ConnectionStringEnv": "LETHEWAKE_W305_FIX05_ORACLE",
              "FetchSizeBytes": 4194304,
              "CommandTimeoutSeconds": 300
            }
          },
          "Tables": [
            {
              "Name": "orders_ext",
              "PipelineId": "pipe-ext",
              "SourceName": "src",
              "SourceTable": "ORDERS_EXT",
              "TargetTable": "ods_orders_ext",
              "PrimaryKeys": ["ORDER_ID"],
              "Parallelism": 1,
              "WriteParallelism": 1,
              "BatchRowCount": 100,
              "MappingOverrides": []
            }
          ]
        }
        """;

    private sealed class UnitExtSource : ISourceAdapter
    {
        public SourceKind Kind => SourceKind.Oracle;

        public Task TestConnectionAsync(SourceConnectionConfig connection, CancellationToken ct) =>
            Task.CompletedTask;

        public Task<TableSchema> DescribeTableAsync(SourceConnectionConfig connection, TableSyncConfig table,
            CancellationToken ct) => Task.FromResult(MappingSchema());

        public Task<IReadOnlyList<SplitSpec>> PlanFullSplitsAsync(SourceConnectionConfig connection,
            TableSyncConfig table, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SplitSpec>>([new FullScanSplit("all")]);

        public IAsyncEnumerable<RowRecord> ReadSplitAsync(SourceConnectionConfig connection, TableSyncConfig table,
            SplitSpec split, CancellationToken ct) => throw new NotSupportedException();

        public IAsyncEnumerable<RowRecord> ReadIncrementalAsync(SourceConnectionConfig connection,
            TableSyncConfig table, SyncWatermark? watermark, CancellationToken ct) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<RowRecord> ReadPartitionAsync(SourceConnectionConfig connection,
            TableSyncConfig table, DateOnly partitionDay, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
            SourceConnectionConfig connection, TableSyncConfig table, DateOnly fromDay, DateOnly toDay,
            CancellationToken ct) => throw new NotSupportedException();

        public Task AcknowledgeWatermarkAsync(SourceConnectionConfig connection, TableSyncConfig table,
            SyncWatermark watermark, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class MappingHost : IAsyncDisposable
    {
        private readonly string _directory;

        private MappingHost(string directory)
        {
            _directory = directory;
            ConfigPath = Path.Combine(directory, "config.json");
            StateDbPath = Path.Combine(directory, "state.db");
        }

        internal string ConfigPath { get; }
        internal string StateDbPath { get; }
        internal UnitExtSource Source { get; } = new();
        internal SyncEngineServiceTests.FakeDorisSink Sink { get; } = new();
        internal SqliteStateStore Store { get; private set; } = null!;
        internal SyncEngineService Engine { get; private set; } = null!;
        internal LetheWakeConfig Config { get; private set; } = null!;
        internal WebApplication App { get; private set; } = null!;
        internal HttpClient Client { get; private set; } = null!;

        internal static async Task<MappingHost> CreateAsync()
        {
            var directory = Path.Combine(Path.GetTempPath(), "lw-w3fix05-map-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var host = new MappingHost(directory);
            var json = MappingConfigJson()
                .Replace("__STATE_DB__", host.StateDbPath.Replace('\\', '/'), StringComparison.Ordinal);
            await File.WriteAllTextAsync(host.ConfigPath, json, new UTF8Encoding(false));
            await host.StartAsync();
            return host;
        }

        private async Task StartAsync()
        {
            Config = (await HostConfiguration.ReadAsync(ConfigPath, default)).Config;
            Store = new SqliteStateStore(StateDbPath);
            var registry = ConnectorRegistry.Create(new ISourceAdapter[] { Source }, Sink);
            Engine = new SyncEngineService(registry, Store);
            App = LetheWakeWebApp.Create(registry,
                ["--urls", "http://127.0.0.1:0", "--Logging:EventLog:LogLevel:Default", "None"],
                Config, Engine, Store, [], configFilePath: ConfigPath);
            await App.StartAsync();
            Client = new HttpClient { BaseAddress = new Uri(App.Urls.First()) };
            Client.DefaultRequestHeaders.Add("X-LetheWake-Format", "2");
        }

        internal async Task<JsonNode> GetMappingAsync()
        {
            using var response = await Client.GetAsync($"/api/tables/{MappingTable}/mapping");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await JsonAsync(response);
        }

        internal async Task<HttpResponseMessage> PutMappingAsync(string bodyJson, string ifMatch, string catalog,
            Action<HttpRequestMessage>? configure = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/tables/{MappingTable}/mapping")
            {
                Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("If-Match", "\"" + ifMatch + "\"");
            request.Headers.TryAddWithoutValidation("X-Catalog-Version", catalog);
            configure?.Invoke(request);
            return await Client.SendAsync(request);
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
                TestDatabase.Release(StateDbPath);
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

        public override Task<StreamLoadResult> WriteStreamLoadAsync(
            DorisSinkConfig sink, TableSyncConfig table, ReadOnlyMemory<byte> payload, string label,
            CompressionKind compression, string? temporaryPartitionName, CancellationToken ct)
        {
            WriteAttempts++;
            throw new InvalidOperationException("unexpected_remote_put");
        }

        public Task<BatchTransportOutcome> WriteStreamLoadDetailedAsync(
            DorisSinkConfig sink, TableSyncConfig table, ReadOnlyMemory<byte> payload, string label,
            CompressionKind compression, string? temporaryPartitionName, CancellationToken ct)
        {
            WriteAttempts++;
            throw new InvalidOperationException("unexpected_remote_put");
        }

        public Task<BatchTransportOutcome> QueryLoadDetailedAsync(
            DorisSinkConfig sink, string label, CancellationToken ct)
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
            var directory = Path.Combine(Path.GetTempPath(), "lw-w3fix05-rec-" + Guid.NewGuid().ToString("N"));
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
            var batch = new TransferBatch(label, "w3-run", SyncMode.Full, "w3-split", 1, Digest, ExpectedRows, null,
                null, BatchStage.Dispatched)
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
                TransactionId = "txn-" + label,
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
                    label, 1, "w3fix05-" + Guid.NewGuid().ToString("N"))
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
            Assert.True(response.Headers.CacheControl?.NoStore ?? false);
            Assert.True(response.Headers.TryGetValues("Set-Cookie", out var setCookies));
            var raw = Assert.Single(setCookies);
            Assert.StartsWith("lw_recovery_session=", raw, StringComparison.Ordinal);
            Assert.EndsWith("; HttpOnly; SameSite=Strict; Path=/api/recovery", raw, StringComparison.Ordinal);
            var cookie = raw.Split(';', 2)[0];
            var secret = cookie["lw_recovery_session=".Length..];
            Assert.Matches("^[0-9a-f]{64}$", secret);
            var json = await JsonAsync(response);
            Assert.True(json["ok"]!.GetValue<bool>());
            var sessionId = json["sessionId"]!.GetValue<string>();
            Assert.Matches("^sess_[0-9a-f]{16}$", sessionId);
            var issuedAt = json["issuedAtUtc"]!.GetValue<DateTimeOffset>();
            var expiresAt = json["expiresAtUtc"]!.GetValue<DateTimeOffset>();
            Assert.Equal(TimeSpan.FromMinutes(30), expiresAt - issuedAt);
            return new SessionInfo(sessionId, secret, cookie, json["displayName"]!.GetValue<string>(), issuedAt,
                expiresAt);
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
