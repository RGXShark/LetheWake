using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Core.Security;
using LetheWake.Host.Web;
using LetheWake.Sources.MySql;
using LetheWake.Sources.Oracle;
using LetheWake.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using Xunit;

namespace LetheWake.Tests;

[Collection("Isolated credential home")]
public sealed class ConnectionHardeningTests : IDisposable
{
    private const string HomeEnv = "LETHEWAKE_CREDENTIAL_HOME";
    private const string Project = "hardening";
    private readonly string? _beforeHome = Environment.GetEnvironmentVariable(HomeEnv);
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("lw-conn-home-");

    public ConnectionHardeningTests() => Environment.SetEnvironmentVariable(HomeEnv, _home.FullName);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(HomeEnv, _beforeHome);
        try { _home.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task ListReturnsParsedNonSensitiveFieldsWithoutSecrets()
    {
        var oraService = "Data Source=\"(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=ora-svc.example)(PORT=1522))" +
            "(CONNECT_DATA=(SERVICE_NAME=ORCLPDB)))\";User Id=svc_user;Password=ora-SVC-SECRET;";
        var oraSid = "Data Source=\"(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=ora-sid.example)(PORT=1523))" +
            "(CONNECT_DATA=(SID=ORCLSID)))\";User Id=sid_user;Password=ora-SID-SECRET;";
        var mysql = "Server=mysql-parse.example;Port=3307;Database=wms_parse;User ID=my_user;" +
            "Password=mysql-PARSE-SECRET;SslMode=Required;CharacterSet=utf8mb4;";
        var config = CreateV1Config();
        config.Sources["ora"] = new SourceConnectionConfig
        {
            Kind = SourceKind.Oracle, InstanceId = "ora-svc-01", CommandTimeoutSeconds = 120, FetchSizeBytes = 123456,
            ConnectionStringEnv = SaveSource(SourceKind.Oracle, "ora", oraService)
        };
        config.Sources["ora_sid"] = new SourceConnectionConfig
        {
            Kind = SourceKind.Oracle, InstanceId = "ora-sid-01",
            ConnectionStringEnv = SaveSource(SourceKind.Oracle, "ora_sid", oraSid)
        };
        config.Sources["mysql"] = new SourceConnectionConfig
        {
            Kind = SourceKind.MySql, InstanceId = "mysql-01", CommandTimeoutSeconds = 75, FetchSizeBytes = 654321,
            ConnectionStringEnv = SaveSource(SourceKind.MySql, "mysql", mysql)
        };

        await using var host = await StartV1Async(config);
        var response = await host.Client.GetAsync("/api/database-connections");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        foreach (var secret in new[] { "ora-SVC-SECRET", "ora-SID-SECRET", "mysql-PARSE-SECRET", "Data Source=", "Server=mysql-parse" })
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        var payload = JsonNode.Parse(text)!;
        Assert.True(payload["storage"]!.GetValue<bool>());

        var ora = Item(payload, "ora");
        Assert.Equal("Oracle", ora["kind"]!.GetValue<string>());
        Assert.Equal("ora-svc-01", ora["instanceId"]!.GetValue<string>());
        Assert.Equal(120, ora["timeout"]!.GetValue<int>());
        Assert.Equal(123456, ora["fetch"]!.GetValue<int>());
        Assert.Equal("ora-svc.example", ora["host"]!.GetValue<string>());
        Assert.Equal(1522, ora["port"]!.GetValue<int>());
        Assert.Equal("ORCLPDB", ora["database"]!.GetValue<string>());
        Assert.Equal("ORCLPDB", ora["serviceName"]!.GetValue<string>());
        Assert.False(ora["sid"]!.GetValue<bool>());
        Assert.Equal("svc_user", ora["username"]!.GetValue<string>());
        Assert.Equal("local", ora["binding"]!["mode"]!.GetValue<string>());
        Assert.True(ora["binding"]!["configured"]!.GetValue<bool>());

        var sid = Item(payload, "ora_sid");
        Assert.Equal("ora-sid.example", sid["host"]!.GetValue<string>());
        Assert.Equal(1523, sid["port"]!.GetValue<int>());
        Assert.Equal("ORCLSID", sid["database"]!.GetValue<string>());
        Assert.Null(sid["serviceName"]);
        Assert.True(sid["sid"]!.GetValue<bool>());
        Assert.Equal("sid_user", sid["username"]!.GetValue<string>());

        var my = Item(payload, "mysql");
        Assert.Equal("MySql", my["kind"]!.GetValue<string>());
        Assert.Equal("mysql-parse.example", my["host"]!.GetValue<string>());
        Assert.Equal(3307, my["port"]!.GetValue<int>());
        Assert.Equal("wms_parse", my["database"]!.GetValue<string>());
        Assert.Equal("my_user", my["username"]!.GetValue<string>());
        Assert.Equal("Required", my["tls"]!.GetValue<string>());
        Assert.Equal("utf8mb4", my["charset"]!.GetValue<string>());
        Assert.Equal(654321, my["fetch"]!.GetValue<int>());
    }

    [Fact]
    public async Task SavedModeMySqlSaveUsesExistingSecretAndRotatesReference()
    {
        const string secret = "mysql-SECRET-42";
        var original = $"Server=old-db.example;Port=3306;Database=olddb;User ID=olduser;Password={secret};SslMode=Preferred;CharacterSet=utf8mb4;";
        var oldRef = SaveSource(SourceKind.MySql, "mysql", original);
        var config = CreateV1Config();
        config.Sources["mysql"] = new SourceConnectionConfig
        {
            Kind = SourceKind.MySql, ConnectionStringEnv = oldRef, InstanceId = "mysql-old",
            CommandTimeoutSeconds = 95, FetchSizeBytes = 1048576
        };

        await using var host = await StartV1Async(config);
        var listing = await GetJsonAsync(host.Client, "/api/database-connections");
        var response = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
        {
            version = listing["version"]!.GetValue<string>(),
            catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
            kind = "MySql", name = "mysql", create = false, mode = "saved",
            host = "new-db.example", port = 3307, database = "newdb", username = "newuser",
            tls = "Required", charset = "utf8mb4", fetch = 2097152, timeout = 77, instanceId = "mysql-new"
        });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.StatusCode + " " + body);
        Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
        var disk = await File.ReadAllTextAsync(host.ConfigPath);
        Assert.DoesNotContain(secret, disk, StringComparison.Ordinal);
        Assert.DoesNotContain("Password=", disk, StringComparison.OrdinalIgnoreCase);

