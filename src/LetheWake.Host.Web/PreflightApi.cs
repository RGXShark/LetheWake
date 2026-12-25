using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;

namespace LetheWake.Host.Web;

public sealed record PreflightRequest
{
    public string? Operation { get; init; }
    public string? ConfigVersion { get; init; }
    public string? CatalogVersion { get; init; }
    public IReadOnlyList<string>? Tables { get; init; }
}

public static partial class LetheWakeWebApp
{
    private static readonly string[] s_preflightOperationWireNames =
    [
        "sync-full",
        "sync-inc",
        "scheduled-sync",
        "inspect-readonly",
        "inspect-heal",
        "rebuild-partition",
        "create-target"
    ];

    /// <summary>
    /// The additive W3 read-only preflight routes. Neither route calls an engine run/inspection/
    /// rebuild method, issues DDL or PUT, acquires a target write lock, writes SQLite or refreshes
    /// downstream objects. The response body is built from the real PreflightAsync report.
    /// </summary>
    static partial void MapW3PreflightApi(WebApiRegistrationContext ctx)
    {
        ctx.Endpoints.MapPost("/api/tables/{name}/preflight",
            async (HttpContext http, string name, CancellationToken ct) =>
            {
                var snapshot = ctx.RequestSnapshot(http);
                var cfg = snapshot.Config;
                var language = PreflightLanguage(http, cfg);
                var (request, requestError) = await ReadPreflightRequestAsync(http.Request, ct);
                if (requestError is not null)
                {
                    return PreflightError(StatusCodes.Status400BadRequest, requestError, language);
                }

                if (PreflightVersionConflict(http, ctx, cfg, snapshot, request, language, name) is { } conflict)
                {
                    return conflict;
                }

                var operation = PreflightOperation.SyncFull;
                if (!string.IsNullOrWhiteSpace(request.Operation))
                {
                    if (!PreflightReportBuilder.TryParseOperation(request.Operation, out operation))
                    {
                        return PreflightInvalidOperation(request.Operation, language);
                    }
                }

                var table = FindPreflightTable(cfg, name);
                if (table is null)
                {
                    return PreflightTableNotFound(name, language);
                }

                var view = await RunPreflightViewAsync(ctx, cfg, snapshot.Version, table, operation,
                    language, ct);
                return Results.Ok(view);
            });

        ctx.Endpoints.MapPost("/api/preflight",
            async (HttpContext http, CancellationToken ct) =>
            {
                var snapshot = ctx.RequestSnapshot(http);
                var cfg = snapshot.Config;
                var language = PreflightLanguage(http, cfg);
                var (request, requestError) = await ReadPreflightRequestAsync(http.Request, ct);
                if (requestError is not null)
                {
                    return PreflightError(StatusCodes.Status400BadRequest, requestError, language);
                }

                if (PreflightVersionConflict(http, ctx, cfg, snapshot, request, language, null) is { } conflict)
                {
                    return conflict;
                }

                var operation = PreflightOperation.SyncFull;
                if (!string.IsNullOrWhiteSpace(request.Operation))
                {
                    if (!PreflightReportBuilder.TryParseOperation(request.Operation, out operation))
                    {
                        return PreflightInvalidOperation(request.Operation, language);
                    }
                }

                var requested = (request.Tables ?? Array.Empty<string>())
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Select(name => name.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var tables = new List<TableSyncConfig>();
                if (requested.Length == 0)
                {
                    tables.AddRange(cfg.Tables);
                }
                else
                {
                    foreach (var name in requested)
                    {
                        var table = FindPreflightTable(cfg, name);
                        if (table is null)
                        {
                            return PreflightTableNotFound(name, language);
                        }

                        tables.Add(table);
                    }
                }

                if (tables.Count == 0)
                {
                    return PreflightError(StatusCodes.Status400BadRequest, "no_tables", language);
                }

                var results = new List<PreflightReportView>(tables.Count);
                foreach (var table in tables)
                {
                    var view = await RunPreflightViewAsync(ctx, cfg, snapshot.Version, table, operation,
                        language, ct);
                    results.Add(view);
                }

                var counts = new
                {
                    total = results.Count,
                    ready = results.Count(result => result.Verdict == "Ready"),
                    blocked = results.Count(result => result.Verdict == "Blocked"),
                    warning = results.Count(result => result.Verdict == "Warning"),
                    unknown = results.Count(result => result.Verdict == "Unknown")
                };
                var overall = counts.blocked > 0 ? "Blocked"
                    : counts.unknown > 0 ? "Unknown"
                    : counts.warning > 0 ? "Warning"
                    : "Ready";
                var payload = new
                {
                    projectName = cfg.ProjectName,
                    configVersion = snapshot.Version,
                    catalogVersion = ctx.Registry.CatalogVersion,
                    operation = PreflightReportBuilder.WireOperation(operation),
                    verdict = overall,
                    canProceed = results.All(result => result.CanProceed),
                    counts,
                    checkedAtUtc = results.Count == 0 ? DateTimeOffset.UtcNow : results.Max(result => result.CheckedAtUtc),
                    traceId = PreflightReportBuilder.NewTraceId(),
                    results
                };
                return Results.Ok(payload);
            });
    }

    private static async Task<PreflightReportView> RunPreflightViewAsync(
        WebApiRegistrationContext ctx,
        LetheWakeConfig cfg,
        string configVersion,
        TableSyncConfig table,
        PreflightOperation operation,
        AppLanguage language,
        CancellationToken ct)
    {
        PreflightReport report;
        try
        {
            report = await InvokePreflightAsync(ctx.Engine, cfg, table, operation, ct);
        }
        catch (InvalidOperationException error)
        {
            var code = FailureCode(error.Message);
            if (code is null)
            {
                // An un-coded InvalidOperationException is a genuine unexpected host/engine
                // failure. Let it surface as a 500 instead of pretending it is a preflight block.
                throw;
            }

            report = PreflightReportBuilder.BuildEngineFailureReport(
                cfg, table, operation, code, configVersion, DateTimeOffset.UtcNow);
        }

        return await PreflightReportBuilder.BuildAsync(
            cfg, table, report, configVersion, ctx.Registry.CatalogVersion, ctx.Registry,
            language, PreflightReportBuilder.NewTraceId(), ct);
    }

    private static async Task<PreflightReport> InvokePreflightAsync(
        ISyncEngineService engine,
        LetheWakeConfig config,
        TableSyncConfig table,
        PreflightOperation operation,
        CancellationToken ct)
    {
        if (engine is SyncEngineService sync)
        {
            return await sync.PreflightAsync(config, table, operation, ct);
        }

        // Host tests may provide a non-SyncEngineService double with the same public
        // PreflightAsync contract. Forward to that real unified-gate implementation instead of
        // inventing a second admission rule in the Web host.
        var method = engine.GetType().GetMethod(
            "PreflightAsync",
            BindingFlags.Instance | BindingFlags.Public,
            binder: null,
            types:
            [
                typeof(LetheWakeConfig),
                typeof(TableSyncConfig),
                typeof(PreflightOperation),
                typeof(CancellationToken)
            ],
            modifiers: null);
        if (method is null || !typeof(Task<PreflightReport>).IsAssignableFrom(method.ReturnType))
        {
            throw new InvalidOperationException("preflight_engine_unsupported");
        }

        object? result;
        try
        {
            result = method.Invoke(engine, [config, table, operation, ct]);
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            // A synchronous throw inside a non-SyncEngineService double is still the double's
            // real PreflightAsync failure, not a host wrapper error. Preserve its original type
            // and machine code for the same coded-InvalidOperationException handling below.
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }

        if (result is not Task<PreflightReport> task)
        {
            throw new InvalidOperationException("preflight_engine_unsupported");
        }

        return await task;
    }

    private static TableSyncConfig? FindPreflightTable(LetheWakeConfig cfg, string name) =>
        cfg.Tables.FirstOrDefault(table => string.Equals(table.Name, name, StringComparison.OrdinalIgnoreCase));

    private static AppLanguage PreflightLanguage(HttpContext http, LetheWakeConfig cfg)
    {
        var requested = http.Request.Query["lang"].ToString();
        return Messages.Resolve(string.IsNullOrWhiteSpace(requested) ? null : requested, cfg.Language);
    }

    private static async Task<(PreflightRequest Request, string? Error)> ReadPreflightRequestAsync(
        HttpRequest request,
        CancellationToken ct)
    {
        using var reader = new StreamReader(request.Body, Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
        var text = await reader.ReadToEndAsync(ct);
        if (string.IsNullOrWhiteSpace(text))
        {
            return (new PreflightRequest(), null);
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<PreflightRequest>(text, JsonOptions);
            return parsed is null
                ? (new PreflightRequest(), "invalid_preflight_request")
                : (parsed, null);
        }
        catch (JsonException)
        {
            return (new PreflightRequest(), "invalid_preflight_request");
        }
    }

    private static IResult? PreflightVersionConflict(
        HttpContext http,
        WebApiRegistrationContext ctx,
        LetheWakeConfig cfg,
        HostConfiguration snapshot,
        PreflightRequest request,
        AppLanguage language,
        string? tableName)
    {
        var currentConfig = snapshot.Version;
        var currentCatalog = ctx.Registry.CatalogVersion;
        if (!string.IsNullOrWhiteSpace(request.ConfigVersion) &&
            !string.Equals(request.ConfigVersion, currentConfig, StringComparison.Ordinal))
        {
            var payload = new Dictionary<string, object?>
            {
                ["error"] = "config_version_conflict",
                ["code"] = "config_version_conflict",
                ["messageKey"] = "w3.preflight.conflict.config",
                ["reason"] = Messages.Get(language, "w3.preflight.conflict.config"),
                ["projectName"] = cfg.ProjectName,
                ["tableName"] = tableName,
                ["configVersion"] = currentConfig,
                ["requestedConfigVersion"] = request.ConfigVersion,
                ["catalogVersion"] = currentCatalog,
                ["traceId"] = PreflightReportBuilder.NewTraceId()
            };
            return Results.Json(payload, statusCode: StatusCodes.Status409Conflict);
        }

        if (!string.IsNullOrWhiteSpace(request.CatalogVersion) &&
            !string.Equals(request.CatalogVersion, currentCatalog, StringComparison.Ordinal))
        {
            var payload = new Dictionary<string, object?>
            {
                ["error"] = "catalog_version_conflict",
                ["code"] = "catalog_version_conflict",
                ["messageKey"] = "w3.preflight.conflict.catalog",
                ["reason"] = Messages.Get(language, "w3.preflight.conflict.catalog"),
                ["projectName"] = cfg.ProjectName,
                ["tableName"] = tableName,
                ["catalogVersion"] = currentCatalog,
                ["requestedCatalogVersion"] = request.CatalogVersion,
                ["configVersion"] = currentConfig,
                ["traceId"] = PreflightReportBuilder.NewTraceId()
            };
            return Results.Json(payload, statusCode: StatusCodes.Status409Conflict);
        }

        return null;
    }

    private static IResult PreflightInvalidOperation(string? operation, AppLanguage language) =>
        PreflightError(StatusCodes.Status400BadRequest, "invalid_preflight_operation", language,
            new Dictionary<string, object?>
            {
                ["requestedOperation"] = operation,
                ["allowedOperations"] = s_preflightOperationWireNames
            });

    private static IResult PreflightTableNotFound(string name, AppLanguage language) =>
        PreflightError(StatusCodes.Status404NotFound, "table_not_found", language,
            new Dictionary<string, object?> { ["tableName"] = name });

    private static IResult PreflightError(
        int statusCode,
        string code,
        AppLanguage language,
        IReadOnlyDictionary<string, object?>? extra = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["error"] = code,
            ["code"] = code,
            ["traceId"] = PreflightReportBuilder.NewTraceId()
        };
        if (extra is not null)
        {
            foreach (var (key, value) in extra)
            {
                payload[key] = value;
            }
        }

        payload["messageKey"] = code switch
        {
            "table_not_found" => "w3.preflight.error.tableNotFound",
            "invalid_preflight_operation" => "w3.preflight.error.invalidOperation",
            "no_tables" => "w3.preflight.error.noTables",
            _ => "w3.preflight.error.invalidRequest"
        };
        payload.TryGetValue("messageKey", out var messageKey);
        if (messageKey is string resolvedKey)
        {
            payload["reason"] = Messages.Get(language, resolvedKey);
        }

        return Results.Json(payload, statusCode: statusCode);
    }
}
