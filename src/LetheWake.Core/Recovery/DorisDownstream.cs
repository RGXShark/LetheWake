using LetheWake.Contracts;

namespace LetheWake.Core.Recovery;

internal interface IViewRefresher
{
    Task SubmitAsync(string viewName, CancellationToken ct);
    Task<RefreshEvidence?> StatusAsync(string viewName, CancellationToken ct);
}

internal interface IScriptRunner
{
    Task RunAsync(WideTableConfig definition, CancellationToken ct);
}

internal sealed record RefreshEvidence(string? LastRefreshState, string? LastRefreshTime, bool SyncWithBaseTable);

/// <summary>Only the built-in Doris provider exposes these controlled operations. A generic
/// write session does not gain permission to execute saved SQL by accepting a batch.</summary>
internal sealed class DorisDownstream(IWideTableManager manager, DorisSinkConfig settings)
    : IViewRefresher, IScriptRunner
{
    public Task RunAsync(WideTableConfig definition, CancellationToken ct) =>
        manager.ExecuteWideTableCommandAsync(settings, definition, ct);

    public Task SubmitAsync(string viewName, CancellationToken ct) =>
        manager.RefreshMaterializedViewsAsync(settings, [viewName], ct);

    public async Task<RefreshEvidence?> StatusAsync(string viewName, CancellationToken ct)
    {
        var state = (await manager.ListMaterializedViewsAsync(settings, ct)).FirstOrDefault(v =>
            string.Equals(v.Name, viewName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(v.Database, settings.Database, StringComparison.OrdinalIgnoreCase));
        return state is null ? null : new RefreshEvidence(state.LastRefreshState, state.LastRefreshTime, state.SyncWithBaseTable);
    }
}
