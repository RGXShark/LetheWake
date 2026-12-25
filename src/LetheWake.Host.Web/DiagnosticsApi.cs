using System.Globalization;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;

namespace LetheWake.Host.Web;

public static partial class LetheWakeWebApp
{
    // Preview and download share one slot so concurrent requests cannot multiply the bounded work.
    private static readonly SemaphoreSlim s_diagExportGate = new(1, 1);

    static partial void CreateW3RunDiagnostics(TimeProvider? timeProvider, ref IRunDiagnosticsCollector? collector)
    {
        if (collector is null)
        {
            collector = new RunDiagnosticsCollector(timeProvider);
        }
    }

    static partial void MapW3DiagnosticsApi(WebApiRegistrationContext ctx)
    {
        ctx.TaskManager.AttachRunDiagnostics(ctx.RunDiagnostics);

        static DateTimeOffset Now(WebApiRegistrationContext context) =>
            context.TimeProvider?.GetUtcNow() ?? DateTimeOffset.UtcNow;

        ctx.Endpoints.MapGet("/api/diagnostics/runs", (HttpContext http, string? table, int? limit) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            try
            {
                var project = ctx.RequestSnapshot(http).Config.ProjectName;
                var take = Math.Clamp(limit ?? 50, 1, RunDiagnosticsExporter.MaximumMaxRuns);
                var node = RunDiagnosticsExporter.DescribeRuns(ctx.RunDiagnostics, project, table, take, Now(ctx));
                return Results.Json(node);
            }
            catch (Exception)
            {
                return DiagReadFailure();
            }
        });

