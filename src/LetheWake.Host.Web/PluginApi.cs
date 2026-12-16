using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Plugins;

namespace LetheWake.Host.Web;

public static partial class LetheWakeWebApp
{
    private static bool HasDoris(LetheWakeConfig config) => config.DocumentV2 is null ||
        config.Connections.Values.Any(c => c.ProviderId == BuiltInIds.Doris && c.Role == "sink");

    private static bool IsLegacyEdit(HttpRequest request)
    {
        var path = request.HttpContext.GetEndpoint() as RouteEndpoint;
        var raw = path?.RoutePattern.RawText?.TrimStart('/');
        return request.Method is "PUT" or "DELETE" || request.Method == "POST" &&
            raw is "api/tables" or "api/wide-tables";
    }

    // Frozen pages render every target as Doris and cannot express transforms.
    // Keep the V1 wire contract for equivalent resources, but require an explicit
    // client capability for plugin data. The URL and User-Agent are not proof.
    private static bool RequiresV2Client(LetheWakeConfig config, HttpRequest request, RunTaskRequest? task)
    {
        if (config.DocumentV2 is null) return false;
        var route = (request.HttpContext.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText?.TrimStart('/');
        if (route is not ("api/check" or "api/tasks/run" or "api/tables" or "api/wide-tables") &&
            route?.StartsWith("api/tables/", StringComparison.Ordinal) != true &&
            route?.StartsWith("api/wide-tables/", StringComparison.Ordinal) != true) return false;

        static bool ExtendedProvider(PluginConnection c) =>
            c.ProviderId is not (BuiltInIds.Oracle or BuiltInIds.MySql or BuiltInIds.Doris) ||
            c.SemanticVersion != 1 || c.OptionsVersion != 1;
        bool ExtendedTable(TableSyncConfig t) =>
            t.Transforms.Count != 0 || t.StrategyId == "full" ||
            !config.Connections.TryGetValue(t.SourceName, out var source) || ExtendedProvider(source) ||
            !config.Connections.TryGetValue(t.TargetName!, out var target) || ExtendedProvider(target);
        bool ExtendedWideTable(WideTableConfig wide) =>
            wide.UpstreamTables.Any(name => FindTable(config, name) is { } table && ExtendedTable(table));

        if (route == "api/check") return config.Connections.Values.Any(ExtendedProvider);
        string? name = task?.TableName ?? request.RouteValues["name"]?.ToString();
        if (route!.StartsWith("api/wide-tables", StringComparison.Ordinal) ||
            task?.Action?.StartsWith("wide-", StringComparison.OrdinalIgnoreCase) == true)
        {
            return string.IsNullOrWhiteSpace(name)
                ? config.WideTables.Any(ExtendedWideTable)
                : FindWideTable(config, name) is { } wide && ExtendedWideTable(wide);
        }

        // A mixed project must still support a V1 operator targeting one old pipeline.
        return string.IsNullOrWhiteSpace(name)
            ? config.Tables.Any(ExtendedTable)
            : FindTable(config, name) is { } single && ExtendedTable(single);
    }

    private static bool AcceptsV2(HttpRequest request)
    {
        if (request.Headers.TryGetValue("X-LetheWake-Format", out var version))
            return version.Count == 1 && version[0] == "2";

        return request.GetTypedHeaders().Accept?.Any(a => a.Quality is not 0 &&
            string.Equals(a.MediaType.Value, "application/vnd.lethewake.v2+json", StringComparison.OrdinalIgnoreCase)) == true;
    }

    private static bool IsLegacyExecution(HttpRequest request)
    {
        string? raw = (request.HttpContext.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText?.TrimStart('/');
        return raw is "api/check" or "api/tasks/run" or "api/wide-tables/doris-status" ||
            raw?.StartsWith("api/tables/{name}/", StringComparison.Ordinal) == true &&
                !raw.Contains("/pending/", StringComparison.Ordinal) ||
            raw?.StartsWith("api/wide-tables/{name}/", StringComparison.Ordinal) == true;
    }

    private static JsonObject? PipelineDocument(LetheWakeConfig config, TableSyncConfig table) =>
        config.DocumentV2?.At("Pipelines")?.AsArray().OfType<JsonObject>()
            .SingleOrDefault(p => p.Text("PipelineId") == table.PipelineId);

    private static object[] TransformList(JsonObject? draft, IConnectorRegistry registry) =>
        draft?.At("Transforms")?.AsArray().OfType<JsonObject>()
            .Select(t => PluginOptions.Resource(registry, "transform", "", t)).ToArray() ?? [];

    private static IReadOnlyList<PlanAction> ActionList(LetheWakeConfig config, TableSyncConfig table, IConnectorRegistry registry)
    {
        try
        {
            var actions = PlanCompiler.Actions(config, table, registry);
            if (config.DocumentV2 is { } doc && PipelineDocument(config, table) is { } pipeline &&
                !ConfigDocumentStore.Editable(doc, pipeline, registry) && actions.Any(x => x.Allowed))
                return actions.Select(a => new PlanAction(a.Action, false, "plugin_options_unsupported")).ToArray();
            return actions;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException or InvalidDataException)
        {
            return [new PlanAction("check", false, SafeCode(ex))];
        }
    }

    private static IResult Conflict(string code) => Results.Conflict(new { error = code, code });

    private static string SafeCode(Exception ex)
    {
        if (ex is IOException && ex is not InvalidDataException)
        {
            var ioCode = ex.Message.Split(':', 2)[0];
            return ioCode is "credential_store_permissions" or "credential_store_unavailable"
                ? ioCode
                : "config_io_error";
        }
        var code = ex.Message.Split(':', 2)[0];
        return code.Length is > 2 and < 80 && code.Contains('_') &&
            code.All(c => char.IsAsciiLetterLower(c) || c == '_') ? code : "config_invalid";
    }

    // V1 can be embedded with a custom ISyncEngineService and no registered adapters.
    // Its engine is authoritative. V2 must pass the same capability checks as the CLI.
    private static IResult? Denied(LetheWakeConfig cfg, TableSyncConfig table, IConnectorRegistry registry, string action)
    {
        if (cfg.DocumentV2 is null) return null;
        var decision = ActionList(cfg, table, registry).FirstOrDefault(a => a.Action == action);
        return decision?.Allowed == true ? null : Conflict(decision?.ReasonCode ?? "plugin_capability_unsupported");
    }

    private static IResult? WideDenied(LetheWakeConfig cfg, WideTableConfig wide, IConnectorRegistry registry, string action)
    {
        if (cfg.DocumentV2 is null) return null;
        if (!HasDoris(cfg) || !registry.Entries.Any(e => e.Descriptor.Id == BuiltInIds.Doris))
            return Conflict("plugin_capability_unsupported");
        foreach (var name in wide.UpstreamTables)
        {
            var table = FindTable(cfg, name);
            if (table is null || PlanCompiler.TargetId(cfg, table) != BuiltInIds.Doris) return Conflict("wide_target_invalid");
            if (Denied(cfg, table, registry, action) is { } reason) return reason;
        }
        return null;
    }

    private static async Task<IResult> CheckConnectionsAsync(LetheWakeConfig cfg, IConnectorRegistry registry,
        string? name, CancellationToken ct)
    {
        var results = new List<object>();
        foreach (var c in cfg.Connections.Values)
        {
            if (name is not null && !name.Equals(c.Name, StringComparison.OrdinalIgnoreCase)) continue;
            var sw = Stopwatch.StartNew();
            string? error = null;
            try
            {
                await PlanCompiler.TestConnectionAsync(cfg, c.Name, registry, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = c.ProviderId.StartsWith("lethewake.", StringComparison.Ordinal) ? ConnectionFailure(ex) : SafeCode(ex);
            }
            results.Add(new { c.Name, kind = c.ProviderId, role = c.Role == "source" ? "Source" : "Sink",
                ok = error is null, elapsedMs = sw.ElapsedMilliseconds, message = error });
        }
        if (name is not null && results.Count == 0) return Results.NotFound();
        return Results.Ok(new { checkedAtUtc = DateTimeOffset.UtcNow, items = results });
    }

    private static void MapPlugins(IEndpointRouteBuilder routes, ConfigDocumentStore store, IStateStore state,
        IConnectorRegistry registry, WebTaskManager taskManager, bool enableEditing)
    {
        var api = routes.MapGroup("").AddEndpointFilter(async (context, next) =>
        {
            try
            {
                return await next(context);
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(new { error = "resource_missing" });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Never return provider exceptions, paths, raw values or rejected request bodies.
                var code = SafeCode(ex);
                return ex is InvalidOperationException or IOException
                    ? Conflict(code) : Results.BadRequest(new { error = code, code });
            }
        });
        static object Describe(PluginEntry entry) => new { entry.PackageId, entry.PackageVersion, entry.Descriptor };

        api.MapGet("/api/plugins", () =>
        {
            var snapshot = store.Snapshot;
            return Results.Ok(new
            {
                registry.CatalogVersion, configVersion = snapshot.Version,
                restartRequired = registry is ICatalogStatus { RestartRequired: true },
                formatVersion = snapshot.Config.DocumentV2 is null ? 1 : 2,
                canEdit = enableEditing && snapshot.Config.DocumentV2 is not null,
                entries = registry.Entries.Select(Describe),
                diagnostics = registry.Diagnostics.Select(d => new { d.PackageId, d.Code })
            });
        });
        api.MapGet("/api/plugins/{role}/{id}", (string role, string id) =>
        {
            var entry = registry.Entries.SingleOrDefault(e => e.Descriptor.Role == role && e.Descriptor.Id == id);
            return entry is null ? Results.NotFound(new { error = "plugin_missing" }) : Results.Ok(Describe(entry));
        });
        api.MapGet("/api/recovery/open", async (CancellationToken ct) =>
        {
            if (state is not IRecoveryInventory inventory)
                return Results.Json(new { available = false, error = "durable_state_required" }, statusCode: 503);
            var cfg = store.Current;
            await state.InitializeAsync(ct);
            var work = await inventory.ListOpenWorkAsync(cfg.ProjectName, ct);
            return Results.Ok(new { available = true, items = work.Select(w => new
            {
                w.ProjectName, w.PipelineId, w.MappingHash, w.TargetKey, w.Label, w.Kind, w.Stage
            }) });
        });
        api.MapGet("/api/v2/{resource}", (string resource) => ReadV2(store, registry, resource, null, enableEditing));
        api.MapGet("/api/v2/{resource}/{key}", (string resource, string key) => ReadV2(store, registry, resource, key, enableEditing));
        api.MapPost("/api/v2/connections/{name}/check", (string name, CancellationToken ct) =>
            CheckConnectionsAsync(store.Current, registry, name, ct));
        api.MapPost("/api/v2/{resource}", (HttpRequest request, string resource, JsonObject body, CancellationToken ct) =>
            Edit(request, resource, null, body, ct));
        api.MapPut("/api/v2/{resource}/{key}", (HttpRequest request, string resource, string key, JsonObject body, CancellationToken ct) =>
            Edit(request, resource, key, body, ct));
        api.MapDelete("/api/v2/{resource}/{key}", (HttpRequest request, string resource, string key, CancellationToken ct) =>
            Edit(request, resource, key, null, ct));

        async Task<IResult> Edit(HttpRequest request, string resource, string? key, JsonObject? body, CancellationToken ct)
        {
            if (!enableEditing)
                return Results.Json(new { error = "editing_disabled", code = "editing_disabled" }, statusCode: 403);
            if (store.Workspace?.IsManagedRunning == true ||
                taskManager.ListRecent(100).Any(x => x.Status == "Running"))
                return Conflict("target_busy");
            if (registry is ICatalogStatus { RestartRequired: true }) return Conflict("plugin_restart_required");
            var expected = request.Headers.IfMatch.ToString().Trim('"');
            if (string.IsNullOrEmpty(expected) || !request.Headers.ContainsKey("X-Catalog-Version"))
                return Results.Json(new { error = "config_precondition_required" }, statusCode: 428);
            if (request.Headers["X-Catalog-Version"].ToString() != registry.CatalogVersion)
                return Conflict("catalog_version_conflict");
            var id = await store.EditV2Async(resource, key, body, expected, registry, ct);
            return Results.Ok(new { key = id, configVersion = store.Snapshot.Version, registry.CatalogVersion });
        }

        api.MapPost("/api/plans/validate", (JsonObject body) =>
        {
            var snapshot = store.Snapshot;
            var cfg = snapshot.Config;
            string key = body.Text("PipelineId");
            var previous = cfg.Tables.FirstOrDefault(t => (t.PipelineId ?? t.Name) == key);
            if (body.At("Changes") is JsonObject draft)
            {
                (cfg, key) = store.PrepareV2(cfg, "pipelines", string.IsNullOrEmpty(key) ? null : key, draft, registry);
            }
            var table = cfg.Tables.FirstOrDefault(t => (t.PipelineId ?? t.Name) == key)
                ?? FindTable(cfg, body.Text("Name")) ?? throw new KeyNotFoundException();
            var plan = TryPlan(cfg, table);
            var before = previous is null ? null : TryPlan(snapshot.Config, previous);
            var actions = ActionList(cfg, table, registry);
            return Results.Ok(new
            {
                configVersion = snapshot.Version, registry.CatalogVersion,
                pipelineId = plan?.PipelineId, mappingHash = plan?.MappingHash,
                mappingChanged = before is not null && before.MappingHash != plan?.MappingHash,
                valid = plan is not null && actions.Any(a => a.Allowed),
                input = table.Columns, transforms = table.Transforms.Select(t => t.ProviderId), actions
            });
        });
    }

    private static IResult ReadV2(ConfigDocumentStore store, IConnectorRegistry registry, string resource,
        string? key, bool enableEditing)
    {
        var snapshot = store.Snapshot;
        var cfg = snapshot.Config;
        if (cfg.DocumentV2 is not JsonObject doc) return Conflict("config_v2_required");
        var items = new List<object>();
        if (resource == "connections")
        {
            foreach (var c in cfg.Connections.Values.Where(c => key is null || c.Name == key))
                items.Add(PluginOptions.Resource(registry, c.Role, c.Name, doc.At("Connections")!.AsObject().At(c.Name)!.AsObject()));
        }
        else if (resource == "pipelines")
        {
            foreach (var table in cfg.Tables.Where(t => key is null || t.PipelineId == key))
            {
                var draft = PipelineDocument(cfg, table)!;
                var values = new JsonObject();
                foreach (var field in ConfigDocumentStore.PipelineFields.Where(f => f != "Transforms"))
                {
                    if (draft.At(field) is not JsonNode value) continue;
                    values[field] = field == "InitialSequence" ? JsonValue.Create(value.ToString()) : value.DeepClone();
                }
                items.Add(new { table.PipelineId, table.Name, values, transforms = TransformList(draft, registry),
                    actions = ActionList(cfg, table, registry), readOnly = !enableEditing || !ConfigDocumentStore.Editable(doc, draft, registry) });
            }
        }
        else if (resource == "wide-tables")
        {
            foreach (var w in cfg.WideTables.Where(w => key is null || w.Name == key))
                items.Add(new { w.Name, definition = w, target = cfg.Connections.Values.Single(c => c.ProviderId == BuiltInIds.Doris).Name });
        }
        else return Results.NotFound();
        if (key is not null && items.Count == 0) return Results.NotFound(new { error = "resource_missing" });
        return Results.Ok(new { registry.CatalogVersion, configVersion = snapshot.Version, canEdit = enableEditing, items });
    }
}
