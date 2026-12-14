using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core;
using LetheWake.Core.Plugins;
using LetheWake.Host.Web;
using LetheWake.Storage.Sqlite;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace LetheWake.Tests;

public sealed class RegistryCompatibilityTests
{
    // Frozen from the pre-plugin workspace, not regenerated from the current router.
    private static readonly string[] s_v1Routes =
    [
        "GET /api/i18n/{lang}",
        "GET /api/overview",
        "GET /api/config/sanitized",
        "POST /api/check",
        "GET /api/tables",
        "POST /api/tables/{name}/pending/{id}/confirm-script",
        "POST /api/tables",
        "PUT /api/tables/{name}",
        "DELETE /api/tables/{name}",
        "GET /api/history/sync",
        "GET /api/history/inspect",
        "GET /api/tables/{name}/describe",
        "GET /api/tables/{name}/preview",
        "POST /api/tables/{name}/sync-full",
        "POST /api/tables/{name}/sync-inc",
        "POST /api/tables/{name}/inspect",
        "POST /api/tables/{name}/heal-partition/{day}",
        "POST /api/tables/{name}/refresh-mv",
        "GET /api/tasks",
        "POST /api/tasks/{taskId}/cancel",
        "POST /api/tasks/run",
        "GET /api/logs",
        "POST /api/watchdog/check",
        "POST /api/alerts/test",
        "GET /api/wide-tables",
        "POST /api/wide-tables",
        "PUT /api/wide-tables/{name}",
        "DELETE /api/wide-tables/{name}",
        "GET /api/wide-tables/{name}/ddl",
        "GET /api/wide-tables/{name}/preview",
        "POST /api/wide-tables/{name}/deploy",
        "POST /api/wide-tables/{name}/run",
        "GET /api/wide-tables/doris-status",
        "GET /api/history/wide-tables",
    ];

    [Fact]
    public async Task EmbeddedV1HostRetainsAll34OperationsAndPublicSignatures()
    {
        var source = new SyncEngineServiceTests.FakeSourceAdapter();
        var sink = new SyncEngineServiceTests.FakeDorisSink();
        var store = new SqliteStateStore(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db"));
        var config = new LetheWakeConfig();
        ISyncEngineService engine = new SyncEngineService([source], sink, store);
        await using var app = LetheWakeWebApp.Create([], config, engine, store, ["external"]);
        var active = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .SelectMany(e => e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods
                .Select(v => v + " /" + e.RoutePattern.RawText!.TrimStart('/'))).ToList();
        Assert.Equal(34, s_v1Routes.Length);
        foreach (var route in s_v1Routes) Assert.Single(active, r => r == route);
        Assert.Equal(active.Count, active.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.NotNull(typeof(SyncEngineService).GetConstructor([typeof(IEnumerable<ISourceAdapter>),
            typeof(IDorisSink), typeof(IStateStore), typeof(IAlertNotifier), typeof(IDiagnosticLog), typeof(IProgressSink)]));
        Assert.NotNull(typeof(LetheWakeWebApp).GetMethod(nameof(LetheWakeWebApp.Create),
            [typeof(string[]), typeof(LetheWakeConfig), typeof(ISyncEngineService), typeof(IStateStore),
             typeof(IReadOnlyList<string>), typeof(IReadOnlyList<ISourceAdapter>), typeof(IDorisSink),
             typeof(IAlertNotifier), typeof(string), typeof(IDiagnosticLog)]));
        Assert.NotNull(typeof(LetheWakeWebApp).GetMethod(nameof(LetheWakeWebApp.MapApi),
            [typeof(IEndpointRouteBuilder), typeof(ConfigDocumentStore), typeof(WebTaskManager),
             typeof(ISyncEngineService), typeof(IStateStore), typeof(IReadOnlyList<string>),
             typeof(IReadOnlyList<ISourceAdapter>), typeof(IDorisSink), typeof(IAlertNotifier), typeof(IDiagnosticLog)]));
    }

    [Fact]
    public void RegistryKeepsRealInjectedAdaptersAndDoesNotInventACompiledTarget()
    {
        var source = new SyncEngineServiceTests.FakeSourceAdapter();
        var sink = new SyncEngineServiceTests.FakeDorisSink();
        using var empty = ConnectorRegistry.Create([], null);
        Assert.DoesNotContain(empty.Entries, e => e.Descriptor.Role is "source" or "sink");
        using var complete = ConnectorRegistry.Create([source], sink);
        Assert.Equal(BuiltInIds.Oracle, Assert.Single(complete.Entries, e => e.Descriptor.Role == "source").Descriptor.Id);
        Assert.Equal(BuiltInIds.Doris, Assert.Single(complete.Entries, e => e.Descriptor.Role == "sink").Descriptor.Id);
        Assert.NotEqual(empty.CatalogVersion, complete.CatalogVersion);
        Assert.Throws<ArgumentException>(() => ConnectorRegistry.Create([source, source], sink));
        Assert.Throws<InvalidOperationException>(() => complete.Resolve("source", BuiltInIds.MySql));
        Assert.DoesNotContain(typeof(ISyncEngineService).GetMethods().SelectMany(m => m.GetParameters()),
            p => p.ParameterType == typeof(IConnectorRegistry));
    }
}