        ctx.Endpoints.MapGet("/api/diagnostics/runs/{runId}", (HttpContext http, string runId) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            try
            {
                var project = ctx.RequestSnapshot(http).Config.ProjectName;
                var run = ctx.RunDiagnostics?.GetRun(runId);
                if (run is null || !string.Equals(run.ProjectName, project, StringComparison.Ordinal))
                {
                    // A run from another project is indistinguishable from one that does not exist.
                    return Results.NotFound(new { error = "diagnostic_run_not_found" });
                }

                return Results.Json(RunDiagnosticsExporter.DescribeRun(run, Now(ctx), includeEvents: true));
            }
            catch (Exception)
            {
                return DiagReadFailure();
            }
        });

        ctx.Endpoints.MapGet("/api/diagnostics/metrics", (HttpContext http, string? from, string? to, string? table) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            try
            {
                if (!TryDiagParseUtc(from, out var fromUtc) || !TryDiagParseUtc(to, out var toUtc))
                {
                    return DiagBadRequest("diagnostics_invalid_time_range");
                }

                if (fromUtc is not null && toUtc is not null && fromUtc > toUtc)
                {
                    return DiagBadRequest("diagnostics_invalid_time_range");
                }

                var project = ctx.RequestSnapshot(http).Config.ProjectName;
                var node = RunDiagnosticsExporter.DescribeMetrics(ctx.RunDiagnostics, project, fromUtc, toUtc,
                    Now(ctx), table);
                return Results.Json(node);
            }
            catch (Exception)
            {
                return DiagReadFailure();
            }
        });

        ctx.Endpoints.MapPost("/api/diagnostics/export/preview", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var (request, error) = await ReadDiagExportRequestAsync(http);
            if (error is not null)
            {
                return error;
            }

            bool acquired;
            try
            {
                acquired = await s_diagExportGate.WaitAsync(0, http.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                return Results.Json(new { error = "diagnostics_export_timeout" }, statusCode: 408);
            }

            if (!acquired)
            {
                http.Response.Headers.RetryAfter = "1";
                return Results.Json(new { error = "diagnostics_export_busy" }, statusCode: 429);
            }

            try
            {
                RunDiagnosticsExportResult result;
                try
                {
                    var project = ctx.RequestSnapshot(http).Config.ProjectName;
                    var options = ToDiagExportOptions(request);
                    result = await Task.Run(() =>
                        RunDiagnosticsExporter.Export(ctx.RunDiagnostics, project, options, ctx.TimeProvider,
                            http.RequestAborted), CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    return Results.Json(new { error = "diagnostics_export_timeout" }, statusCode: 408);
                }
                catch (Exception)
                {
                    // Never surface exception text: it may contain raw connection details or payloads.
                    return Results.Json(new { error = "diagnostics_export_failed" }, statusCode: 500);
                }

                if (!result.Succeeded)
                {
                    return DiagExportFailure(result);
                }

                // Return the same schemaVersion: 1 JSON document bytes that the download endpoint serves.
                return Results.Text(result.Json, "application/json; charset=utf-8", Encoding.UTF8, 200);
            }
            finally
            {
                s_diagExportGate.Release();
            }
        });

        ctx.Endpoints.MapPost("/api/diagnostics/export", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var (request, error) = await ReadDiagExportRequestAsync(http);
            if (error is not null)
            {
                return error;
            }

            bool acquired;
            try
            {
                acquired = await s_diagExportGate.WaitAsync(0, http.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                return Results.Json(new { error = "diagnostics_export_timeout" }, statusCode: 408);
            }

            if (!acquired)
            {
                http.Response.Headers.RetryAfter = "1";
                return Results.Json(new { error = "diagnostics_export_busy" }, statusCode: 429);
            }

            try
            {
                RunDiagnosticsExportResult result;
                try
                {
                    var project = ctx.RequestSnapshot(http).Config.ProjectName;
                    var options = ToDiagExportOptions(request);
                    result = await Task.Run(() =>
                        RunDiagnosticsExporter.Export(ctx.RunDiagnostics, project, options, ctx.TimeProvider,
                            http.RequestAborted), CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    return Results.Json(new { error = "diagnostics_export_timeout" }, statusCode: 408);
                }
                catch (Exception)
                {
                    // Never surface exception text: it may contain raw connection details or payloads.
                    return Results.Json(new { error = "diagnostics_export_failed" }, statusCode: 500);
                }

                if (!result.Succeeded)
                {
                    return DiagExportFailure(result);
                }

                return Results.File(result.Utf8Bytes, "application/json; charset=utf-8",
                    result.FileName ?? "lethewake-diagnostics.json");
            }
            finally
            {
                s_diagExportGate.Release();
            }
        });
    }

    private static bool TryDiagParseUtc(string? raw, out DateTimeOffset? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return false;
        }

        value = parsed;
        return true;
    }

    private static IResult DiagBadRequest(string code) =>
        Results.Json(new { error = "invalid_request", code }, statusCode: 400);

    private static IResult DiagReadFailure() =>
        Results.Json(new { error = "diagnostics_read_failed" }, statusCode: 500);

    private static IResult DiagExportFailure(RunDiagnosticsExportResult result)
    {
        var code = DiagnosticEventRedactor.RedactText(result.ErrorCode,
                       DiagnosticEventLimits.MaxErrorCodeLength)
                   ?? "diagnostics_export_failed";
        if (result.Status == RunDiagnosticsExportStatus.TimedOut)
        {
            return Results.Json(new { error = code }, statusCode: 408);
        }

        if (string.Equals(code, "diagnostics_export_max_bytes_too_small", StringComparison.Ordinal))
        {
            return Results.Json(new { error = code }, statusCode: 400);
        }

        return Results.Json(new { error = code }, statusCode: 500);
    }

    private static RunDiagnosticsExportOptions ToDiagExportOptions(DiagnosticsExportRequest? request)
    {
        request ??= new DiagnosticsExportRequest();
        return new RunDiagnosticsExportOptions
        {
            TableName = string.IsNullOrWhiteSpace(request.TableName) ? null : request.TableName.Trim(),
            MaxRuns = request.MaxRuns ?? RunDiagnosticsExporter.DefaultMaxRuns,
            MaxEvents = request.MaxEvents ?? RunDiagnosticsExporter.DefaultMaxEvents,
            MaxBytes = request.MaxBytes ?? RunDiagnosticsExporter.DefaultMaxBytes,
            TimeoutMs = request.TimeoutMs ?? RunDiagnosticsExporter.DefaultTimeoutMs
        };
    }

    private static async Task<(DiagnosticsExportRequest? Request, IResult? Error)> ReadDiagExportRequestAsync(
        HttpContext http)
    {
        if (http.Request.ContentLength is { } contentLength && contentLength > 65_536)
        {
            return (null, Results.Json(new { error = "diagnostics_export_request_too_large" }, statusCode: 413));
        }

        string raw;
        try
        {
            using var reader = new StreamReader(http.Request.Body, Encoding.UTF8,
                detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            raw = await reader.ReadToEndAsync(http.RequestAborted);
        }
        catch (OperationCanceledException)
        {
            return (null, Results.Json(new { error = "diagnostics_export_timeout" }, statusCode: 408));
        }
        catch (Exception)
        {
            return (null, Results.Json(new { error = "diagnostics_export_failed" }, statusCode: 500));
        }

        if (raw.Length > 65_536)
        {
            return (null, Results.Json(new { error = "diagnostics_export_request_too_large" }, statusCode: 413));
        }

        DiagnosticsExportRequest? request;
        if (string.IsNullOrWhiteSpace(raw))
        {
            request = new DiagnosticsExportRequest();
        }
        else
        {
            try
            {
                request = JsonSerializer.Deserialize<DiagnosticsExportRequest>(raw, JsonOptions);
            }
            catch (JsonException)
            {
                return (null, DiagBadRequest("diagnostics_invalid_json"));
            }

            request ??= new DiagnosticsExportRequest();
        }

        if ((request.MaxRuns.HasValue && request.MaxRuns.Value <= 0) ||
            (request.MaxEvents.HasValue && request.MaxEvents.Value < 0) ||
            (request.MaxBytes.HasValue && request.MaxBytes.Value <= 0) ||
            (request.TimeoutMs.HasValue && request.TimeoutMs.Value <= 0))
        {
            return (null, DiagBadRequest("diagnostics_invalid_limits"));
        }

        return (request, null);
    }
}

/// <summary>Request body of the diagnostics preview/export endpoints. Every field is optional.</summary>
internal sealed record DiagnosticsExportRequest(
    string? TableName = null,
    int? MaxRuns = null,
    int? MaxEvents = null,
    int? MaxBytes = null,
    int? TimeoutMs = null);