        var reloaded = (await HostConfiguration.ReadAsync(host.ConfigPath, default)).Config;
        var updated = reloaded.Sources["mysql"];
        Assert.NotEqual(oldRef, updated.ConnectionStringEnv);
        Assert.True(LocalCredentialStore.IsLocal(updated.ConnectionStringEnv));
        Assert.Equal("mysql-new", updated.InstanceId);
        Assert.Equal(77, updated.CommandTimeoutSeconds);
        Assert.Equal(2097152, updated.FetchSizeBytes);
        var resolved = CredentialResolver.ResolveConnectionString(updated);
        Assert.Contains(secret, resolved, StringComparison.Ordinal);
        Assert.Contains("new-db.example", resolved, StringComparison.Ordinal);
        var parsed = new MySqlConnectionStringBuilder(resolved);
        Assert.Equal("new-db.example", parsed.Server);
        Assert.Equal(3307u, parsed.Port);
        Assert.Equal("newdb", parsed.Database);
        Assert.Equal("newuser", parsed.UserID);
        Assert.Equal(secret, parsed.Password);
        Assert.Equal(MySqlSslMode.Required, parsed.SslMode);
        Assert.Equal("utf8mb4", parsed.CharacterSet);

        var owner = LocalCredentialStore.Owner(Project, "source", "mysql");
        Assert.True(File.Exists(Path.Combine(CredentialRoot(), oldRef + "." + owner + ".retired")));

