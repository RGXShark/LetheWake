using System.Globalization;
using LetheWake.Contracts;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;

namespace LetheWake.Core.Recovery;

internal sealed class DownstreamWork(IStateStore store, IRecoveryStore journal, IViewRefresher? views, IScriptRunner? scripts,
    PipelineIdentity identity, LetheWakeConfig config, TableSyncConfig table,
    SourceReader source, IProgressSink? progress, IDiagnosticLog? log, string? binding)
{
    public List<PendingOperation> Plan(bool refresh, SyncWatermark? acknowledge = null)
    {
        var result = new List<PendingOperation>();
        if (acknowledge is not null)
        {
            result.Add(new PendingOperation(Guid.NewGuid().ToString("N"), OperationKind.Acknowledge, table.SourceTable,
                Watermark: acknowledge, DefinitionHash: table.PurgeOracleMlogAfterSync && table.DedicatedOracleMlog ? "purge" : null) { Binding = binding });
        }

        if (!refresh) return result;
        var names = new HashSet<string>(table.DownstreamMaterializedViews, StringComparer.OrdinalIgnoreCase);
        foreach (var view in config.WideTables.Where(w => w.UpstreamTables.Contains(table.Name, StringComparer.OrdinalIgnoreCase)))
        {
            names.Add(view.Name);
        }
        foreach (var name in names.Where(n => !string.IsNullOrWhiteSpace(n)))
        {
            var script = Script(name);
            var kind = script is null ? OperationKind.Refresh : OperationKind.Script;
            // Coalesce updates for an MV. A script may have non-idempotent effects and needs its own receipt.
            var key = script is null
                ? TablePlan.Hash(new { identity.ProjectName, identity.PipelineId, identity.MappingHash, name })
                : Guid.NewGuid().ToString("N");
            result.Add(new PendingOperation(key, kind, name, DefinitionHash: script is null ? null : TablePlan.Hash(script.QuerySql)) { Binding = binding });
        }
        return result;
    }

    private WideTableConfig? Script(string name) =>
        config.WideTables.FirstOrDefault(w => w.Kind == WideTableKind.SqlScript &&
            w.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public async Task DrainAsync(CancellationToken ct)
    {
        var queue = await journal.GetPendingAsync(identity, ct);
        foreach (var item in queue.OrderBy(op => op.Kind == OperationKind.Acknowledge ? 0 : 1))
        {
            ct.ThrowIfCancellationRequested();
            if (item.Kind is OperationKind.Cleanup or OperationKind.Repair) continue;
            if (item.State == OperationState.Manual) throw new InvalidOperationException($"manual_review_required: {item.Id}");
            var current = item;
            try
            {
                if (item.Kind == OperationKind.Acknowledge)
                {
                    // Enabling log cleanup later never authorizes deletion for an older run.
                    var original = table with
                    {
                        PurgeOracleMlogAfterSync = item.DefinitionHash == "purge" &&
                            table.PurgeOracleMlogAfterSync && table.DedicatedOracleMlog
                    };
                    await source.AcknowledgeAsync(original, item.Watermark!, ct);
                    await CompleteAsync(item);
                    progress?.Report(table.Name, "acknowledged", 0);
                    continue;
                }

                if (item.Kind == OperationKind.Script)
                {
                    if (scripts is null) throw new InvalidOperationException("plugin_downstream_unsupported");
                    var script = Script(item.Name);
                    current = item with { State = OperationState.Manual };
                    // Persist the uncertainty *before* running the first non-idempotent statement.
                    await journal.SaveOperationAsync(identity, current, ct);
                    if (script is null || item.DefinitionHash != TablePlan.Hash(script.QuerySql))
                        throw new InvalidOperationException("script_definition_changed");
                    await scripts.RunAsync(script, ct);
                    await SaveReportAsync(item, "ExecuteSql", true, null);
                    await CompleteAsync(current);
                    continue;
                }

                if (views is null) throw new InvalidOperationException("plugin_downstream_unsupported");
                if (item.State == OperationState.Waiting)
                {
                    var submitted = DateTimeOffset.UtcNow;
                    await views.SubmitAsync(item.Name, ct);
                    current = item with { State = OperationState.Submitted, SubmittedAt = submitted, Error = null };
                    await journal.SaveOperationAsync(identity, current, CancellationToken.None);
                    progress?.Report(table.Name, "refresh-submitted", 0);
                    await SaveReportAsync(current, "Refresh", true, null);
                }

                var status = await views.StatusAsync(item.Name, ct);
                if (current.SubmittedAt is null) throw new InvalidOperationException("refresh_timestamp_missing");
                var expired = DateTimeOffset.UtcNow - current.SubmittedAt.Value > TimeSpan.FromSeconds(
                    Math.Max(60, config.Doris.HttpTimeoutSeconds));
                if (status is null || !DateTimeOffset.TryParse(status.LastRefreshTime, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var at) || current.SubmittedAt is null ||
                    at.ToUnixTimeSeconds() < current.SubmittedAt.Value.ToUnixTimeSeconds())
                {
                    if (expired) throw new InvalidOperationException($"refresh_status_unknown: {item.Name}");
                    continue;
                }
                if (status.LastRefreshState?.ToUpperInvariant() is "SUCCESS" or "FINISHED")
                {
                    if (current.NeedsRefresh || !status.SyncWithBaseTable)
                    {
                        // Finish tracking the previous task before submitting a single coalesced refresh.
                        await journal.SaveOperationAsync(identity, current with
                        {
                            State = OperationState.Waiting, NeedsRefresh = false, SubmittedAt = null
                        }, ct);
                        continue;
                    }
                    await SaveReportAsync(current, "Completed", true, null);
                    await CompleteAsync(current);
                }
                else if (status.LastRefreshState?.ToUpperInvariant() is "FAIL" or "FAILED" or "CANCELLED" or "CANCELED")
                {
                    current = current with { State = OperationState.Waiting, NeedsRefresh = false };
                    throw new InvalidOperationException($"refresh_failed: {item.Name}");
                }
                else if (expired) throw new InvalidOperationException($"refresh_status_unknown: {item.Name}");
            }
            catch (Exception ex)
            {
                var failure = PluginFailure.ForReport(config, table, ex);
                await journal.SaveOperationAsync(identity, current with { Error = ex.GetType().Name }, CancellationToken.None);
                if (item.Kind != OperationKind.Acknowledge)
                    await SaveReportAsync(current, item.Kind == OperationKind.Script ? "ExecuteSql" : "Refresh", false, failure.Message);
                log?.Error($"pending_operation_failed: {item.Kind} {item.Name}", failure);
                if (ex is OperationCanceledException) throw;
                throw new InvalidOperationException($"pending_operation_failed: {item.Kind} {item.Name}: {failure.Message}", ex);
            }
        }
    }

    private Task CompleteAsync(PendingOperation item) =>
        journal.SaveOperationAsync(identity, item with { State = OperationState.Completed, Error = null }, CancellationToken.None);

    private Task SaveReportAsync(PendingOperation item, string action, bool success, string? error) =>
        store.SaveWideTableReportAsync(new WideTableRunReport(item.Name, action,
            item.SubmittedAt ?? DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, success, ErrorMessage: error), CancellationToken.None);
}
