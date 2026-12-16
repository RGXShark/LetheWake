using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Plugins;
using LetheWake.Core.Security;
using LetheWake.Host.Web;
using LetheWake.Sources.MySql;
using LetheWake.Sources.Oracle;
using LetheWake.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using Oracle.ManagedDataAccess.Client;
using Xunit;

namespace LetheWake.Tests;

[Collection("Isolated credential home")]
public sealed class AcceptanceRegressionTests : IDisposable
{
    private const string HomeEnv = "LETHEWAKE_CREDENTIAL_HOME";
    private const string Project = "acceptance-p1p2";
    private readonly string? _beforeHome = Environment.GetEnvironmentVariable(HomeEnv);
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("lw-p1p2-home-");

    public AcceptanceRegressionTests() => Environment.SetEnvironmentVariable(HomeEnv, _home.FullName);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(HomeEnv, _beforeHome);
        try { _home.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task P1_1_V1MutationsPreserveUnknownFieldsAcrossConnectionTableAndWideTable()
    {
        var original = MySqlConnection("old-db.example", 3306, "olddb", "olduser", "META-SECRET-1",
            "Pooling=false;Connection Timeout=12;Default Command Timeout=28;Allow User Variables=true;SslMode=Required;CharacterSet=utf8mb4;");
        var oldRef = SaveSource("mysql", original);
        var config = CreateV1Config();
        config.Sources["mysql"] = new SourceConnectionConfig
        {
            Kind = SourceKind.MySql, ConnectionStringEnv = oldRef, InstanceId = "mysql-old",
            CommandTimeoutSeconds = 80, FetchSizeBytes = 1000000
        };
        config.Tables.Add(OrderTable());
        config.WideTables.Add(OrderWide());
        await using var host = await StartWithUnknownV1Async(config);

        var listing = await GetJsonAsync(host.Client, "/api/database-connections");
        var meta = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
        {
            version = listing["version"]!.GetValue<string>(),
            catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
            kind = "MySql", name = "mysql", create = false, mode = "saved",
            host = "old-db.example", port = 3306, database = "olddb", username = "olduser",
            tls = "Required", charset = "utf8mb4", timeout = 115, fetch = 2000000
        });
        Assert.True(meta.StatusCode == HttpStatusCode.OK, await meta.Content.ReadAsStringAsync());
        Assert.DoesNotContain("META-SECRET-1", await meta.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var tableNode = JsonSerializer.SerializeToNode(config.Tables[0], LetheWakeWebApp.WriteJsonOptions)!.AsObject();
        tableNode["BatchRowCount"] = 500;
        var table = await host.Client.PutAsync("/api/tables/orders",
            new StringContent(tableNode.ToJsonString(), Encoding.UTF8, "application/json"));
        Assert.True(table.StatusCode == HttpStatusCode.OK, await table.Content.ReadAsStringAsync());

        var wideNode = JsonSerializer.SerializeToNode(config.WideTables[0], LetheWakeWebApp.WriteJsonOptions)!.AsObject();
        wideNode["Description"] = "updated-wide";
        var wide = await host.Client.PutAsync("/api/wide-tables/joined",
            new StringContent(wideNode.ToJsonString(), Encoding.UTF8, "application/json"));
        Assert.True(wide.StatusCode == HttpStatusCode.OK, await wide.Content.ReadAsStringAsync());

        var diskText = await File.ReadAllTextAsync(host.ConfigPath);
        Assert.DoesNotContain("META-SECRET-1", diskText, StringComparison.Ordinal);
        var disk = JsonNode.Parse(diskText)!.AsObject();
        AssertUnknownFields(disk, "kept");
        Assert.Equal(115, disk["Sources"]!["mysql"]!["CommandTimeoutSeconds"]!.GetValue<int>());
        Assert.Equal(500, disk["Tables"]![0]!["BatchRowCount"]!.GetValue<int>());
        Assert.Equal("updated-wide", disk["WideTables"]![0]!["Description"]!.GetValue<string>());
    }

    [Fact]
    public async Task P1_1_ExternalUnknownFieldEditChangesVersionAndRejectsStaleSave()
    {
        var original = MySqlConnection("external-db.example", 3306, "extdb", "extuser", "EXTERNAL-SECRET",
            "Pooling=false;Connection Timeout=12;");
        var oldRef = SaveSource("mysql", original);
        var config = CreateV1Config();
        config.Sources["mysql"] = new SourceConnectionConfig
        {
            Kind = SourceKind.MySql, ConnectionStringEnv = oldRef, InstanceId = "ext-old",
            CommandTimeoutSeconds = 70, FetchSizeBytes = 1000000
        };
        await using var host = await StartWithUnknownV1Async(config);

        var listing = await GetJsonAsync(host.Client, "/api/database-connections");
        var version = listing["version"]!.GetValue<string>();
        var originalDiskVersion = (await HostConfiguration.ReadAsync(host.ConfigPath, default)).Version;
        Assert.Equal(version, originalDiskVersion);

        var externalNode = JsonNode.Parse(await File.ReadAllTextAsync(host.ConfigPath))!.AsObject();
        externalNode["CustomTop"]!["marker"] = "external-only";
        var externalText = externalNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(host.ConfigPath, externalText);
        var editedVersion = (await HostConfiguration.ReadAsync(host.ConfigPath, default)).Version;
        Assert.NotEqual(version, editedVersion);

        var stale = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
        {
            version,
            catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
            kind = "MySql", name = "mysql", create = false, mode = "saved",
            timeout = 123, fetch = 3000000
        });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("config_disk_changed", (await stale.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());
        Assert.Equal(externalText, await File.ReadAllTextAsync(host.ConfigPath));
        var disk = JsonNode.Parse(await File.ReadAllTextAsync(host.ConfigPath))!;
        Assert.Equal("external-only", disk["CustomTop"]!["marker"]!.GetValue<string>());
        Assert.Equal(70, disk["Sources"]!["mysql"]!["CommandTimeoutSeconds"]!.GetValue<int>());
        Assert.Equal(oldRef, disk["Sources"]!["mysql"]!["ConnectionStringEnv"]!.GetValue<string>());
    }

    [Fact]
    public async Task P1_1_UnknownFieldListSurfacedInCoreWorkspacePreviewAndCli()
    {
        var original = MySqlConnection("migrate-db.example", 3306, "migdb", "miguser", "MIGRATE-SECRET",
            "Pooling=false;");
        var oldRef = SaveSource("mysql", original);
        var config = CreateV1Config();
        config.Sources["mysql"] = new SourceConnectionConfig
        {
            Kind = SourceKind.MySql, ConnectionStringEnv = oldRef, InstanceId = "mig-01",
            CommandTimeoutSeconds = 90, FetchSizeBytes = 1000000
        };
        config.Tables.Add(OrderTable());
        config.WideTables.Add(OrderWide());
        await using var host = await StartWithUnknownV1Async(config, attachWorkspace: true);

        string[] expected =
        [
            "Alerts.CustomOption", "CustomTop", "Doris.CustomOption", "Inspection.CustomOption",
            "Limits.CustomOption", "Logging.CustomOption", "Sources.mysql.CustomOption",
            "Tables[0].CustomOption", "Watchdog.CustomOption", "WideTables[0].CustomOption"
        ];
        var parsed = ConfigDocument.Parse(await File.ReadAllTextAsync(host.ConfigPath), host.ConfigPath);
        var method = typeof(ConfigDocument).GetMethod("FindUnknownV1Fields",
            BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method);
        var coreUnknown = Assert.IsAssignableFrom<IEnumerable<string>>(method!.Invoke(null, [parsed]));
        Assert.Equal(expected, coreUnknown.ToArray());

        var listing = await GetJsonAsync(host.Client, "/api/database-connections");
        var preview = await host.Client.PostAsJsonAsync("/api/workspace/preview", new
        {
            version = listing["version"]!.GetValue<string>()
        });
        var previewText = await preview.Content.ReadAsStringAsync();
        Assert.True(preview.StatusCode == HttpStatusCode.OK, preview.StatusCode + " " + previewText);
        var previewJson = JsonNode.Parse(previewText)!;
        Assert.Equal(expected, previewJson["unknownFields"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());

        var cli = FindCliDll();
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        start.ArgumentList.Add(cli);
        start.ArgumentList.Add("config");
        start.ArgumentList.Add("migrate");
        start.ArgumentList.Add("--config");
        start.ArgumentList.Add(host.ConfigPath);
        start.ArgumentList.Add("--dry-run");
        start.ArgumentList.Add("--json");
        using var process = Process.Start(start)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(timeout.Token);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        Assert.True(process.ExitCode == 0, "CLI exit " + process.ExitCode + ": " + stderr + "\n" + stdout);
        var cliJson = JsonNode.Parse(stdout)!;
        Assert.Equal(expected, cliJson["unknownFields"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
    }

    [Fact]
    public async Task P1_2_SavedModeMySqlMetadataOnlyPreservesExactConnectionStringLocalAndInline()
    {
        const string secret = "META;SECRET'\"=@!";
        var original = new MySqlConnectionStringBuilder
        {
            Server = "meta-mysql.example", Port = 3307, Database = "meta_db", UserID = "meta_user",
            Password = secret, Pooling = false, ConnectionTimeout = 12, DefaultCommandTimeout = 28,
            AllowUserVariables = true, SslMode = MySqlSslMode.Required, CharacterSet = "utf8mb4"
        }.ConnectionString;

        foreach (var inline in new[] { false, true })
        {
            var oldRef = inline ? null : SaveSource("mysql", original);
            var config = CreateV1Config();
            config.Sources["mysql"] = inline
                ? new SourceConnectionConfig
                {
                    Kind = SourceKind.MySql, ConnectionString = original, InstanceId = "meta-old",
                    CommandTimeoutSeconds = 80, FetchSizeBytes = 1000
                }
                : new SourceConnectionConfig
                {
                    Kind = SourceKind.MySql, ConnectionStringEnv = oldRef, InstanceId = "meta-old",
                    CommandTimeoutSeconds = 80, FetchSizeBytes = 1000
                };
            await using var host = await StartV1Async(config);
            var listing = await GetJsonAsync(host.Client, "/api/database-connections");
            var response = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
            {
                version = listing["version"]!.GetValue<string>(),
                catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
                kind = "MySql", name = "mysql", create = false, mode = "saved",
                host = "meta-mysql.example", port = 3307, database = "meta_db", username = "meta_user",
                tls = "Required", charset = "utf8mb4", timeout = 99, fetch = 4000, instanceId = "meta-new"
            });
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.StatusCode + " " + body);
            Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
            if (!inline)
                Assert.DoesNotContain(secret, await File.ReadAllTextAsync(host.ConfigPath), StringComparison.Ordinal);

            var updated = (await HostConfiguration.ReadAsync(host.ConfigPath, default)).Config.Sources["mysql"];
            Assert.Equal("meta-new", updated.InstanceId);
            Assert.Equal(99, updated.CommandTimeoutSeconds);
            Assert.Equal(4000, updated.FetchSizeBytes);
            var resolved = CredentialResolver.ResolveConnectionString(updated);
            Assert.Equal(original, resolved);
            var builder = new MySqlConnectionStringBuilder(resolved);
            Assert.False(builder.Pooling);
            Assert.Equal(12u, builder.ConnectionTimeout);
            Assert.Equal(28u, builder.DefaultCommandTimeout);
            Assert.True(builder.AllowUserVariables);
            Assert.Equal(MySqlSslMode.Required, builder.SslMode);
            Assert.Equal("utf8mb4", builder.CharacterSet);
            Assert.Equal(secret, builder.Password);
            if (!inline)
            {
                Assert.Equal(oldRef, updated.ConnectionStringEnv);
                var owner = LocalCredentialStore.Owner(Project, "source", "mysql");
                Assert.False(File.Exists(Path.Combine(CredentialRoot(), oldRef + "." + owner + ".retired")));
            }
        }
    }

    [Fact]
    public async Task P1_2_SavedModeMySqlAddressEditPreservesDriverOptionsAndSpecialPassword()
    {
        const string secret = "ADDR;SECRET'\"=@!";
        var original = new MySqlConnectionStringBuilder
        {
            Server = "addr-old.example", Port = 3306, Database = "addr_old", UserID = "addr_old_user",
            Password = secret, Pooling = false, ConnectionTimeout = 14, DefaultCommandTimeout = 33,
            AllowUserVariables = true, SslMode = MySqlSslMode.Required, CharacterSet = "utf8mb4"
        }.ConnectionString;

        foreach (var inline in new[] { false, true })
        {
            var oldRef = inline ? null : SaveSource("mysql", original);
            var config = CreateV1Config();
            config.Sources["mysql"] = inline
                ? new SourceConnectionConfig { Kind = SourceKind.MySql, ConnectionString = original }
                : new SourceConnectionConfig { Kind = SourceKind.MySql, ConnectionStringEnv = oldRef };
            await using var host = await StartV1Async(config);
            var listing = await GetJsonAsync(host.Client, "/api/database-connections");
            var response = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
            {
                version = listing["version"]!.GetValue<string>(),
                catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
                kind = "MySql", name = "mysql", create = false, mode = "saved",
                host = "addr-new.example", port = 3310, database = "addr_new", username = "addr_new_user",
                tls = "VerifyFull", charset = "utf8mb4", timeout = 66, fetch = 1500000
            });
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.StatusCode + " " + body);
            Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
            if (!inline)
                Assert.DoesNotContain(secret, await File.ReadAllTextAsync(host.ConfigPath), StringComparison.Ordinal);

            var updated = (await HostConfiguration.ReadAsync(host.ConfigPath, default)).Config.Sources["mysql"];
            Assert.Equal(SourceKind.MySql, updated.Kind);
            if (!inline)
            {
                Assert.NotEqual(oldRef, updated.ConnectionStringEnv);
                var owner = LocalCredentialStore.Owner(Project, "source", "mysql");
                Assert.True(File.Exists(Path.Combine(CredentialRoot(), oldRef + "." + owner + ".retired")));
            }
            var resolved = CredentialResolver.ResolveConnectionString(updated);
            var builder = new MySqlConnectionStringBuilder(resolved);
            Assert.Equal("addr-new.example", builder.Server);
            Assert.Equal(3310u, builder.Port);
            Assert.Equal("addr_new", builder.Database);
            Assert.Equal("addr_new_user", builder.UserID);
            Assert.Equal(secret, builder.Password);
            Assert.Equal(MySqlSslMode.VerifyFull, builder.SslMode);
            Assert.Equal("utf8mb4", builder.CharacterSet);
            Assert.False(builder.Pooling);
            Assert.Equal(14u, builder.ConnectionTimeout);
            Assert.Equal(33u, builder.DefaultCommandTimeout);
            Assert.True(builder.AllowUserVariables);
        }
    }

