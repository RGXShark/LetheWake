using LetheWake.Contracts;
using LetheWake.Core.Translation;

namespace LetheWake.Core;

public sealed partial class SyncEngineService
{
    public Task RefreshMaterializedViewsAsync(
        LetheWakeConfig config,
        IReadOnlyList<string> materializedViews,
        CancellationToken ct)
    {
        return _dorisSink.RefreshMaterializedViewsAsync(config.Doris, materializedViews, ct);
    }

    public Task<IReadOnlyList<DorisMaterializedViewStatus>> ListDorisMaterializedViewsAsync(
        LetheWakeConfig config,
        CancellationToken ct)
    {
        return _dorisSink.ListMaterializedViewsAsync(config.Doris, ct);
    }

    public Task<WideTablePreviewResult> PreviewWideTableAsync(
        LetheWakeConfig config,
        WideTableConfig wideTable,
        int limit,
        CancellationToken ct)
    {
        return _dorisSink.PreviewWideTableAsync(config.Doris, wideTable.Name, Math.Clamp(limit, 1, 100), ct);
    }

    public async Task<WideTableRunReport> DeployWideTableAsync(
        LetheWakeConfig config,
        WideTableConfig wideTable,
        bool recreate,
        CancellationToken ct)
    {
        var startedAt = DateTimeOffset.UtcNow;
        await _stateStore.InitializeAsync(ct);

        try
        {
            if (wideTable.Kind == WideTableKind.AsyncMv && recreate)
            {
                // Validate the new definition before dropping the previous view.
                _ = DorisSqlWriter.WriteWideTableCommands(config.Doris.Database, wideTable);
                await _dorisSink.DropMaterializedViewIfExistsAsync(config.Doris, wideTable.Name, ct);
            }

            await _dorisSink.ExecuteWideTableCommandAsync(config.Doris, wideTable, ct);
            var report = new WideTableRunReport(
                wideTable.Name,
                recreate ? "Recreate" : "Deploy",
                startedAt,
                DateTimeOffset.UtcNow,
                Succeeded: true,
                Message: wideTable.Kind == WideTableKind.AsyncMv
                    ? $"Deployed Doris Async MV '{config.Doris.Database}.{wideTable.Name}'."
                    : $"Executed Doris SQL script '{wideTable.Name}'.");
            await _stateStore.SaveWideTableReportAsync(report, ct);
            return report;
        }
        catch (Exception ex)
        {
            _diagnosticLog?.Error($"Failed to deploy wide table '{wideTable.Name}'.", ex);
            var report = new WideTableRunReport(
                wideTable.Name,
                recreate ? "Recreate" : "Deploy",
                startedAt,
                DateTimeOffset.UtcNow,
                Succeeded: false,
                ErrorMessage: ex.Message);
            await _stateStore.SaveWideTableReportAsync(report, ct);
            return report;
        }
    }

    public async Task<WideTableRunReport> ExecuteWideTableAsync(
        LetheWakeConfig config,
        WideTableConfig wideTable,
        CancellationToken ct)
    {
        var startedAt = DateTimeOffset.UtcNow;
        await _stateStore.InitializeAsync(ct);

        try
        {
            if (wideTable.Kind == WideTableKind.AsyncMv)
            {
                await _dorisSink.RefreshMaterializedViewsAsync(config.Doris, [wideTable.Name], ct);
            }
            else
            {
                await _dorisSink.ExecuteWideTableCommandAsync(config.Doris, wideTable, ct);
            }

            var report = new WideTableRunReport(
                wideTable.Name,
                wideTable.Kind == WideTableKind.AsyncMv ? "Refresh" : "ExecuteSql",
                startedAt,
                DateTimeOffset.UtcNow,
                Succeeded: true,
                Message: wideTable.Kind == WideTableKind.AsyncMv
                    ? $"Submitted Doris Async MV refresh for '{wideTable.Name}' (AUTO)."
                    : $"Executed Doris wide-table SQL script '{wideTable.Name}'.");
            await _stateStore.SaveWideTableReportAsync(report, ct);
            return report;
        }
        catch (Exception ex)
        {
            _diagnosticLog?.Error($"Failed to execute wide table '{wideTable.Name}'.", ex);
            var report = new WideTableRunReport(
                wideTable.Name,
                wideTable.Kind == WideTableKind.AsyncMv ? "Refresh" : "ExecuteSql",
                startedAt,
                DateTimeOffset.UtcNow,
                Succeeded: false,
                ErrorMessage: ex.Message);
            await _stateStore.SaveWideTableReportAsync(report, ct);
            return report;
        }
    }

}
