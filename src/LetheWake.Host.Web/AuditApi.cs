using LetheWake.Core;
using LetheWake.Core.Reconciliation;

namespace LetheWake.Host.Web;

public static partial class LetheWakeWebApp
{
    private sealed record PolicyRequest(string Project, string Version, LetheWake.Contracts.VerificationPolicy Policy);
    private sealed record AuditRequest(string Project, string Version, bool Confirmed);

    private static void MapAuditApi(WebApiRegistrationContext ctx, LocalOperatorSessionStore sessions)
    {
        const string path = "/api/recovery/comparison/{name}";
        ctx.Endpoints.MapGet(path, (HttpContext http, string name, int? page, string? kind) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var snapshot = ctx.RequestSnapshot(http);
            var table = snapshot.Config.Tables.SingleOrDefault(t => t.Name == name);
            if (table == null || page is < 1) return Results.BadRequest(new { error = "audit_invalid" });
            try
            {
                var result = FullAudit.Page(snapshot.Config,table,page ?? 1, kind);
                return Results.Ok(new
                {
                    result, snapshot.Version, project = snapshot.Config.ProjectName,
                    policy = table.Verification ?? new LetheWake.Contracts.VerificationPolicy(),
                    canRun = ctx.EnableV2Edit && LocalWriteGuard.Allows(http),
                    canEdit = ctx.EnableV2Edit && LocalWriteGuard.Allows(http) && ctx.ConfigStore.IsWritable,
                    job = ctx.TaskManager.ListRecent(100).FirstOrDefault(t =>
                        t.Action == "compare" && t.Target == name && t.ConfigVersion == snapshot.Version)
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Results.Conflict(new { error = "audit_unavailable" });
            }
        });
        ctx.Endpoints.MapPut(path, async (HttpContext http, string name, PolicyRequest request, CancellationToken ct) =>
        {
            if (!ctx.EnableV2Edit || !ctx.ConfigStore.IsWritable || !LocalWriteGuard.Allows(http))
                return LocalWriteGuard.Forbidden(http);
            var header = LocalOperatorSessionStore.ReadSessionHeader(http);
            if (string.IsNullOrEmpty(header) || !sessions.Validate(LocalOperatorSessionStore.ReadCookieSecret(http), header).IsValid)
                return Results.Json(new { error="recovery_session_required" },statusCode:403);
            var snapshot = ctx.RequestSnapshot(http);
            if (request.Policy == null || request.Project != snapshot.Config.ProjectName ||
                request.Version != snapshot.Version || !snapshot.Config.Tables.Any(t => t.Name == name))
                return Results.Conflict(new { error="config_version_conflict" });
            try
            {
                _ = new ComparisonBudget(request.Policy);
                await ctx.ConfigStore.SaveVerificationAsync(name, request.Version, request.Policy, ct);
                return Results.Ok(new { ok = true });
            }
            catch (InvalidOperationException)
            {
                return Results.Conflict(new { error = "audit_invalid" });
            }
        });
        ctx.Endpoints.MapPost(path, (HttpContext http, string name, AuditRequest request) =>
        {
            if (!ctx.EnableV2Edit || !LocalWriteGuard.Allows(http)) return LocalWriteGuard.Forbidden(http);
            var header = LocalOperatorSessionStore.ReadSessionHeader(http);
            if (string.IsNullOrEmpty(header) || !sessions.Validate(LocalOperatorSessionStore.ReadCookieSecret(http), header).IsValid)
                return Results.Json(new { error="recovery_session_required" },statusCode:403);
            var snapshot = ctx.RequestSnapshot(http);
            var table = snapshot.Config.Tables.SingleOrDefault(t => t.Name == name);
            if (table == null || !request.Confirmed || snapshot.Version != request.Version ||
                snapshot.Config.ProjectName != request.Project || ctx.Engine is not SyncEngineService engine)
                return Results.Conflict(new { error="audit_invalid" });
            return Results.Ok(ctx.TaskManager.Start("compare",name,async ct =>
            {
                try
                {
                    var result = await engine.Audit.RunAsync(snapshot.Config,table,ct);
                    return new TaskSummary(result.State,"web.audit."+result.State,[]);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ctx.Log?.Info($"comparison_failed type={ex.GetType().Name}");
                    throw new InvalidOperationException("audit_unavailable");
                }
            },snapshot.Version,ctx.Registry.CatalogVersion));
        });
    }
}