    [Fact]
    public async Task P1_2_SavedModeOracleStandardDescriptorPreservesOptionsAndSpecialPassword()
    {
        const string secret = "ora;SECRET'\"@!";
        const string original = "Data Source=\"(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=ora-old.example)(PORT=1521))" +
            "(CONNECT_DATA=(SID=OLDSID)))\";User Id=ora_old_user;Password=" + secret +
            ";Pooling=false;Connection Timeout=17;";
        var oldRef = SaveSource("ora", original, SourceKind.Oracle);
        var config = CreateV1Config();
        config.Sources["ora"] = new SourceConnectionConfig { Kind = SourceKind.Oracle, ConnectionStringEnv = oldRef };
        await using var host = await StartV1Async(config);
        var listing = await GetJsonAsync(host.Client, "/api/database-connections");
        var response = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
        {
            version = listing["version"]!.GetValue<string>(),
            catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
            kind = "Oracle", name = "ora", create = false, mode = "saved",
            host = "ora-new.example", port = 1530, database = "NEWSID", username = "ora_new_user", sid = true,
            timeout = 48, fetch = 512000
        });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.StatusCode + " " + body);
        Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, await File.ReadAllTextAsync(host.ConfigPath), StringComparison.Ordinal);
        var updated = (await HostConfiguration.ReadAsync(host.ConfigPath, default)).Config.Sources["ora"];
        Assert.NotEqual(oldRef, updated.ConnectionStringEnv);
        var resolved = CredentialResolver.ResolveConnectionString(updated);
        var builder = new OracleConnectionStringBuilder(resolved);
        Assert.Equal("ora_new_user", builder.UserID);
        Assert.Equal(secret, builder.Password);
        Assert.False(builder.Pooling);
        Assert.Equal(17, builder.ConnectionTimeout);
        Assert.Contains("ora-new.example", builder.DataSource, StringComparison.Ordinal);
        Assert.Contains("1530", builder.DataSource, StringComparison.Ordinal);
        Assert.Contains("NEWSID", builder.DataSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ora-old.example", builder.DataSource, StringComparison.Ordinal);
    }

    [Fact]
    public async Task P1_2_OracleComplexDescriptorBlocksAddressRewriteAndAllowsMetadataAndPasswordUpdate()
    {
        const string secret = "COMPLEX-ORA-SECRET-88";
        const string newSecret = "COMPLEX-ORA-NEW-SECRET-99";
        const string descriptor = "(DESCRIPTION=(ADDRESS_LIST=(ADDRESS=(PROTOCOL=TCP)(HOST=ora-a.example)(PORT=1521))" +
            "(ADDRESS=(PROTOCOL=TCP)(HOST=ora-b.example)(PORT=1521)))(FAILOVER=ON)(LOAD_BALANCE=ON)" +
            "(CONNECT_DATA=(SERVICE_NAME=ORCL)))";
        const string original = "Data Source=\"" + descriptor + "\";User Id=cfg_user;Password=" + secret +
            ";Pooling=false;Connection Timeout=21;";
        var oldRef = SaveSource("ora", original, SourceKind.Oracle);
        var config = CreateV1Config();
        config.Sources["ora"] = new SourceConnectionConfig
        {
            Kind = SourceKind.Oracle, ConnectionStringEnv = oldRef, InstanceId = "cluster-old",
            CommandTimeoutSeconds = 60, FetchSizeBytes = 1000
        };
        await using var host = await StartV1Async(config);

        var listing = await GetJsonAsync(host.Client, "/api/database-connections");
        var meta = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
        {
            version = listing["version"]!.GetValue<string>(),
            catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
            kind = "Oracle", name = "ora", create = false, mode = "saved",
            timeout = 120, fetch = 300000, instanceId = "cluster-new"
        });
        var metaBody = await meta.Content.ReadAsStringAsync();
        Assert.True(meta.StatusCode == HttpStatusCode.OK, meta.StatusCode + " " + metaBody);
        Assert.DoesNotContain(secret, metaBody, StringComparison.Ordinal);
        var afterMeta = await File.ReadAllTextAsync(host.ConfigPath);
        Assert.DoesNotContain(secret, afterMeta, StringComparison.Ordinal);
        var metaSource = (await HostConfiguration.ReadAsync(host.ConfigPath, default)).Config.Sources["ora"];
        Assert.Equal(oldRef, metaSource.ConnectionStringEnv);
        Assert.Equal(120, metaSource.CommandTimeoutSeconds);
        Assert.Equal("cluster-new", metaSource.InstanceId);
        Assert.Equal(original, CredentialResolver.ResolveConnectionString(metaSource));

        listing = await GetJsonAsync(host.Client, "/api/database-connections");
        var remap = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
        {
            version = listing["version"]!.GetValue<string>(),
            catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
            kind = "Oracle", name = "ora", create = false, mode = "saved",
            host = "ora-c.example", port = 1522, database = "ORCL", username = "cfg_user", sid = false,
            timeout = 120, fetch = 300000
        });
        var remapBody = await remap.Content.ReadAsStringAsync();
        Assert.True(remap.StatusCode == HttpStatusCode.Conflict, remap.StatusCode + " " + remapBody);
        Assert.Contains("connection_descriptor_unsupported", remapBody, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, remapBody, StringComparison.Ordinal);
        Assert.Equal(afterMeta, await File.ReadAllTextAsync(host.ConfigPath));
        var owner = LocalCredentialStore.Owner(Project, "source", "ora");
        Assert.False(File.Exists(Path.Combine(CredentialRoot(), oldRef + "." + owner + ".retired")));
        Assert.Equal(original, CredentialResolver.ResolveConnectionString(
            (await HostConfiguration.ReadAsync(host.ConfigPath, default)).Config.Sources["ora"]));

        listing = await GetJsonAsync(host.Client, "/api/database-connections");
        var rotate = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
        {
            version = listing["version"]!.GetValue<string>(),
            catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
            kind = "Oracle", name = "ora", create = false, mode = "local",
            host = "ora-a.example", port = 1521, database = "ORCL", username = "cfg_user", password = newSecret,
            sid = false, timeout = 120, fetch = 300000
        });
        var rotateBody = await rotate.Content.ReadAsStringAsync();
        Assert.True(rotate.StatusCode == HttpStatusCode.OK, rotate.StatusCode + " " + rotateBody);
        Assert.DoesNotContain(newSecret, rotateBody, StringComparison.Ordinal);
        Assert.DoesNotContain(newSecret, await File.ReadAllTextAsync(host.ConfigPath), StringComparison.Ordinal);
        var rotated = (await HostConfiguration.ReadAsync(host.ConfigPath, default)).Config.Sources["ora"];
        Assert.NotEqual(oldRef, rotated.ConnectionStringEnv);
        Assert.True(File.Exists(Path.Combine(CredentialRoot(), oldRef + "." + owner + ".retired")));
        var resolved = CredentialResolver.ResolveConnectionString(rotated);
        var builder = new OracleConnectionStringBuilder(resolved);
        Assert.Equal(newSecret, builder.Password);
        Assert.Equal("cfg_user", builder.UserID);
        Assert.Contains("ADDRESS_LIST", builder.DataSource, StringComparison.Ordinal);
        Assert.Contains("ora-b.example", builder.DataSource, StringComparison.Ordinal);
        Assert.Contains("FAILOVER=ON", builder.DataSource, StringComparison.Ordinal);
        Assert.False(builder.Pooling);
        Assert.Equal(21, builder.ConnectionTimeout);
    }

    [Fact]
    public async Task P1_2_LocalPasswordRotationPreservesMySqlDriverOptions()
    {
        const string secret = "ROTATE-OLD-SECRET";
        const string newSecret = "ROTATE;NEW'\"SECRET";
        var original = new MySqlConnectionStringBuilder
        {
            Server = "rotate.example", Port = 3308, Database = "rotate_db", UserID = "rotate_user",
            Password = secret, Pooling = false, ConnectionTimeout = 15, DefaultCommandTimeout = 35,
            AllowUserVariables = true, SslMode = MySqlSslMode.Required, CharacterSet = "utf8mb4"
        }.ConnectionString;
        var oldRef = SaveSource("mysql", original);
        var config = CreateV1Config();
        config.Sources["mysql"] = new SourceConnectionConfig { Kind = SourceKind.MySql, ConnectionStringEnv = oldRef };
        await using var host = await StartV1Async(config);
        var listing = await GetJsonAsync(host.Client, "/api/database-connections");
        var response = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
        {
            version = listing["version"]!.GetValue<string>(),
            catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
            kind = "MySql", name = "mysql", create = false, mode = "local",
            host = "rotate.example", port = 3308, database = "rotate_db", username = "rotate_user",
            password = newSecret, tls = "Required", charset = "utf8mb4"
        });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.StatusCode + " " + body);
        Assert.DoesNotContain(newSecret, body, StringComparison.Ordinal);
        Assert.DoesNotContain(newSecret, await File.ReadAllTextAsync(host.ConfigPath), StringComparison.Ordinal);
        var updated = (await HostConfiguration.ReadAsync(host.ConfigPath, default)).Config.Sources["mysql"];
        Assert.NotEqual(oldRef, updated.ConnectionStringEnv);
        var owner = LocalCredentialStore.Owner(Project, "source", "mysql");
        Assert.True(File.Exists(Path.Combine(CredentialRoot(), oldRef + "." + owner + ".retired")));
        var resolved = CredentialResolver.ResolveConnectionString(updated);
        Assert.DoesNotContain(secret, resolved, StringComparison.Ordinal);
        var builder = new MySqlConnectionStringBuilder(resolved);
        Assert.Equal(newSecret, builder.Password);
        Assert.Equal("rotate.example", builder.Server);
        Assert.Equal(3308u, builder.Port);
        Assert.False(builder.Pooling);
        Assert.Equal(15u, builder.ConnectionTimeout);
        Assert.Equal(35u, builder.DefaultCommandTimeout);
        Assert.True(builder.AllowUserVariables);
        Assert.Equal(MySqlSslMode.Required, builder.SslMode);
        Assert.Equal("utf8mb4", builder.CharacterSet);
    }

    [Fact]
    public async Task P1_3_ExternalDaemonLockBlocksDangerousOperationsAndAllowsOnlineRotation()
    {
        const string secret = "EXTERNAL-OLD-SECRET";
        const string newSecret = "EXTERNAL-NEW-SECRET";
        var original = new MySqlConnectionStringBuilder
        {
            Server = "guard.example", Port = 3306, Database = "guard_db", UserID = "guard_user",
            Password = secret, Pooling = false, ConnectionTimeout = 13
        }.ConnectionString;
        var oldRef = SaveSource("mysql", original);
        var config = CreateV1Config();
        config.Sources["mysql"] = new SourceConnectionConfig
        {
            Kind = SourceKind.MySql, ConnectionStringEnv = oldRef, InstanceId = "guard-01"
        };
        config.Tables.Add(OrderTable());
        config.WideTables.Add(OrderWide());
        await using var host = await StartV1Async(config);

        var listing = await GetJsonAsync(host.Client, "/api/database-connections");
        var version = listing["version"]!.GetValue<string>();
        var catalogVersion = listing["catalogVersion"]!.GetValue<string>();
        var beforeConfig = await File.ReadAllTextAsync(host.ConfigPath);
        var beforeFiles = CredentialFiles();
        var statePath = Path.Combine(host.Directory, "state.db");
        var beforeState = File.Exists(statePath) ? await File.ReadAllBytesAsync(statePath) : [];

        await using var lockHolder = await LockHolder.StartAsync(Path.Combine(host.Directory, "lethewake.heartbeat.json.daemon.lock"));
        var owner = LocalCredentialStore.Owner(Project, "source", "mysql");
        var retiredPath = Path.Combine(CredentialRoot(), oldRef + "." + owner + ".retired");

        var clear = await host.Client.PostAsJsonAsync("/api/database-connections/clear", new
        {
            version, catalogVersion, kind = "MySql", name = "mysql", create = false, mode = "saved"
        });
        var clearBody = await clear.Content.ReadAsStringAsync();
        Assert.True(clear.StatusCode == HttpStatusCode.Conflict, clear.StatusCode + " " + clearBody);
        Assert.Contains("external_daemon_running", clearBody, StringComparison.Ordinal);
        Assert.Equal(beforeConfig, await File.ReadAllTextAsync(host.ConfigPath));
        Assert.Equal(beforeFiles, CredentialFiles());
        Assert.False(File.Exists(retiredPath));

        var remove = await host.Client.PostAsJsonAsync("/api/database-connections/remove", new
        {
            version, catalogVersion, kind = "MySql", name = "mysql", create = false, mode = "saved"
        });
        var removeBody = await remove.Content.ReadAsStringAsync();
        Assert.True(remove.StatusCode == HttpStatusCode.Conflict, remove.StatusCode + " " + removeBody);
        Assert.Contains("external_daemon_running", removeBody, StringComparison.Ordinal);
        Assert.Equal(beforeConfig, await File.ReadAllTextAsync(host.ConfigPath));

        var remap = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
        {
            version, catalogVersion, kind = "MySql", name = "mysql", create = false, mode = "saved",
            host = "guard-new.example", port = 3306, database = "guard_new", username = "guard_user",
            timeout = 77
        });
        var remapBody = await remap.Content.ReadAsStringAsync();
        Assert.True(remap.StatusCode == HttpStatusCode.Conflict, remap.StatusCode + " " + remapBody);
        Assert.Contains("external_daemon_running", remapBody, StringComparison.Ordinal);
        Assert.Equal(beforeConfig, await File.ReadAllTextAsync(host.ConfigPath));
        Assert.Equal(beforeFiles, CredentialFiles());

        var tableDelete = await host.Client.DeleteAsync("/api/tables/orders");
        var tableDeleteBody = await tableDelete.Content.ReadAsStringAsync();
        Assert.True(tableDelete.StatusCode == HttpStatusCode.Conflict, tableDelete.StatusCode + " " + tableDeleteBody);
        Assert.Contains("external_daemon_running", tableDeleteBody, StringComparison.Ordinal);
        var tablePut = await host.Client.PutAsync("/api/tables/orders",
            new StringContent(JsonSerializer.SerializeToNode(config.Tables[0], LetheWakeWebApp.WriteJsonOptions)!.ToJsonString(),
                Encoding.UTF8, "application/json"));
        var tablePutBody = await tablePut.Content.ReadAsStringAsync();
        Assert.True(tablePut.StatusCode == HttpStatusCode.Conflict, tablePut.StatusCode + " " + tablePutBody);
        Assert.Contains("external_daemon_running", tablePutBody, StringComparison.Ordinal);
        var wideDelete = await host.Client.DeleteAsync("/api/wide-tables/joined");
        var wideDeleteBody = await wideDelete.Content.ReadAsStringAsync();
        Assert.True(wideDelete.StatusCode == HttpStatusCode.Conflict, wideDelete.StatusCode + " " + wideDeleteBody);
        Assert.Contains("external_daemon_running", wideDeleteBody, StringComparison.Ordinal);
        Assert.Equal(beforeConfig, await File.ReadAllTextAsync(host.ConfigPath));
        Assert.Equal(beforeFiles, CredentialFiles());
        Assert.Equal(Convert.ToBase64String(beforeState),
            Convert.ToBase64String(File.Exists(statePath) ? await File.ReadAllBytesAsync(statePath) : []));

        var rotate = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
        {
            version, catalogVersion, kind = "MySql", name = "mysql", create = false, mode = "local",
            host = "guard.example", port = 3306, database = "guard_db", username = "guard_user",
            password = newSecret, tls = "Preferred", charset = "utf8mb4", timeout = 88
        });
        var rotateBody = await rotate.Content.ReadAsStringAsync();
        Assert.True(rotate.StatusCode == HttpStatusCode.OK, rotate.StatusCode + " " + rotateBody);
        Assert.DoesNotContain(newSecret, rotateBody, StringComparison.Ordinal);
        var rotated = (await HostConfiguration.ReadAsync(host.ConfigPath, default)).Config.Sources["mysql"];
        Assert.NotEqual(oldRef, rotated.ConnectionStringEnv);
        Assert.True(File.Exists(retiredPath));
        var resolved = CredentialResolver.ResolveConnectionString(rotated);
        var builder = new MySqlConnectionStringBuilder(resolved);
        Assert.Equal(newSecret, builder.Password);
        Assert.False(builder.Pooling);
        Assert.Equal(13u, builder.ConnectionTimeout);

        await lockHolder.ReleaseAsync();
        listing = await GetJsonAsync(host.Client, "/api/database-connections");
        var clearAfter = await host.Client.PostAsJsonAsync("/api/database-connections/clear", new
        {
            version = listing["version"]!.GetValue<string>(),
            catalogVersion = listing["catalogVersion"]!.GetValue<string>(),
            kind = "MySql", name = "mysql", create = false, mode = "saved"
        });
        var clearAfterBody = await clearAfter.Content.ReadAsStringAsync();
        Assert.True(clearAfter.StatusCode == HttpStatusCode.OK, clearAfter.StatusCode + " " + clearAfterBody);
        var cleared = (await HostConfiguration.ReadAsync(host.ConfigPath, default)).Config.Sources["mysql"];
        Assert.StartsWith("LETHEWAKE_UNBOUND_", cleared.ConnectionStringEnv, StringComparison.Ordinal);
    }

    [Fact]
    public async Task P1_3_ExternalDaemonLockBlocksV2StructuralEdits()
    {
        var dir = Directory.CreateTempSubdirectory("lw-p1p2-v2-").FullName;
        var path = Path.Combine(dir, "config.json");
        await File.WriteAllTextAsync(path, """
        {
          "FormatVersion": 2, "ProjectName": "acceptance-v2", "StateDbPath": "state.db",
          "Connections": {
            "mysql": { "Role": "source", "ProviderId": "lethewake.mysql", "InstanceId": "my-1",
              "Options": { "ConnectionStringEnv": "LETHEWAKE_TEST_ENV", "CommandTimeoutSeconds": 30, "FetchSizeBytes": 1024 } },
            "doris": { "Role": "sink", "ProviderId": "lethewake.doris", "InstanceId": "cl-1",
              "Options": { "Database": "ods", "QueryHost": "doris.example", "QueryPort": 9030,
                "FeHttpEndpoints": "http://doris.example:8030", "Username": "writer" } }
          },
          "Pipelines": []
        }
        """);
        await using var host = await StartHostAsync(path, [new OracleSourceAdapter(), new MySqlSourceAdapter()],
            new SyncEngineServiceTests.FakeDorisSink());
        var before = await File.ReadAllTextAsync(path);
        var plugins = await GetJsonAsync(host.Client, "/api/plugins");
        var version = plugins["configVersion"]!.GetValue<string>();
        var catalogVersion = plugins["catalogVersion"]!.GetValue<string>();

        await using var lockHolder = await LockHolder.StartAsync(Path.Combine(dir, "lethewake.heartbeat.json.daemon.lock"));
        using var put = new HttpRequestMessage(HttpMethod.Put, "/api/v2/connections/mysql")
        {
            Content = JsonContent.Create(new { options = new { ConnectionStringEnv = "LETHEWAKE_TEST_ENV",
                CommandTimeoutSeconds = 45, FetchSizeBytes = 2048 } })
        };
        put.Headers.TryAddWithoutValidation("If-Match", "\"" + version + "\"");
        put.Headers.TryAddWithoutValidation("X-Catalog-Version", catalogVersion);
        var edit = await host.Client.SendAsync(put);
        var editBody = await edit.Content.ReadAsStringAsync();
        Assert.True(edit.StatusCode == HttpStatusCode.Conflict, edit.StatusCode + " " + editBody);
        Assert.Contains("external_daemon_running", editBody, StringComparison.Ordinal);

        using var delete = new HttpRequestMessage(HttpMethod.Delete, "/api/v2/connections/mysql");
        delete.Headers.TryAddWithoutValidation("If-Match", "\"" + version + "\"");
        delete.Headers.TryAddWithoutValidation("X-Catalog-Version", catalogVersion);
        var removed = await host.Client.SendAsync(delete);
        var removedBody = await removed.Content.ReadAsStringAsync();
        Assert.True(removed.StatusCode == HttpStatusCode.Conflict, removed.StatusCode + " " + removedBody);
        Assert.Contains("external_daemon_running", removedBody, StringComparison.Ordinal);

        using var post = new HttpRequestMessage(HttpMethod.Post, "/api/v2/connections")
        {
            Content = JsonContent.Create(new { name = "new", role = "source", providerId = "lethewake.mysql",
                instanceId = "another", options = new { ConnectionStringEnv = "LETHEWAKE_TEST_ENV" } })
        };
        post.Headers.TryAddWithoutValidation("If-Match", "\"" + version + "\"");
        post.Headers.TryAddWithoutValidation("X-Catalog-Version", catalogVersion);
        var created = await host.Client.SendAsync(post);
        var createdBody = await created.Content.ReadAsStringAsync();
        Assert.True(created.StatusCode == HttpStatusCode.Conflict, created.StatusCode + " " + createdBody);
        Assert.Contains("external_daemon_running", createdBody, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllTextAsync(path));
        await lockHolder.ReleaseAsync();
    }

    [Fact]
    public async Task P1_3_ManagedDaemonBlocksDangerousOperationsWhileOnlineRotationSucceeds()
    {
        const string secret = "MANAGED-OLD-SECRET";
        const string newSecret = "MANAGED-NEW-SECRET";
        var original = new MySqlConnectionStringBuilder
        {
            Server = "managed.example", Port = 3306, Database = "managed_db", UserID = "managed_user",
            Password = secret, Pooling = false, ConnectionTimeout = 16
        }.ConnectionString;
        var oldRef = SaveSource("mysql", original);
        var config = CreateV1Config();
        config.Sources["mysql"] = new SourceConnectionConfig
        {
            Kind = SourceKind.MySql, ConnectionStringEnv = oldRef, InstanceId = "managed-01"
        };
        config.Tables.Add(OrderTable());
        config.WideTables.Add(OrderWide());
        await using var host = await StartV1Async(config, attachWorkspace: true);
        var workspace = host.Workspace!;
        using var daemon = StartSleepingProcess();
        var workspaceType = typeof(LetheWakeWebApp).Assembly.GetType("LetheWake.Host.Web.WorkspaceHost", throwOnError: true)!;
        workspaceType.GetField("_daemon", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(workspace, daemon);

        var listing = await GetJsonAsync(host.Client, "/api/database-connections");
        var version = listing["version"]!.GetValue<string>();
        var catalogVersion = listing["catalogVersion"]!.GetValue<string>();
        var before = await File.ReadAllTextAsync(host.ConfigPath);
        var beforeFiles = CredentialFiles();
        var owner = LocalCredentialStore.Owner(Project, "source", "mysql");
        var retiredPath = Path.Combine(CredentialRoot(), oldRef + "." + owner + ".retired");

        var clear = await host.Client.PostAsJsonAsync("/api/database-connections/clear", new
        {
            version, catalogVersion, kind = "MySql", name = "mysql", create = false, mode = "saved"
        });
        Assert.Equal(HttpStatusCode.Conflict, clear.StatusCode);
        Assert.Contains("target_busy", await clear.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var remap = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
        {
            version, catalogVersion, kind = "MySql", name = "mysql", create = false, mode = "saved",
            host = "managed-new.example", port = 3306, database = "managed_new", username = "managed_user"
        });
        Assert.Equal(HttpStatusCode.Conflict, remap.StatusCode);
        Assert.Contains("target_busy", await remap.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var tableDelete = await host.Client.DeleteAsync("/api/tables/orders");
        Assert.Equal(HttpStatusCode.Conflict, tableDelete.StatusCode);
        Assert.Contains("target_busy", await tableDelete.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var wideDelete = await host.Client.DeleteAsync("/api/wide-tables/joined");
        Assert.Equal(HttpStatusCode.Conflict, wideDelete.StatusCode);
        Assert.Contains("target_busy", await wideDelete.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllTextAsync(host.ConfigPath));
        Assert.Equal(beforeFiles, CredentialFiles());
        Assert.False(File.Exists(retiredPath));

        var rotate = await host.Client.PostAsJsonAsync("/api/database-connections/save", new
        {
            version, catalogVersion, kind = "MySql", name = "mysql", create = false, mode = "local",
            host = "managed.example", port = 3306, database = "managed_db", username = "managed_user",
            password = newSecret, tls = "Preferred", charset = "utf8mb4"
        });
        var rotateBody = await rotate.Content.ReadAsStringAsync();
        Assert.True(rotate.StatusCode == HttpStatusCode.OK, rotate.StatusCode + " " + rotateBody);
        Assert.DoesNotContain(newSecret, rotateBody, StringComparison.Ordinal);
        var rotated = (await HostConfiguration.ReadAsync(host.ConfigPath, default)).Config.Sources["mysql"];
        Assert.NotEqual(oldRef, rotated.ConnectionStringEnv);
        Assert.True(File.Exists(retiredPath));
        var builder = new MySqlConnectionStringBuilder(CredentialResolver.ResolveConnectionString(rotated));
        Assert.Equal(newSecret, builder.Password);
        Assert.False(builder.Pooling);
        Assert.Equal(16u, builder.ConnectionTimeout);

        daemon.Kill(entireProcessTree: true);
        await daemon.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var tableDeleteAfter = await host.Client.DeleteAsync("/api/tables/orders");
        var afterBody = await tableDeleteAfter.Content.ReadAsStringAsync();
        Assert.True(tableDeleteAfter.StatusCode == HttpStatusCode.OK, tableDeleteAfter.StatusCode + " " + afterBody);
    }

    [Fact]
    public void P2_ProbeConnectionStringsDisablePoolingAndPreserveOptions()
    {
        var mysqlMethod = typeof(MySqlSourceAdapter).GetMethod("BuildProbeConnectionString",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(mysqlMethod);
        const string mysqlSecret = "PROBE;SECRET'\"=@!";
        var mysqlInput = new MySqlConnectionStringBuilder
        {
            Server = "probe-mysql.example", Port = 3309, Database = "probe_db", UserID = "probe_user",
            Password = mysqlSecret, Pooling = true, ConnectionTimeout = 12, DefaultCommandTimeout = 28,
            AllowUserVariables = true, SslMode = MySqlSslMode.VerifyFull, CharacterSet = "utf8mb4"
        }.ConnectionString;
        var mysqlProbe = (string)mysqlMethod!.Invoke(null, [mysqlInput])!;
        var mysqlParsed = new MySqlConnectionStringBuilder(mysqlProbe);
        Assert.False(mysqlParsed.Pooling);
        Assert.Equal("probe-mysql.example", mysqlParsed.Server);
        Assert.Equal(3309u, mysqlParsed.Port);
        Assert.Equal("probe_db", mysqlParsed.Database);
        Assert.Equal("probe_user", mysqlParsed.UserID);
        Assert.Equal(mysqlSecret, mysqlParsed.Password);
        Assert.Equal(MySqlSslMode.VerifyFull, mysqlParsed.SslMode);
        Assert.Equal("utf8mb4", mysqlParsed.CharacterSet);
        Assert.Equal(12u, mysqlParsed.ConnectionTimeout);
        Assert.Equal(28u, mysqlParsed.DefaultCommandTimeout);
        Assert.True(mysqlParsed.AllowUserVariables);

        var oracleMethod = typeof(OracleSourceAdapter).GetMethod("BuildProbeConnectionString",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(oracleMethod);
        var oracleSecret = "ora-PROBE-SECRET";
        var oracleBuilder = new OracleConnectionStringBuilder
        {
            DataSource = "probe-ora.example:1521/PROBEPDB", UserID = "probe_ora",
            Password = oracleSecret, Pooling = true, ConnectionTimeout = 19
        };
        var oracleInput = oracleBuilder.ConnectionString;
        var oracleProbe = (string)oracleMethod!.Invoke(null, [oracleInput])!;
        var oracleParsed = new OracleConnectionStringBuilder(oracleProbe);
        Assert.False(oracleParsed.Pooling);
        Assert.Equal("probe-ora.example:1521/PROBEPDB", oracleParsed.DataSource);
        Assert.Equal("probe_ora", oracleParsed.UserID);
        Assert.Equal(oracleSecret, oracleParsed.Password);
        Assert.Equal(19, oracleParsed.ConnectionTimeout);
    }

    private static LetheWakeConfig CreateV1Config() => new()
    {
        ProjectName = Project,
        StateDbPath = "placeholder.state.db",
        Doris = new DorisSinkConfig
        {
            Database = "ods", QueryHost = "doris.example", QueryPort = 9030,
            FeHttpEndpoints = "http://doris.example:8030", Username = "writer"
        },
        Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
    };

    private static TableSyncConfig OrderTable() => new()
    {
        Name = "orders", PipelineId = "pipe-orders", SourceName = "mysql",
        SourceTable = "ORDERS", TargetTable = "ods_orders", Columns = ["ID", "UPDATED_AT"],
        PrimaryKeys = ["ID"], UpdateTimeColumn = "UPDATED_AT", BatchRowCount = 1000
    };

    private static WideTableConfig OrderWide() => new()
    {
        Name = "joined", Kind = WideTableKind.AsyncMv, Description = "initial-wide",
        UpstreamTables = ["orders"], QuerySql = "SELECT ID FROM ods_orders"
    };

    private static string MySqlConnection(string host, uint port, string database, string user, string secret, string options) =>
        new MySqlConnectionStringBuilder
        {
            Server = host, Port = port, Database = database, UserID = user, Password = secret
        }.ConnectionString.TrimEnd(';') + ";" + options;

    private static string? SaveSource(string name, string value, SourceKind kind = SourceKind.MySql) =>
        LocalCredentialStore.Save(kind.ToString(), value, LocalCredentialStore.Owner(Project, "source", name));

    private string CredentialRoot() => Path.Combine(_home.FullName, "LetheWake", "credentials-v1");

    private string[] CredentialFiles()
    {
        var root = CredentialRoot();
        return Directory.Exists(root)
            ? Directory.GetFiles(root).Select(Path.GetFileName).Where(x => x is not null).OrderBy(x => x, StringComparer.Ordinal).Select(x => x!).ToArray()
            : [];
    }

    private async Task<Host> StartWithUnknownV1Async(LetheWakeConfig config, bool attachWorkspace = false)
    {
        var dir = Directory.CreateTempSubdirectory("lw-p1p2-host-").FullName;
        var path = Path.Combine(dir, "config.json");
        var full = config with { StateDbPath = Path.Combine(dir, "state.db") };
        var root = JsonNode.Parse(ConfigDocument.Serialize(full))!.AsObject();
        ApplyUnknownFields(root, "kept");
        await File.WriteAllTextAsync(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return await StartHostAsync(path, [new OracleSourceAdapter(), new MySqlSourceAdapter()],
            new SyncEngineServiceTests.FakeDorisSink(), attachWorkspace);
    }

    private async Task<Host> StartV1Async(LetheWakeConfig config, bool attachWorkspace = false)
    {
        var dir = Directory.CreateTempSubdirectory("lw-p1p2-host-").FullName;
        var path = Path.Combine(dir, "config.json");
        var full = config with { StateDbPath = Path.Combine(dir, "state.db") };
        await File.WriteAllTextAsync(path, ConfigDocument.Serialize(full));
        return await StartHostAsync(path, [new OracleSourceAdapter(), new MySqlSourceAdapter()],
            new SyncEngineServiceTests.FakeDorisSink(), attachWorkspace);
    }

    private static async Task<Host> StartHostAsync(string configPath, ISourceAdapter[] adapters, IDorisSink sink,
        bool attachWorkspace = false)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        var cfg = (await HostConfiguration.ReadAsync(configPath, default)).Config;
        var store = new SqliteStateStore(cfg.StateDbPath);
        var registry = ConnectorRegistry.Create(adapters, sink, null);
        var engine = new SyncEngineService(registry, store);
        var app = LetheWakeWebApp.Create(registry,
            ["--urls", "http://127.0.0.1:0", "--Logging:EventLog:LogLevel:Default", "None"],
            cfg, engine, store, adapters.Select(a => a.Kind.ToString()).ToArray(), adapters, sink,
            configFilePath: configPath);
        object? workspace = null;
        if (attachWorkspace)
        {
            var workspaceType = typeof(LetheWakeWebApp).Assembly.GetType("LetheWake.Host.Web.WorkspaceHost", throwOnError: true)!;
            workspace = Activator.CreateInstance(workspaceType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, new object?[] { null, configPath, null, null }, null)!;
            workspaceType.GetMethod("Attach", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .Invoke(workspace, [app, registry, store, false]);
        }
        await app.StartAsync();
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()), Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.Add("X-LetheWake-Editor", "1");
        return new Host(dir, configPath, store, app, client, workspace);
    }

    private static async Task<JsonNode> GetJsonAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.StatusCode + " " + body);
        return JsonNode.Parse(body)!;
    }

    private static JsonObject EnsureObject(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject existing) return existing;
        var created = new JsonObject();
        parent[key] = created;
        return created;
    }

    private static void ApplyUnknownFields(JsonObject root, string marker)
    {
        root["CustomTop"] = new JsonObject { ["marker"] = marker, ["count"] = 3 };
        EnsureObject(EnsureObject(root, "Sources"), "mysql")["CustomOption"] = marker + "-source";
        EnsureObject(root, "Doris")["CustomOption"] = marker + "-Doris";
        if (root["Tables"] is JsonArray tables && tables.Count > 0)
            EnsureObject(tables[0]!.AsObject(), "CustomOption")["marker"] = marker;
        if (root["WideTables"] is JsonArray wideTables && wideTables.Count > 0)
            EnsureObject(wideTables[0]!.AsObject(), "CustomOption")["marker"] = marker;
        foreach (var section in new[] { "Limits", "Inspection", "Alerts", "Logging", "Watchdog" })
            EnsureObject(root, section)["CustomOption"] = marker + "-" + section;
    }

    private static void AssertUnknownFields(JsonObject root, string marker)
    {
        Assert.Equal(marker, root["CustomTop"]!["marker"]!.GetValue<string>());
        Assert.Equal(3, root["CustomTop"]!["count"]!.GetValue<int>());
        Assert.Equal(marker + "-source", root["Sources"]!["mysql"]!["CustomOption"]!.GetValue<string>());
        Assert.Equal(marker + "-Doris", root["Doris"]!["CustomOption"]!.GetValue<string>());
        Assert.Equal(marker, root["Tables"]![0]!["CustomOption"]!["marker"]!.GetValue<string>());
        Assert.Equal(marker, root["WideTables"]![0]!["CustomOption"]!["marker"]!.GetValue<string>());
        foreach (var section in new[] { "Limits", "Inspection", "Alerts", "Logging", "Watchdog" })
            Assert.Equal(marker + "-" + section, root[section]!["CustomOption"]!.GetValue<string>());
    }

    private static string FindCliDll()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "LetheWake.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var configuration = AppContext.BaseDirectory.Contains("\\Release\\", StringComparison.OrdinalIgnoreCase)
            || AppContext.BaseDirectory.Contains("/Release/", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        var dll = Path.Combine(dir!.FullName, "src", "LetheWake.Host.Cli", "bin", configuration, "net11.0", "lethewake.dll");
        Assert.True(File.Exists(dll), "CLI assembly not found: " + dll);
        return dll;
    }

    private static Process StartSleepingProcess()
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c \"ping -n 60 127.0.0.1 >nul\"")
            : new ProcessStartInfo("sh", "-c \"sleep 60\"");
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        return Process.Start(start)!;
    }

    private sealed class Host(string directory, string configPath, SqliteStateStore store,
        WebApplication app, HttpClient client, object? workspace) : IAsyncDisposable
    {
        internal string Directory { get; } = directory;
        internal string ConfigPath { get; } = configPath;
        internal SqliteStateStore Store { get; } = store;
        internal WebApplication App { get; } = app;
        internal HttpClient Client { get; } = client;
        internal object? Workspace { get; } = workspace;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
            TestDatabase.Release(Path.Combine(Directory, "state.db"));
            try { System.IO.Directory.Delete(Directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class LockHolder(Process process) : IAsyncDisposable
    {
        private bool _released;

        internal static async Task<LockHolder> StartAsync(string lockPath)
        {
            var directory = Path.GetDirectoryName(lockPath);
            if (!string.IsNullOrEmpty(directory)) System.IO.Directory.CreateDirectory(directory);
            var start = new ProcessStartInfo
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true, CreateNoWindow = true
            };
            start.Environment["LW_LOCK_PATH"] = lockPath;
            if (OperatingSystem.IsWindows())
            {
                start.FileName = "powershell.exe";
                start.ArgumentList.Add("-NoProfile");
                start.ArgumentList.Add("-NonInteractive");
                start.ArgumentList.Add("-Command");
                start.ArgumentList.Add("$ErrorActionPreference='Stop'; $s=[System.IO.File]::Open($env:LW_LOCK_PATH," +
                    "[System.IO.FileMode]::OpenOrCreate,[System.IO.FileAccess]::ReadWrite,[System.IO.FileShare]::None); " +
                    "[Console]::Out.WriteLine('LOCKED'); [Console]::Out.Flush(); [void][Console]::In.ReadLine(); $s.Dispose()");
            }
            else
            {
                start.FileName = "sh";
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add("flock -x \"$LW_LOCK_PATH\" sh -c 'echo LOCKED; read line'");
            }
            var process = Process.Start(start)!;
            try
            {
                var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
                if (line != "LOCKED")
                {
                    var error = process.HasExited ? await process.StandardError.ReadToEndAsync() : "";
                    throw new InvalidOperationException("lock holder failed: " + line + " " + error);
                }
                return new LockHolder(process);
            }
            catch
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                process.Dispose();
                throw;
            }
        }

        internal async Task ReleaseAsync()
        {
            if (_released) return;
            _released = true;
            try
            {
                await process.StandardInput.WriteLineAsync("release");
                await process.StandardInput.FlushAsync();
                process.StandardInput.Close();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                process.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (!_released)
            {
                _released = true;
                try
                {
                    process.StandardInput.WriteLine("release");
                    process.StandardInput.Close();
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException) { }
                finally
                {
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) { }
                    process.Dispose();
                }
            }
        }
    }
}