        var after = await GetJsonAsync(host.Client, "/api/database-connections");
        var afterText = after.ToJsonString();
        Assert.DoesNotContain(secret, afterText, StringComparison.Ordinal);
        var item = Item(after, "mysql");
        Assert.Equal("new-db.example", item["host"]!.GetValue<string>());
        Assert.Equal(3307, item["port"]!.GetValue<int>());
        Assert.Equal("newdb", item["database"]!.GetValue<string>());
        Assert.Equal("newuser", item["username"]!.GetValue<string>());
        Assert.Equal("Required", item["tls"]!.GetValue<string>());
        Assert.Equal("utf8mb4", item["charset"]!.GetValue<string>());
        Assert.Equal(77, item["timeout"]!.GetValue<int>());
        Assert.Equal(2097152, item["fetch"]!.GetValue<int>());
        Assert.Equal("mysql-new", item["instanceId"]!.GetValue<string>());
        Assert.True(item["binding"]!["configured"]!.GetValue<bool>());
    }

    [Fact]
    public async Task SavedModeOracleSavePreservesPasswordAndSidMode()
    {
        const string secret = "oracle-SECRET-991";
        var original = "Data Source=\"(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=old-ora.example)(PORT=1521))" +
            $"(CONNECT_DATA=(SID=OLDSID)))\";User Id=oldora;Password={secret};";
        var oldRef = SaveSource(SourceKind.Oracle, "ora", original);
        var config = CreateV1Config();
        config.Sources["ora"] = new SourceConnectionConfig
        {
            Kind = SourceKind.Oracle, ConnectionStringEnv = oldRef, CommandTimeoutSeconds = 140, FetchSizeBytes = 777777
        };

        await using var host = await StartV1Async(config);
        var listing = await GetJsonAsync(host.Client, "/api/database-connections");
        var response = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
        {
            version = listing["version"]!.GetValue<string>(),
            catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
            kind = "Oracle", name = "ora", create = false, mode = "saved",
            host = "new-ora.example", port = 1529, database = "NEWSID", username = "newora", sid = true,
            fetch = 512000, timeout = 55
        });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.StatusCode + " " + body);
        Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
        var disk = await File.ReadAllTextAsync(host.ConfigPath);
        Assert.DoesNotContain(secret, disk, StringComparison.Ordinal);

        var reloaded = (await HostConfiguration.ReadAsync(host.ConfigPath, default)).Config;
        var updated = reloaded.Sources["ora"];
        Assert.NotEqual(oldRef, updated.ConnectionStringEnv);
        Assert.Equal(55, updated.CommandTimeoutSeconds);
        Assert.Equal(512000, updated.FetchSizeBytes);
        var resolved = CredentialResolver.ResolveConnectionString(updated);
        Assert.Contains(secret, resolved, StringComparison.Ordinal);
        Assert.Contains("HOST=new-ora.example", resolved, StringComparison.Ordinal);
        Assert.Contains("PORT=1529", resolved, StringComparison.Ordinal);
        Assert.Contains("SID=NEWSID", resolved, StringComparison.Ordinal);

        var owner = LocalCredentialStore.Owner(Project, "source", "ora");
        Assert.True(File.Exists(Path.Combine(CredentialRoot(), oldRef + "." + owner + ".retired")));
        var after = await GetJsonAsync(host.Client, "/api/database-connections");
        var item = Item(after, "ora");
        Assert.Equal("new-ora.example", item["host"]!.GetValue<string>());
        Assert.Equal(1529, item["port"]!.GetValue<int>());
        Assert.Equal("NEWSID", item["database"]!.GetValue<string>());
        Assert.True(item["sid"]!.GetValue<bool>());
        Assert.Null(item["serviceName"]);
        Assert.Equal("newora", item["username"]!.GetValue<string>());
        Assert.DoesNotContain(secret, after.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SavedModeMySqlV2SavePersistsFetchSizeAndKeepsOpaqueOptions()
    {
        const string secret = "mysql-V2-SECRET-43";
        var original = $"Server=old-v2.example;Port=3306;Database=v2old;User ID=v2user;Password={secret};SslMode=Preferred;";
        var oldRef = SaveSource(SourceKind.MySql, "mysql", original);
        var dorisRef = SaveDoris("doris-v2", "doris-V2-SECRET");
        var configPath = Path.Combine(NewHostDirectory(), "config.json");
        var dbPath = Path.Combine(Path.GetDirectoryName(configPath)!, "state.db").Replace("\\", "\\\\");
        await File.WriteAllTextAsync(configPath, $$"""
        {
          "FormatVersion": 2, "ProjectName": "{{Project}}", "StateDbPath": "{{dbPath}}",
          "Connections": {
            "mysql": { "Role": "source", "ProviderId": "lethewake.mysql", "InstanceId": "mysql-v2-old",
              "Options": { "ConnectionStringEnv": "{{oldRef}}", "CommandTimeoutSeconds": 120,
                "FetchSizeBytes": 1048576, "FutureOption": "keep-me" } },
            "doris": { "Role": "sink", "ProviderId": "lethewake.doris", "InstanceId": "doris-v2",
              "Options": { "Database": "ods_v2", "QueryHost": "doris-v2.example", "QueryPort": 9030,
                "FeHttpEndpoints": "http://doris-v2.example:8030", "Username": "writer",
                "PasswordEnv": "{{dorisRef}}", "HttpTimeoutSeconds": 300, "Compression": "Zstd" } }
          },
          "Pipelines": []
        }
        """);
        await using var host = await StartAsync(configPath,
            [new OracleSourceAdapter(), new MySqlSourceAdapter()], new SyncEngineServiceTests.FakeDorisSink());

        var listing = await GetJsonAsync(host.Client, "/api/database-connections");
        Assert.Equal(2, listing["items"]!.AsArray().Count);
        var response = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
        {
            version = listing["version"]!.GetValue<string>(),
            catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
            kind = "MySql", name = "mysql", create = false, mode = "saved",
            host = "new-v2.example", port = 3308, database = "v2new", username = "v2newuser",
            tls = "Required", charset = "utf8mb4", fetch = 2097152, timeout = 88
        });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.StatusCode + " " + body);
        Assert.DoesNotContain(secret, body, StringComparison.Ordinal);

        var diskText = await File.ReadAllTextAsync(configPath);
        Assert.DoesNotContain(secret, diskText, StringComparison.Ordinal);
        var document = JsonNode.Parse(diskText)!;
        var options = document["Connections"]!["mysql"]!["Options"]!;
        var newRef = options["ConnectionStringEnv"]!.GetValue<string>();
        Assert.NotEqual(oldRef, newRef);
        Assert.Equal(2097152, options["FetchSizeBytes"]!.GetValue<int>());
        Assert.Equal(88, options["CommandTimeoutSeconds"]!.GetValue<int>());
        Assert.Equal("keep-me", options["FutureOption"]!.GetValue<string>());
        Assert.Equal("mysql-v2-old", document["Connections"]!["mysql"]!["InstanceId"]!.GetValue<string>());

        var reloaded = (await HostConfiguration.ReadAsync(configPath, default)).Config;
        var updated = reloaded.Sources["mysql"];
        Assert.Equal(newRef, updated.ConnectionStringEnv);
        Assert.Equal(2097152, updated.FetchSizeBytes);
        Assert.Equal(88, updated.CommandTimeoutSeconds);
        var resolved = CredentialResolver.ResolveConnectionString(updated);
        Assert.Contains(secret, resolved, StringComparison.Ordinal);
        Assert.Contains("new-v2.example", resolved, StringComparison.Ordinal);
        var owner = LocalCredentialStore.Owner(Project, "source", "mysql");
        Assert.True(File.Exists(Path.Combine(CredentialRoot(), oldRef + "." + owner + ".retired")));

        var after = await GetJsonAsync(host.Client, "/api/database-connections");
        var item = Item(after, "mysql");
        Assert.Equal("new-v2.example", item["host"]!.GetValue<string>());
        Assert.Equal(3308, item["port"]!.GetValue<int>());
        Assert.Equal("v2new", item["database"]!.GetValue<string>());
        Assert.Equal("v2newuser", item["username"]!.GetValue<string>());
        Assert.Equal(2097152, item["fetch"]!.GetValue<int>());
        Assert.Equal(88, item["timeout"]!.GetValue<int>());
    }

    [Fact]
    public async Task SavedModeMissingSecretReturnsErrorWithoutChangingConfiguration()
    {
        var oldRef = SaveSource(SourceKind.MySql, "mysql",
            "Server=old.example;Port=3306;Database=olddb;User ID=olduser;Password=MISSING-SECRET;");
        var config = CreateV1Config();
        config.Sources["mysql"] = new SourceConnectionConfig { Kind = SourceKind.MySql, ConnectionStringEnv = oldRef };
        await using var host = await StartV1Async(config);
        var listing = await GetJsonAsync(host.Client, "/api/database-connections");
        var before = await File.ReadAllTextAsync(host.ConfigPath);
        LocalCredentialStore.Discard(oldRef!);

        var response = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
        {
            version = listing["version"]!.GetValue<string>(),
            catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
            kind = "MySql", name = "mysql", create = false, mode = "saved",
            host = "new.example", port = 3306, database = "newdb", username = "newuser"
        });
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("missing_secret_env", body, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllTextAsync(host.ConfigPath));
        Assert.DoesNotContain("MISSING-SECRET", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SavedModeDorisSavePreservesPasswordAndRotatesDestinationReference()
    {
        const string password = "doris-SECRET-77";
        var owner = LocalCredentialStore.Owner(Project, "sink", "Doris");
        var initial = new DorisSinkConfig
        {
            Database = "ods_old", QueryHost = "doris-old.example", QueryPort = 9030,
            FeHttpEndpoints = "http://doris-old.example:8030", Username = "writer_old",
            HttpTimeoutSeconds = 222, Compression = CompressionKind.Zstd
        };
        var oldRef = LocalCredentialStore.Save(LocalCredentialStore.Destination(initial), password, owner);
        initial = initial with { PasswordEnv = oldRef };
        var config = CreateV1Config() with { Doris = initial };
        await using var host = await StartV1Async(config);

        var listing = await GetJsonAsync(host.Client, "/api/database-connections");
        var response = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
        {
            version = listing["version"]!.GetValue<string>(),
            catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
            kind = "Doris", name = "Doris", create = false, mode = "saved",
            host = "doris-new.example", port = 9031, database = "ods_new", username = "writer_new",
            fe = "http://doris-new.example:8031", direct = false, timeout = 99, compression = "Gzip"
        });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.StatusCode + " " + body);
        Assert.DoesNotContain(password, body, StringComparison.Ordinal);
        var disk = await File.ReadAllTextAsync(host.ConfigPath);
        Assert.DoesNotContain(password, disk, StringComparison.Ordinal);

        var reloaded = (await HostConfiguration.ReadAsync(host.ConfigPath, default)).Config;
        var updated = reloaded.Doris;
        Assert.NotEqual(oldRef, updated.PasswordEnv);
        Assert.True(LocalCredentialStore.IsLocal(updated.PasswordEnv));
        Assert.Equal("doris-new.example", updated.QueryHost);
        Assert.Equal(9031, updated.QueryPort);
        Assert.Equal("ods_new", updated.Database);
        Assert.Equal("writer_new", updated.Username);
        Assert.Equal("http://doris-new.example:8031", updated.FeHttpEndpoints);
        Assert.Equal(99, updated.HttpTimeoutSeconds);
        Assert.Equal(CompressionKind.Gzip, updated.Compression);
        Assert.Equal(password, CredentialResolver.ResolveDorisCredentials(updated).Password);
        Assert.True(File.Exists(Path.Combine(CredentialRoot(), oldRef + "." + owner + ".retired")));

        var after = await GetJsonAsync(host.Client, "/api/database-connections");
        var item = Item(after, "Doris");
        Assert.Equal("doris-new.example", item["queryHost"]!.GetValue<string>());
        Assert.Equal(9031, item["queryPort"]!.GetValue<int>());
        Assert.Equal("ods_new", item["database"]!.GetValue<string>());
        Assert.Equal("writer_new", item["username"]!.GetValue<string>());
        Assert.Equal("http://doris-new.example:8031", item["feHttpEndpoints"]!.GetValue<string>());
        Assert.Equal(99, item["timeout"]!.GetValue<int>());
        Assert.Equal("Gzip", item["compression"]!.GetValue<string>());
        Assert.True(item["binding"]!["configured"]!.GetValue<bool>());
        Assert.DoesNotContain(password, after.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoveAndClearAreBlockedWhenLinkedOpenWorkExists()
    {
        var oldRef = SaveSource(SourceKind.MySql, "mysql",
            "Server=open.example;Port=3306;Database=open_db;User ID=open_user;Password=OPEN-SECRET;");
        var config = CreateV1Config();
        config.Sources["mysql"] = new SourceConnectionConfig { Kind = SourceKind.MySql, ConnectionStringEnv = oldRef };
        config.Tables.Add(new TableSyncConfig
        {
            Name = "orders_pipe", PipelineId = "pipe-orders", SourceName = "mysql",
            SourceTable = "ORDERS", TargetTable = "ods_orders", Columns = ["ID"], PrimaryKeys = ["ID"],
            UpdateTimeColumn = "UPDATED_AT"
        });
        await using var host = await StartV1Async(config);
        await host.Store.InitializeAsync(default);
        var cfg = (await HostConfiguration.ReadAsync(host.ConfigPath, default)).Config;
        var identity = TablePlan.Create(cfg, cfg.Tables.Single()).Identity;
        await host.Store.SaveOperationAsync(identity,
            new PendingOperation("op-open-1", OperationKind.Repair, "temporary_partition", OperationState.Replacing,
                Day: new DateOnly(2026, 5, 1)), default);

        var listing = await GetJsonAsync(host.Client, "/api/database-connections");
        var before = await File.ReadAllTextAsync(host.ConfigPath);
        var remove = await host.Client.PostAsJsonAsync("/api/database-connections/remove", new
        {
            version = listing["version"]!.GetValue<string>(),
            catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
            kind = "MySql", name = "mysql", create = false, mode = "local"
        });
        Assert.Equal(HttpStatusCode.Conflict, remove.StatusCode);
        Assert.Contains("connection_in_use", await remove.Content.ReadAsStringAsync());

        var clear = await host.Client.PostAsJsonAsync("/api/database-connections/clear", new
        {
            version = listing["version"]!.GetValue<string>(),
            catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
            kind = "MySql", name = "mysql", create = false, mode = "saved"
        });
        Assert.Equal(HttpStatusCode.Conflict, clear.StatusCode);
        Assert.Contains("connection_in_use", await clear.Content.ReadAsStringAsync());
        Assert.Equal(before, await File.ReadAllTextAsync(host.ConfigPath));
        var owner = LocalCredentialStore.Owner(Project, "source", "mysql");
        Assert.False(File.Exists(Path.Combine(CredentialRoot(), oldRef + "." + owner + ".retired")));
    }

    [Fact]
    public async Task DatabaseMutationsAreBlockedWhileARunningTaskExists()
    {
        var oldRef = SaveSource(SourceKind.MySql, "mysql",
            "Server=busy.example;Port=3306;Database=busy_db;User ID=busy_user;Password=BUSY-SECRET;");
        var config = CreateV1Config();
        config.Sources["mysql"] = new SourceConnectionConfig { Kind = SourceKind.MySql, ConnectionStringEnv = oldRef };
        await using var host = await StartV1Async(config);
        var listing = await GetJsonAsync(host.Client, "/api/database-connections");
        var tasks = host.App.Services.GetRequiredService<WebTaskManager>();
        var running = tasks.Start("sync-full", "orders", async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return "ok";
        });
        try
        {
            foreach (var operation in new[] { "clear", "save" })
            {
                var response = await host.Client.PostAsJsonAsync($"/api/database-connections/{operation}", new
                {
                    version = listing["version"]!.GetValue<string>(),
                    catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
                    kind = "MySql", name = "mysql", create = false, mode = "saved",
                    host = "busy2.example", port = 3306, database = "busy2", username = "busy2"
                });
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Contains("target_busy", await response.Content.ReadAsStringAsync());
            }
        }
        finally
        {
            tasks.TryCancel(running.TaskId);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && tasks.ListRecent(100).Any(x => x.TaskId == running.TaskId && x.Status == "Running"))
                await Task.Delay(25);
        }
    }

    [Fact]
    public async Task DisableV2EditReturns403ForDatabaseAndPluginMutations()
    {
        var config = CreateV1Config();
        config.Sources["ora"] = new SourceConnectionConfig { Kind = SourceKind.Oracle };
        await using var host = await StartV1Async(config, disableEdit: true);
        var listing = await host.Client.GetAsync("/api/database-connections");
        Assert.Equal(HttpStatusCode.Forbidden, listing.StatusCode);
        Assert.Contains("editing_disabled", await listing.Content.ReadAsStringAsync());

        using var put = new HttpRequestMessage(HttpMethod.Put, "/api/v2/connections/ora")
        {
            Content = JsonContent.Create(new { options = new { } })
        };
        var edit = await host.Client.SendAsync(put);
        Assert.Equal(HttpStatusCode.Forbidden, edit.StatusCode);
        var body = await edit.Content.ReadAsStringAsync();
        Assert.Contains("editing_disabled", body, StringComparison.Ordinal);
        Assert.Contains("\"code\":\"editing_disabled\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LegacyDescribeAndPreviewErrorsRedactConnectionStringsAndPasswords()
    {
        const string secret = "LEAK-PASSWORD-9000";
        var connection = $"Data Source=leak.example:1521/ORCL;User Id=leak_user;Password={secret};";
        var refId = SaveSource(SourceKind.Oracle, "ora", connection);
        var config = CreateV1Config();
        config.Sources["ora"] = new SourceConnectionConfig { Kind = SourceKind.Oracle, ConnectionStringEnv = refId };
        config.Tables.Add(new TableSyncConfig
        {
            Name = "orders", PipelineId = "pipe-leak", SourceName = "ora",
            SourceTable = "ORDERS", TargetTable = "ods_orders", Columns = ["ID"], PrimaryKeys = ["ID"],
            UpdateTimeColumn = "UPDATED_AT"
        });
        await using var host = await StartAsync(config, new LeakySourceAdapter(), new SyncEngineServiceTests.FakeDorisSink());

        foreach (var path in new[] { "/api/tables/orders/describe", "/api/tables/orders/preview?limit=1" })
        {
            var response = await host.Client.GetAsync(path);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
            Assert.DoesNotContain("Password=", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Data Source=", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("leak_user", body, StringComparison.Ordinal);
            Assert.DoesNotContain("leak.example", body, StringComparison.Ordinal);
            Assert.Contains("******", body, StringComparison.Ordinal);
        }
    }

    private static LetheWakeConfig CreateV1Config(string? dbPath = null) => new()
    {
        ProjectName = Project,
        StateDbPath = dbPath ?? "placeholder.state.db",
        Doris = new DorisSinkConfig
        {
            Database = "ods", QueryHost = "doris-old.example", QueryPort = 9030,
            FeHttpEndpoints = "http://doris-old.example:8030", Username = "writer"
        },
        Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
    };

    private static string? SaveSource(SourceKind kind, string name, string value) =>
        LocalCredentialStore.Save(kind.ToString(), value, LocalCredentialStore.Owner(Project, "source", name));

    private static string SaveDoris(string name, string value)
    {
        var sink = new DorisSinkConfig
        {
            Database = "ods_v2", QueryHost = "doris-v2.example", QueryPort = 9030,
            FeHttpEndpoints = "http://doris-v2.example:8030", Username = "writer"
        };
        return LocalCredentialStore.Save(LocalCredentialStore.Destination(sink), value,
            LocalCredentialStore.Owner(Project, "sink", name));
    }

    private string CredentialRoot() => Path.Combine(_home.FullName, "LetheWake", "credentials-v1");

    private string NewHostDirectory() => Directory.CreateTempSubdirectory("lw-conn-host-").FullName;

    private async Task<Host> StartV1Async(LetheWakeConfig config, bool disableEdit = false)
    {
        var dir = NewHostDirectory();
        var path = Path.Combine(dir, "config.json");
        var full = config with { StateDbPath = Path.Combine(dir, "state.db") };
        await File.WriteAllTextAsync(path, ConfigDocument.Serialize(full));
        return await StartAsync(path, [new OracleSourceAdapter(), new MySqlSourceAdapter()],
            new SyncEngineServiceTests.FakeDorisSink(), disableEdit);
    }

    private async Task<Host> StartAsync(LetheWakeConfig config, ISourceAdapter adapter, IDorisSink sink)
    {
        var dir = NewHostDirectory();
        var path = Path.Combine(dir, "config.json");
        var full = config with { StateDbPath = Path.Combine(dir, "state.db") };
        await File.WriteAllTextAsync(path, ConfigDocument.Serialize(full));
        return await StartAsync(path, [adapter], sink);
    }

    private static async Task<Host> StartAsync(string configPath, ISourceAdapter[] adapters, IDorisSink sink,
        bool disableEdit = false)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        var cfg = (await HostConfiguration.ReadAsync(configPath, default)).Config;
        var store = new SqliteStateStore(cfg.StateDbPath);
        var registry = ConnectorRegistry.Create(adapters, sink, null);
        var engine = new SyncEngineService(registry, store);
        var args = new List<string>
        {
            "--urls", "http://127.0.0.1:0", "--Logging:EventLog:LogLevel:Default", "None"
        };
        if (disableEdit) args.Add("--disable-v2-edit");
        var app = LetheWakeWebApp.Create(registry, args.ToArray(), cfg, engine, store,
            adapters.Select(a => a.Kind.ToString()).ToArray(), adapters, sink, configFilePath: configPath);
        await app.StartAsync();
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()), Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.Add("X-LetheWake-Editor", "1");
        return new Host(dir, configPath, store, app, client);
    }

    private static async Task<JsonNode> GetJsonAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.StatusCode + " " + body);
        return JsonNode.Parse(body)!;
    }

    private static JsonNode Item(JsonNode payload, string name) =>
        payload["items"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == name)!;

    private sealed class Host(string directory, string configPath, SqliteStateStore store,
        WebApplication app, HttpClient client) : IAsyncDisposable
    {
        internal WebApplication App { get; } = app;
        internal HttpClient Client { get; } = client;
        internal string ConfigPath { get; } = configPath;
        internal SqliteStateStore Store { get; } = store;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
            TestDatabase.Release(Path.Combine(directory, "state.db"));
            try { Directory.Delete(directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class LeakySourceAdapter : ISourceAdapter
    {
        public SourceKind Kind => SourceKind.Oracle;
        public Task TestConnectionAsync(SourceConnectionConfig connection, CancellationToken ct) => throw Leak(connection);
        public Task<TableSchema> DescribeTableAsync(SourceConnectionConfig connection, TableSyncConfig table,
            CancellationToken ct) => throw Leak(connection);
        public Task<IReadOnlyList<SplitSpec>> PlanFullSplitsAsync(SourceConnectionConfig connection,
            TableSyncConfig table, CancellationToken ct) => throw Leak(connection);
        public IAsyncEnumerable<RowRecord> ReadSplitAsync(SourceConnectionConfig connection, TableSyncConfig table,
            SplitSpec split, CancellationToken ct) => throw Leak(connection);
        public IAsyncEnumerable<RowRecord> ReadIncrementalAsync(SourceConnectionConfig connection,
            TableSyncConfig table, SyncWatermark? watermark, CancellationToken ct) => throw Leak(connection);
        public IAsyncEnumerable<RowRecord> ReadPartitionAsync(SourceConnectionConfig connection,
            TableSyncConfig table, DateOnly partitionDay, CancellationToken ct) => throw Leak(connection);
        public Task<IReadOnlyList<PartitionFingerprint>> ComputePartitionFingerprintsAsync(
            SourceConnectionConfig connection, TableSyncConfig table, DateOnly fromDay, DateOnly toDay,
            CancellationToken ct) => throw Leak(connection);
        public Task AcknowledgeWatermarkAsync(SourceConnectionConfig connection, TableSyncConfig table,
            SyncWatermark watermark, CancellationToken ct) => throw Leak(connection);

        private static InvalidOperationException Leak(SourceConnectionConfig connection) =>
            new("tcp connect failed: " + CredentialResolver.ResolveConnectionString(connection));
    }
}