using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Plugins;
using LetheWake.Host.Web;
using LetheWake.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace LetheWake.Tests;

internal sealed class W2Fix01P08Clock : TimeProvider
{
    private DateTimeOffset _now;

    public W2Fix01P08Clock(DateTimeOffset start) => _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>
/// Small real-loopback Web host for 08 blind tests. It uses the 07 time-provider overload so the
/// creation-token lifetime is server-controlled and deterministic.
/// </summary>
internal sealed class W2Fix01P08WebHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    public string DirectoryPath { get; }
    public string StatePath { get; }
    public string ConfigPath { get; }
    public LetheWakeConfig Configuration { get; }
    public SqliteStateStore Store { get; }
    public HttpClient Client { get; }

    private W2Fix01P08WebHost(string directory, string statePath, string configPath, LetheWakeConfig configuration,
        SqliteStateStore store, WebApplication app, HttpClient client)
    {
        DirectoryPath = directory;
        StatePath = statePath;
        ConfigPath = configPath;
        Configuration = configuration;
        Store = store;
        _app = app;
        Client = client;
    }

    public static async Task<W2Fix01P08WebHost> StartAsync(string directory, LetheWakeConfig configuration,
        IReadOnlyList<ISourceAdapter> adapters, IDorisSink sink, TimeProvider? clock = null,
        TimeSpan? creationTokenLifetime = null)
    {
        Directory.CreateDirectory(directory);
        var statePath = Path.Combine(directory, "state.db");
        var configPath = Path.Combine(directory, "config.json");
        var cfg = configuration with { StateDbPath = statePath };
        await File.WriteAllTextAsync(configPath, ConfigDocument.Serialize(cfg));
        var loaded = (await HostConfiguration.ReadAsync(configPath, default)).Config;
        var store = new SqliteStateStore(loaded.StateDbPath);
        var registry = ConnectorRegistry.Create(adapters, sink);
        var engine = new SyncEngineService(registry, store);
        var args = new[] { "--urls", "http://127.0.0.1:0", "--Logging:EventLog:LogLevel:Default", "None" };
        var compiledSources = adapters.Select(a => a.Kind.ToString()).ToArray();
        var app = LetheWakeWebApp.Create(registry, args, loaded, engine, store, compiledSources, adapters, sink,
            timeProvider: clock, creationTokenLifetime: creationTokenLifetime, configFilePath: configPath);
        await app.StartAsync();
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()), Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.Add("X-LetheWake-Editor", "1");
        return new W2Fix01P08WebHost(directory, loaded.StateDbPath, configPath, loaded, store, app, client);
    }

    public async Task<JsonNode> GetAsync(string path)
    {
        var response = await Client.GetAsync(path);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {response.StatusCode} {text}");
        return JsonNode.Parse(text)!;
    }

    public async Task<(HttpStatusCode Status, JsonObject? Body, string Text)> PostAsync(string path, object body)
    {
        var response = await Client.PostAsJsonAsync(path, body);
        var text = await response.Content.ReadAsStringAsync();
        JsonObject? parsed = null;
        try
        {
            parsed = text.Length == 0 ? null : JsonNode.Parse(text) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return (response.StatusCode, parsed, text);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        TestDatabase.Release(StatePath);
        try
        {
            if (Directory.Exists(DirectoryPath))
            {
                Directory.Delete(DirectoryPath, true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
