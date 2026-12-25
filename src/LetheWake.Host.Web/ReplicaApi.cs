using LetheWake.Contracts;
using LetheWake.Core.Localization;
using LetheWake.Core.Recovery;

namespace LetheWake.Host.Web;

public static partial class LetheWakeWebApp
{
    private sealed record ReplicaRequest(string Project, string Version, string View, string Expected,
        string Action, string? Generation, bool SingleReplica, bool AllowEmpty);
    private sealed record ReplicaApproval(string Table, string Session, ReplicaRequest Request, DateTimeOffset Expires);
    private sealed record ReplicaConfirmation(string Token, bool Confirmed);

    private static string ReplicaCode(Exception ex) => ex switch
    {
        InvalidOperationException e when e.Message == "config_version_conflict" ||
            (e.Message.StartsWith("snapshot_", StringComparison.Ordinal) && e.Message.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) => e.Message,
        IOException => "snapshot_busy",
        _ => "snapshot_failed"
    };

    private static void MapReplicaApi(WebApiRegistrationContext ctx, LocalOperatorSessionStore sessions)
    {
        const string path = "/api/recovery/replicas/{name}";
        var clock = ctx.TimeProvider ?? TimeProvider.System;
        var approvals = new Dictionary<string, ReplicaApproval>(StringComparer.Ordinal);
        var jobs = new Dictionary<string, string>(StringComparer.Ordinal);
        var gate = new object();

        static IResult Error(string code, int status = 409) => Results.Json(new { error = code }, statusCode: status);

        IResult? Guard(HttpContext http, out string session)
        {
            session = "";
            http.Response.Headers.CacheControl = "no-store";
            if (!LocalWriteGuard.Allows(http)) return LocalWriteGuard.Forbidden(http);
            if (!ctx.EnableV2Edit) return Error("editing_disabled", 403);
            var header = LocalOperatorSessionStore.ReadSessionHeader(http);
            var check = sessions.Validate(LocalOperatorSessionStore.ReadCookieSecret(http), header);
            if (!check.IsValid || string.IsNullOrEmpty(header)) return Error("recovery_session_required", 403);
            session = check.SessionId!;
            return null;
        }

        WebTaskSnapshot? Job(string view)
        {
            lock (gate)
                return jobs.TryGetValue(view, out var id) ? ctx.TaskManager.ListRecent(100)
                    .FirstOrDefault(job => job.TaskId == id) : null;
        }

        ctx.Endpoints.MapGet(path, async (HttpContext http, string name, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var snapshot = ctx.RequestSnapshot(http);
            var config = snapshot.Config;
            var table = config.Tables.SingleOrDefault(t => t.Name == name);
            if (table is null) return Error("snapshot_not_found", 404);
            try
            {
                var service = ReplicaService.Resolve(ctx.Registry, config, table);
                var catalog = await service.CatalogAsync(config, table, ct);
                return Results.Ok(new
                {
                    project = config.ProjectName, version = snapshot.Version, catalog,
                    canEdit = ctx.EnableV2Edit && LocalWriteGuard.Allows(http),
                    job = Job(catalog.Current.View)
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Error(ReplicaCode(ex));
            }
        });

        ctx.Endpoints.MapPost(path + "/prepare", async (HttpContext http, string name, ReplicaRequest body, CancellationToken ct) =>
        {
            if (Guard(http, out var session) is { } denied) return denied;
            var snapshot = ctx.RequestSnapshot(http);
            var config = snapshot.Config;
            if (snapshot.Version != body.Version || config.ProjectName != body.Project)
                return Error("config_version_conflict");
            var table = config.Tables.SingleOrDefault(t => t.Name == name);
            if (table is null) return Error("snapshot_not_found", 404);
            try
            {
                var service = ReplicaService.Resolve(ctx.Registry, config, table);
                var catalog = await service.CatalogAsync(config, table, ct);
                if (body.View != catalog.Current.View || body.Expected != catalog.Current.Active)
                    return Error("snapshot_stale_generation");
                if (Job(body.View)?.Status == "Running") return Error("snapshot_busy");
                if (body.Action is "publish" or "rollback")
                {
                    var receipt = body.Action == "rollback" ? catalog.Rollback :
                        catalog.Candidates.SingleOrDefault(r => r.Generation == body.Generation);
                    if (receipt is null || receipt.Generation != body.Generation || body.SingleReplica)
                        return Error("snapshot_invalid_transition");
                    if (receipt.Rows == 0 && !body.AllowEmpty) return Error("snapshot_empty_confirmation");
                }
                else if (body.Action is not ("rebuild" or "refresh") || body.Generation is not null ||
                         body.AllowEmpty || (body.Action == "refresh" && body.Expected == "none"))
                    return Error("snapshot_invalid_action", 400);

                var token = Guid.NewGuid().ToString("N");
                lock (gate)
                {
                    var now = clock.GetUtcNow();
                    foreach (var key in approvals.Where(p => p.Value.Expires <= now ||
                        p.Value.Session == session && p.Value.Table == name).Select(p => p.Key).ToArray())
                        approvals.Remove(key);
                    if (approvals.Count >= 128) return Error("snapshot_busy", 429);
                    approvals[token] = new(name, session, body, now.AddMinutes(2));
                }
                return Results.Ok(new { token });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Error(ReplicaCode(ex));
            }
        });

        ctx.Endpoints.MapPost(path + "/execute", (HttpContext http, string name, ReplicaConfirmation body) =>
        {
            if (Guard(http, out var session) is { } denied) return denied;
            if (!body.Confirmed || string.IsNullOrEmpty(body.Token)) return Error("snapshot_confirmation_required", 400);
            var snapshot = ctx.RequestSnapshot(http);
            var config = snapshot.Config;
            lock (gate)
            {
                if (!approvals.TryGetValue(body.Token, out var approval) || approval.Session != session ||
                    approval.Table != name || approval.Expires <= clock.GetUtcNow())
                    return Error("snapshot_approval_expired");
                approvals.Remove(body.Token);
                var request = approval.Request;
                bool Current() => ctx.ConfigStore.Snapshot.Version == request.Version;
                if (config.ProjectName != request.Project || snapshot.Version != request.Version || !Current())
                    return Error("config_version_conflict");
                var table = config.Tables.SingleOrDefault(t => t.Name == name);
                if (table is null) return Error("snapshot_not_found", 404);
                if (Job(request.View)?.Status == "Running") return Error("snapshot_busy");
                var task = ctx.TaskManager.Start("replica-" + request.Action, name, async ct =>
                {
                    try
                    {
                        var service = ReplicaService.Resolve(ctx.Registry, config, table);
                        var result = await service.RunCheckedAsync(config, table, request.Action, request.Generation,
                            request.Expected, request.AllowEmpty, ct, request.SingleReplica, Current);
                        var r = result.Receipt!;
                        var key = request.Action is "publish" or "rollback" ? "web.replica.switched" : "web.replica.built";
                        string[] args = [r.Generation[..8], r.Rows.ToString(System.Globalization.CultureInfo.InvariantCulture)];
                        return new TaskSummary(Messages.Format(Messages.Resolve(null, config.Language), key, args), key, args);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        var code = ReplicaCode(ex);
                        ctx.Log?.Info($"replica_action_failed action={request.Action} code={code} type={ex.GetType().Name}");
                        throw new InvalidOperationException(code);
                    }
                }, snapshot.Version, ctx.Registry.CatalogVersion);
                jobs[request.View] = task.TaskId;
                return Results.Ok(task);
            }
        });
    }
}
