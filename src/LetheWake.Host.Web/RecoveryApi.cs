using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Recovery;

namespace LetheWake.Host.Web;

public static partial class LetheWakeWebApp
{
    /// <summary>
    /// W3 R-mainline endpoints. GET handlers use only read-only SQLite snapshots and never write,
    /// initialize, approve or dispatch. W3 Fix01 splits the former combined plan/execute path:
    /// <c>POST .../plan</c> is a read-only preview that never issues an approval, <c>.../approve</c>
    /// explicitly issues a session-bound one-shot token, and <c>.../execute</c> consumes it under
    /// the target lock after fresh config/mapping/target/evidence checks. Every mutating endpoint
    /// is gated by the unified local-write guard, EnableV2Edit and a server-verified local session.
    /// </summary>
    static partial void MapW3RecoveryApi(WebApiRegistrationContext ctx)
    {
        var service = new RecoveryReviewService(ctx.StateStore, ctx.Registry, ctx.TimeProvider);
        var approvals = new RecoveryApprovalStore(ctx.TimeProvider);
        var sessions = new LocalOperatorSessionStore(ctx.TimeProvider);
        MapReplicaApi(ctx, sessions);
        MapAuditApi(ctx, sessions);

        static string? ResolveOperator(HttpContext http)
        {
            var header = http.Request.Headers["X-Operator-Id"];
            if (header.Count > 1)
            {
                return null;
            }

            var raw = header.ToString();
            if (string.IsNullOrWhiteSpace(raw))
            {
                // Local Web console default. It is still bound into every approval and audit row.
                return "local-console";
            }

            var trimmed = raw.Trim();
            return RecoveryReviewService.IsReliableOperator(trimmed) ? trimmed : null;
        }

        static string ResolveDisplayName(HttpContext http, string? bodyDisplayName)
        {
            var header = http.Request.Headers["X-Operator-Id"];
            if (header.Count == 1)
            {
                var raw = header.ToString().Trim();
                if (RecoveryReviewService.IsReliableOperator(raw))
                {
                    return raw;
                }
            }

            if (bodyDisplayName is not null && RecoveryReviewService.IsReliableOperator(bodyDisplayName))
            {
                return bodyDisplayName;
            }

            // Display-only fallback; it is never an authorization identity.
            return LocalOperatorSessionStore.DefaultDisplayName;
        }

        static IResult Failure(RecoveryReviewException ex) => Results.Json(new
        {
            available = true,
            error = ex.Code,
            code = ex.Code,
            auditId = ex.AuditId,
            executed = false,
            executedAnySwitch = false,
            remoteWritesIssued = false,
            resendIssued = false,
            watermarkAdvanced = false,
            sourceLogAcknowledged = false,
            downstreamRefreshed = false,
            targetPartitionReplaced = false
        }, statusCode: ex.StatusCode);

        static IResult EditingDisabled(HttpContext http)
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { error = "editing_disabled", code = "editing_disabled" },
                statusCode: StatusCodes.Status403Forbidden);
        }

        static IResult SessionFailure(string code, string? auditId) => Results.Json(new
        {
            available = true,
            error = code,
            code,
            auditId,
            executed = false,
            executedAnySwitch = false,
            remoteWritesIssued = false,
            resendIssued = false,
            watermarkAdvanced = false,
            sourceLogAcknowledged = false,
            downstreamRefreshed = false,
            targetPartitionReplaced = false
        }, statusCode: StatusCodes.Status403Forbidden);

        async Task<string?> AppendDenialAuditAsync(HttpContext http, HostConfiguration snapshot, string label,
            string action, string reasonCode, string? sessionId, string detail, CancellationToken ct)
        {
            try
            {
                // Resolve the batch from the same read-only snapshot; no ledger or config write.
                var batch = await service.GetAsync(snapshot.Config, snapshot.Version, label,
                    enableEditing: false, operatorId: null, ct).ConfigureAwait(false);
                if (batch is null)
                {
                    return null;
                }

                var identity = batch.Anchor.Identity;
                var now = (ctx.TimeProvider ?? TimeProvider.System).GetUtcNow();
                // Only the server-verified session id (or the literal "unverified") is recorded;
                // the cookie secret and any approval token are never part of an audit row.
                var sessionLabel = string.IsNullOrWhiteSpace(sessionId) ? "unverified" : sessionId;
                var entry = new RecoveryReviewAuditEntry
                {
                    AuditId = Guid.NewGuid().ToString("N"),
                    OccurredAtUtc = now,
                    ProjectName = identity.ProjectName,
                    PipelineId = identity.PipelineId,
                    MappingHash = identity.MappingHash,
                    TargetKey = identity.TargetKey,
                    Action = action,
                    Outcome = "denied",
                    Label = batch.Label,
                    OperatorId = ResolveOperator(http),
                    ConfigVersion = snapshot.Version,
                    EvidenceVersion = batch.EvidenceVersion,
                    ReasonCode = reasonCode,
                    Detail = $"SessionId={sessionLabel};{detail}"
                };
                if (ctx.StateStore is IRecoveryReviewAuditStore reviewAuditStore)
                {
                    await reviewAuditStore.AppendReviewAuditAsync(entry, ct).ConfigureAwait(false);
                }
                else if (ctx.StateStore is IRecoveryAuditStore contractAuditStore)
                {
                    await contractAuditStore.AppendRecoveryAuditAsync(new RecoveryAuditEntry
                    {
                        AuditId = entry.AuditId,
                        OccurredAtUtc = entry.OccurredAtUtc,
                        ProjectName = entry.ProjectName,
                        PipelineId = entry.PipelineId,
                        MappingHash = entry.MappingHash,
                        TargetKey = entry.TargetKey,
                        Action = entry.Action,
                        Outcome = entry.Outcome,
                        Label = entry.Label,
                        OperatorId = entry.OperatorId,
                        ConfigVersion = entry.ConfigVersion,
                        EvidenceVersion = entry.EvidenceVersion,
                        ReasonCode = entry.ReasonCode,
                        Detail = entry.Detail,
                        FormatVersion = entry.FormatVersion
                    }, ct).ConfigureAwait(false);
                }
                else
                {
                    return null;
                }

                return entry.AuditId;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A denial audit is best effort: it can never turn a 403 into a 500 or a write.
                return null;
            }
        }

        static async Task<string?> ReadSessionDisplayNameAsync(HttpContext http, CancellationToken ct)
        {
            var request = http.Request;
            if (request.ContentLength == 0)
            {
                return null;
            }

            if (request.ContentLength is null && !request.Headers.ContainsKey("Transfer-Encoding"))
            {
                return null;
            }

            if (request.ContentLength is > 16384)
            {
                return null;
            }

            try
            {
                using var reader = new StreamReader(request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
                    bufferSize: 1024, leaveOpen: true);
                const int limit = 16384;
                var buffer = new char[limit + 1];
                var count = 0;
                while (count < buffer.Length)
                {
                    var read = await reader.ReadAsync(buffer.AsMemory(count, buffer.Length - count), ct)
                        .ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    count += read;
                }

                if (count == 0 || count > limit)
                {
                    return null;
                }

                using var document = JsonDocument.Parse(new string(buffer, 0, count));
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("displayName", out var name) &&
                    name.ValueKind == JsonValueKind.String)
                {
                    return name.GetString();
                }

                return null;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException)
            {
                return null;
            }
        }

        ctx.Endpoints.MapPost("/api/recovery/session", async (HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!LocalWriteGuard.Allows(http))
            {
                return LocalWriteGuard.Forbidden(http);
            }

            if (!ctx.EnableV2Edit)
            {
                return EditingDisabled(http);
            }

            var bodyDisplayName = await ReadSessionDisplayNameAsync(http, ct).ConfigureAwait(false);
            var issue = sessions.Issue(ResolveDisplayName(http, bodyDisplayName));
            http.Response.Headers.Append("Set-Cookie", LocalOperatorSessionStore.BuildSetCookie(issue.Secret));
            return Results.Json(new
            {
                ok = true,
                sessionId = issue.SessionId,
                displayName = issue.DisplayName,
                issuedAtUtc = issue.IssuedAtUtc,
                expiresAtUtc = issue.ExpiresAtUtc
            }, statusCode: StatusCodes.Status200OK);
        });

        ctx.Endpoints.MapGet("/api/recovery/batches",
            async (HttpContext http, string? table, string? pipelineId, string? status, int? page,
                int? pageSize, string? q, CancellationToken ct) =>
        {
            try
            {
                var snapshot = ctx.RequestSnapshot(http);
                var result = await service.ListAsync(snapshot.Config, snapshot.Version, new RecoveryReviewQuery
                {
                    Table = table,
                    PipelineId = pipelineId,
                    Status = status,
                    Page = page ?? 1,
                    PageSize = pageSize ?? 20,
                    Q = q
                }, ctx.EnableV2Edit, ResolveOperator(http), ct);
                return Results.Ok(result);
            }
            catch (RecoveryReviewException ex)
            {
                return Failure(ex);
            }
        });

        ctx.Endpoints.MapGet("/api/recovery/batches/{label}",
            async (HttpContext http, string label, CancellationToken ct) =>
        {
            try
            {
                var snapshot = ctx.RequestSnapshot(http);
                var result = await service.GetAsync(snapshot.Config, snapshot.Version, label,
                    ctx.EnableV2Edit, ResolveOperator(http), ct);
                return result is null
                    ? Results.NotFound(new { error = "recovery_batch_not_found", code = "recovery_batch_not_found" })
                    : Results.Ok(result);
            }
            catch (RecoveryReviewException ex)
            {
                return Failure(ex);
            }
        });

        ctx.Endpoints.MapPost("/api/recovery/batches/{label}/recheck",
            async (HttpContext http, string label, RecoveryReviewRecheckRequest? body, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                var snapshot = ctx.RequestSnapshot(http);
                if (!LocalWriteGuard.Allows(http))
                {
                    await AppendDenialAuditAsync(http, snapshot, label, "recovery.recheck", "local_editor_only", null,
                        "local_editor_guard_rejected", ct).ConfigureAwait(false);
                    return LocalWriteGuard.Forbidden(http);
                }

                if (!ctx.EnableV2Edit)
                {
                    await AppendDenialAuditAsync(http, snapshot, label, "recovery.recheck", "editing_disabled", null,
                        "editing_disabled", ct).ConfigureAwait(false);
                    return EditingDisabled(http);
                }

                var check = sessions.Validate(LocalOperatorSessionStore.ReadCookieSecret(http),
                    LocalOperatorSessionStore.ReadSessionHeader(http));
                if (!check.IsValid)
                {
                    var auditId = await AppendDenialAuditAsync(http, snapshot, label, "recovery.recheck", check.Code,
                        check.SessionId, "session_validation_failed", ct).ConfigureAwait(false);
                    return SessionFailure(check.Code, auditId);
                }

                try
                {
                    var result = await service.RecheckAsync(snapshot.Config, snapshot.Version, label,
                        body?.ToExpectation(), ctx.EnableV2Edit, ResolveOperator(http),
                        () => ctx.ConfigStore.Snapshot.Version, ct);
                    if (result.RecheckSucceeded && result.ReasonCode == "recheck_evidence_appended")
                    {
                        ctx.Log?.Info($"Recovery recheck appended evidence only: label={label}");
                    }

                    return Results.Ok(result);
                }
                catch (RecoveryReviewException ex)
                {
                    if (ex.AuditId is null)
                    {
                        var auditId = await AppendDenialAuditAsync(http, snapshot, label, "recovery.recheck",
                            ex.Code, check.SessionId, "service_rejected", ct).ConfigureAwait(false);
                        if (auditId is not null)
                        {
                            return Failure(new RecoveryReviewException(ex.Code, ex.StatusCode, auditId));
                        }
                    }

                    return Failure(ex);
                }
            });

        ctx.Endpoints.MapPost("/api/recovery/batches/{label}/plan",
            async (HttpContext http, string label, RecoveryReviewExpectation? body, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                try
                {
                    // Read-only preview: this path never receives the approval store and never issues a token.
                    var snapshot = ctx.RequestSnapshot(http);
                    var result = await service.PreviewPlanAsync(snapshot.Config, snapshot.Version, label,
                        body, ctx.EnableV2Edit, ResolveOperator(http), ct);
                    return Results.Ok(result);
                }
                catch (RecoveryReviewException ex)
                {
                    return Failure(ex);
                }
            });

        ctx.Endpoints.MapPost("/api/recovery/batches/{label}/approve",
            async (HttpContext http, string label, RecoveryReviewExpectation? body, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                const string action = "recovery.acknowledge_verified_batch";
                var snapshot = ctx.RequestSnapshot(http);
                if (!LocalWriteGuard.Allows(http))
                {
                    await AppendDenialAuditAsync(http, snapshot, label, action, "local_editor_only", null,
                        "local_editor_guard_rejected", ct).ConfigureAwait(false);
                    return LocalWriteGuard.Forbidden(http);
                }

                if (!ctx.EnableV2Edit)
                {
                    await AppendDenialAuditAsync(http, snapshot, label, action, "editing_disabled", null,
                        "editing_disabled", ct).ConfigureAwait(false);
                    return EditingDisabled(http);
                }

                var check = sessions.Validate(LocalOperatorSessionStore.ReadCookieSecret(http),
                    LocalOperatorSessionStore.ReadSessionHeader(http));
                if (!check.IsValid)
                {
                    var auditId = await AppendDenialAuditAsync(http, snapshot, label, action, check.Code,
                        check.SessionId, "session_validation_failed", ct).ConfigureAwait(false);
                    return SessionFailure(check.Code, auditId);
                }

                try
                {
                    var result = await service.IssueApprovalAsync(snapshot.Config, snapshot.Version, label, body,
                        approvals, ctx.EnableV2Edit, ResolveOperator(http), check.SessionId!, ct);
                    ctx.Log?.Info($"Recovery approval issued: label={label}; session={check.SessionId}");
                    return Results.Ok(result);
                }
                catch (RecoveryReviewException ex)
                {
                    if (ex.AuditId is null)
                    {
                        var auditId = await AppendDenialAuditAsync(http, snapshot, label, action, ex.Code,
                            check.SessionId, "service_rejected", ct).ConfigureAwait(false);
                        if (auditId is not null)
                        {
                            return Failure(new RecoveryReviewException(ex.Code, ex.StatusCode, auditId));
                        }
                    }

                    return Failure(ex);
                }
            });

        ctx.Endpoints.MapPost("/api/recovery/batches/{label}/execute",
            async (HttpContext http, string label, RecoveryReviewExecuteRequest body, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                const string action = "recovery.acknowledge_verified_batch";
                var frozen = ctx.RequestSnapshot(http);
                if (!LocalWriteGuard.Allows(http))
                {
                    await AppendDenialAuditAsync(http, frozen, label, action, "local_editor_only", null,
                        "local_editor_guard_rejected", ct).ConfigureAwait(false);
                    return LocalWriteGuard.Forbidden(http);
                }

                if (!ctx.EnableV2Edit)
                {
                    await AppendDenialAuditAsync(http, frozen, label, action, "editing_disabled", null,
                        "editing_disabled", ct).ConfigureAwait(false);
                    return EditingDisabled(http);
                }

                var check = sessions.Validate(LocalOperatorSessionStore.ReadCookieSecret(http),
                    LocalOperatorSessionStore.ReadSessionHeader(http));
                if (!check.IsValid)
                {
                    var auditId = await AppendDenialAuditAsync(http, frozen, label, action, check.Code,
                        check.SessionId, "session_validation_failed", ct).ConfigureAwait(false);
                    return SessionFailure(check.Code, auditId);
                }

                try
                {
                    var result = await service.ExecuteAsync(frozen.Config, frozen.Version, label, body,
                        approvals, ctx.EnableV2Edit, ResolveOperator(http), check.SessionId,
                        () => ctx.ConfigStore.Snapshot.Version, ct);
                    ctx.Log?.Info($"Recovery execute applied locally: label={label}; audit={result.AuditId}");
                    return Results.Ok(result);
                }
                catch (RecoveryReviewException ex)
                {
                    if (ex.AuditId is null)
                    {
                        var auditId = await AppendDenialAuditAsync(http, frozen, label, action, ex.Code,
                            check.SessionId, "service_rejected", ct).ConfigureAwait(false);
                        if (auditId is not null)
                        {
                            return Failure(new RecoveryReviewException(ex.Code, ex.StatusCode, auditId));
                        }
                    }

                    return Failure(ex);
                }
            });

        ctx.Endpoints.MapGet("/api/recovery/audit",
            async (HttpContext http, string? pipelineId, string? label, int? limit, CancellationToken ct) =>
            {
                if (ctx.StateStore is not IRecoveryAuditStore auditStore)
                {
                    return Results.Json(new { available = false, error = "durable_state_required", code = "durable_state_required" },
                        statusCode: 503);
                }

                var snapshot = ctx.RequestSnapshot(http);
                var bounded = Math.Clamp(limit ?? 100, 1, 500);
                var items = await auditStore.ListRecoveryAuditAsync(snapshot.Config.ProjectName,
                    string.IsNullOrWhiteSpace(pipelineId) ? null : pipelineId.Trim(),
                    string.IsNullOrWhiteSpace(label) ? null : label.Trim(), bounded, ct);
                return Results.Ok(new
                {
                    available = true,
                    projectName = snapshot.Config.ProjectName,
                    count = items.Count,
                    limit = bounded,
                    items
                });
            });
    }
}
