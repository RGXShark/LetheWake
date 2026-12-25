using System.Diagnostics;
using System.Net.Sockets;
using LetheWake.Core.Planning;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Plugins;
using LetheWake.Core.Security;

namespace LetheWake.Host.Web;

public static partial class LetheWakeWebApp
{
    internal static bool IsLocalEditor(HttpContext http)
    {
        var request = http.Request;
        var host = request.Host.Host.Trim('[', ']');
        return http.Connection.RemoteIpAddress is { } peer && IPAddress.IsLoopback(peer) &&
            (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address))) &&
            !request.Headers.ContainsKey("Forwarded") && !request.Headers.ContainsKey("X-Forwarded-For") &&
            request.Headers["X-LetheWake-Editor"] == "1" &&
            (!request.Headers.TryGetValue("Origin", out var origin) ||
                string.Equals(origin.ToString(), $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase));
    }

    private static string ConnectionFailure(Exception error)
    {
        if (error.Message.StartsWith("missing_secret_env:", StringComparison.Ordinal)) return "missing_secret_env";
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            if (e is SocketException) return "network";
            if (e is TimeoutException or OperationCanceledException) return "connection_timeout";
            if (e is System.Data.Common.DbException)
            {
                if (Regex.IsMatch(e.Message, "ORA-01017|ORA-28000|access denied for user|authentication failed", RegexOptions.IgnoreCase)) return "auth";
                if (Regex.IsMatch(e.Message, "ORA-01031|permission denied|command denied", RegexOptions.IgnoreCase)) return "denied";
            }
        }
        return "connection_test_failed";
    }

    private static bool ValidDorisEndpoints(string? endpoints) =>
        !string.IsNullOrWhiteSpace(endpoints) && endpoints.Split(',').All(x =>
            Uri.TryCreate(x.Trim(), UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 &&
            uri.PathAndQuery == "/" && uri.Fragment.Length == 0);

    private static bool ValidCompressionDraft(DatabaseDraft draft) =>
        (draft.Compression is not { } compression || Enum.IsDefined(compression)) &&
        (draft.CompressionMode is not { } mode || Enum.IsDefined(mode));

    private static SourceConnectionDetails ReadSourceDetails(SourceConnectionConfig source)
    {
        if (source.Kind is not (SourceKind.Oracle or SourceKind.MySql)) return SourceConnectionDetails.Empty;
        try
        {
            var resolved = CredentialResolver.ResolveConnectionString(source);
            return SourceConnectionStringParser.Parse(source.Kind, resolved);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Missing credentials or unreadable stores must not make the list endpoint fail or echo input.
            return SourceConnectionDetails.Empty;
        }
    }

    private static async Task<bool> HasOpenWorkAsync(LetheWakeConfig cfg, IStateStore state, string name,
        bool target, CancellationToken ct)
    {
        if (state is not IRecoveryInventory inventory) return false;
        await state.InitializeAsync(ct);
        var open = await inventory.ListOpenWorkAsync(cfg.ProjectName, ct);
        if (open.Count == 0) return false;
        var linked = cfg.Tables.Where(t => target
                ? cfg.DocumentV2 is null || string.Equals(t.TargetName, name, StringComparison.OrdinalIgnoreCase)
                : string.Equals(t.SourceName, name, StringComparison.OrdinalIgnoreCase))
            .Select(t => t.PipelineId ?? t.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return open.Any(w => linked.Contains(w.PipelineId));
    }

    private static bool SavedAddressChanged(DatabaseDraft draft, SourceConnectionDetails existing)
    {
        if (!string.IsNullOrWhiteSpace(draft.Host) &&
            !string.Equals(draft.Host.Trim(), existing.Host, StringComparison.OrdinalIgnoreCase)) return true;
        if (draft.Port != 0 && draft.Port != existing.Port) return true;
        if (!string.IsNullOrWhiteSpace(draft.Database) &&
            !string.Equals(draft.Database.Trim(), existing.Database, StringComparison.Ordinal)) return true;
        if (!string.IsNullOrWhiteSpace(draft.Username) &&
            !string.Equals(draft.Username.Trim(), existing.Username, StringComparison.OrdinalIgnoreCase)) return true;
        if (draft.Sid is { } sid && sid != existing.Sid) return true;
        if (!string.IsNullOrEmpty(draft.Tls) &&
            !string.Equals(draft.Tls, existing.Tls, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrEmpty(draft.Charset) &&
            !string.Equals(draft.Charset, existing.Charset, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool TryReadExistingSourceRaw(SourceConnectionConfig source, out string raw)
    {
        raw = "";
        if (LocalCredentialStore.IsLocal(source.ConnectionStringEnv))
        {
            var stored = LocalCredentialStore.Read(source.ConnectionStringEnv!,
                LocalCredentialStore.SourceScope(source));
            if (string.IsNullOrWhiteSpace(stored)) return false;
            raw = stored;
            return true;
        }

        if (string.IsNullOrWhiteSpace(source.ConnectionStringEnv) && !string.IsNullOrEmpty(source.ConnectionString))
        {
            raw = source.ConnectionString;
            return true;
        }

        return false;
    }

    private static string UpdateSourceConnectionString(ISourceAdapter adapter, string existingConnectionString,
        DatabaseDraft draft, string password, out string? error)
    {
        error = null;
        if (adapter is not ISourceConnectionUpdater updater)
        {
            error = "plugin_capability_unsupported";
            return "";
        }

        try
        {
            return updater.UpdateConnectionString(existingConnectionString,
                string.IsNullOrWhiteSpace(draft.Host) ? null : draft.Host.Trim(),
                draft.Port is > 0 ? draft.Port : null,
                string.IsNullOrWhiteSpace(draft.Database) ? null : draft.Database.Trim(),
                string.IsNullOrWhiteSpace(draft.Username) ? null : draft.Username.Trim(),
                password,
                draft.Sid,
                string.IsNullOrEmpty(draft.Tls) ? null : draft.Tls,
                string.IsNullOrEmpty(draft.Charset) ? null : draft.Charset);
        }
        catch (InvalidOperationException ex) when (ex.Message == "connection_descriptor_unsupported")
        {
            error = "connection_descriptor_unsupported";
            return "";
        }
        catch (ArgumentException)
        {
            error = "connection_invalid";
            return "";
        }
    }

    private static bool IsOnlineRotationSafe(DatabaseDraft draft, bool target, SourceConnectionConfig? oldSource,
        DorisSinkConfig doris)
    {
        if (draft.Create || string.IsNullOrEmpty(draft.Password)) return false;
        if (target)
        {
            if (!LocalCredentialStore.IsLocal(doris.PasswordEnv)) return false;
            var stored = LocalCredentialStore.Read(doris.PasswordEnv!, LocalCredentialStore.Scope(doris));
            if (string.IsNullOrWhiteSpace(stored)) return false;
            if (draft.InstanceId is not null &&
                !string.Equals(draft.InstanceId, doris.ClusterId, StringComparison.Ordinal)) return false;
            if (!string.IsNullOrWhiteSpace(draft.Host) &&
                !string.Equals(draft.Host.Trim(), doris.QueryHost, StringComparison.OrdinalIgnoreCase)) return false;
            if (draft.Port != 0 && draft.Port != doris.QueryPort) return false;
            if (!string.IsNullOrWhiteSpace(draft.Database) &&
                !string.Equals(draft.Database.Trim(), doris.Database, StringComparison.Ordinal)) return false;
            if (!string.IsNullOrWhiteSpace(draft.Username) &&
                !string.Equals(draft.Username.Trim(), doris.Username, StringComparison.Ordinal)) return false;
            if (!string.IsNullOrWhiteSpace(draft.Fe) &&
                !string.Equals(draft.Fe.Trim(), doris.FeHttpEndpoints, StringComparison.Ordinal)) return false;
            if (draft.Be is not null &&
                !string.Equals(draft.Be.Trim(), doris.BeHttpEndpoints, StringComparison.Ordinal)) return false;
            if (draft.Direct is { } direct && direct != doris.DirectToBe) return false;
            return true;
        }

        if (oldSource is null || !LocalCredentialStore.IsLocal(oldSource.ConnectionStringEnv) ||
            !TryReadExistingSourceRaw(oldSource, out var raw)) return false;
        var existing = SourceConnectionStringParser.Parse(oldSource.Kind, raw);
        if (string.IsNullOrWhiteSpace(existing.Host)) return false;
        if (draft.InstanceId is not null &&
            !string.Equals(draft.InstanceId, oldSource.InstanceId, StringComparison.Ordinal)) return false;
        if (!string.IsNullOrWhiteSpace(draft.Host) &&
            !string.Equals(draft.Host.Trim(), existing.Host, StringComparison.OrdinalIgnoreCase)) return false;
        if (draft.Port != 0 && draft.Port != existing.Port) return false;
        if (!string.IsNullOrWhiteSpace(draft.Database) &&
            !string.Equals(draft.Database.Trim(), existing.Database, StringComparison.Ordinal)) return false;
        if (!string.IsNullOrWhiteSpace(draft.Username) &&
            !string.Equals(draft.Username.Trim(), existing.Username, StringComparison.OrdinalIgnoreCase)) return false;
        if (draft.Sid is { } sid && sid != existing.Sid) return false;
        return true;
    }

    private static async Task<IResult> SaveExistingSavedAsync(ConfigDocumentStore store, IConnectorRegistry registry,
        LetheWakeConfig cfg, DatabaseDraft draft, bool target, ISourceAdapter? adapter,
        SourceConnectionConfig? oldSource, string owner, string? oldRef, CancellationToken ct,
        DaemonOperationGuard? heldGuard = null, bool bypassGuard = false)
    {
        if (draft.Timeout is < 1 or > 3600 || draft.Fetch is < 1 or > 1073741824)
            return Conflict("connection_invalid");

        if (target)
        {
            var d = cfg.Doris;
            bool localRef = LocalCredentialStore.IsLocal(d.PasswordEnv);
            bool inline = string.IsNullOrWhiteSpace(d.PasswordEnv) && !string.IsNullOrEmpty(d.Password);
            string password;
            if (localRef)
            {
                var stored = LocalCredentialStore.Read(d.PasswordEnv!, LocalCredentialStore.Scope(d));
                if (string.IsNullOrWhiteSpace(stored)) return Conflict("missing_secret_env");
                password = stored;
            }
            else if (inline)
            {
                password = d.Password;
            }
            else if (!string.IsNullOrWhiteSpace(d.PasswordEnv))
            {
                var resolved = LocalCredentialStore.Read(d.PasswordEnv!, LocalCredentialStore.Scope(d));
                if (string.IsNullOrWhiteSpace(resolved)) return Conflict("missing_secret_env");
                password = resolved;
            }
            else
            {
                return Conflict("credential_required");
            }

            var host = string.IsNullOrWhiteSpace(draft.Host) ? d.QueryHost : draft.Host.Trim();
            var port = draft.Port == 0 ? d.QueryPort : draft.Port;
            var database = string.IsNullOrWhiteSpace(draft.Database) ? d.Database : draft.Database.Trim();
            var username = string.IsNullOrWhiteSpace(draft.Username) ? d.Username : draft.Username.Trim();
            var fe = string.IsNullOrWhiteSpace(draft.Fe) ? d.FeHttpEndpoints : draft.Fe.Trim();
            if (!string.IsNullOrEmpty(d.UsernameEnv) && !string.Equals(username, d.Username, StringComparison.Ordinal))
                return Conflict("username_env_managed");
            if (Uri.CheckHostName(host) is not (UriHostNameType.Dns or UriHostNameType.IPv4) ||
                port is < 1 or > 65535 || string.IsNullOrWhiteSpace(database) ||
                string.IsNullOrWhiteSpace(username) || !ValidDorisEndpoints(fe))
                return Conflict("connection_invalid");
            var direct = draft.Direct ?? d.DirectToBe;
            var be = draft.Be ?? d.BeHttpEndpoints;
            if ((direct && string.IsNullOrWhiteSpace(be)) ||
                (!string.IsNullOrWhiteSpace(be) && !ValidDorisEndpoints(be)))
                return Conflict("connection_invalid");

            var updated = d with
            {
                QueryHost = host,
                QueryPort = port,
                FeHttpEndpoints = fe,
                Database = database,
                Username = username,
                ClusterId = draft.InstanceId ?? d.ClusterId,
                HttpTimeoutSeconds = draft.Timeout ?? d.HttpTimeoutSeconds,
                DirectToBe = direct,
                BeHttpEndpoints = be,
                ReadStreamLoadHistory = draft.History ?? d.ReadStreamLoadHistory,
                Compression = draft.Compression ?? d.Compression,
                // Existing connections keep their configured mode when a caller only changes
                // non-compression fields. "Auto" is a selection mode, never a CompressionKind.
                CompressionMode = draft.CompressionMode ?? d.CompressionMode,
                CredentialOwner = owner
            };
            string? staged = null;
            try
            {
                if (localRef)
                {
                    staged = LocalCredentialStore.Save(LocalCredentialStore.Destination(updated), password, owner);
                    updated = updated with { Password = "", PasswordEnv = staged };
                    await store.SaveDatabaseAsync(draft, null, updated, registry, ct, heldGuard, bypassGuard);
                    staged = null;
                    if (oldRef != null && oldRef != updated.PasswordEnv)
                        LocalCredentialStore.Retire(oldRef, owner);
                }
                else if (inline)
                {
                    updated = updated with { Password = password, PasswordEnv = null };
                    await store.SaveDatabaseAsync(draft, null, updated, registry, ct, heldGuard, bypassGuard);
                }
                else
                {
                    // The password stays in the external environment variable; only metadata changes are stored.
                    updated = updated with { Password = "", PasswordEnv = d.PasswordEnv };
                    await store.SaveDatabaseAsync(draft, null, updated, registry, ct, heldGuard, bypassGuard);
                }
                return Results.Ok(new { ok = true });
            }
            finally
            {
                if (staged is not null) LocalCredentialStore.Discard(staged);
            }
        }

        if (oldSource is null || adapter is null) return Conflict("connection_identity_invalid");
        var source = oldSource;
        bool sourceLocal = LocalCredentialStore.IsLocal(source.ConnectionStringEnv);
        bool sourceInline = string.IsNullOrWhiteSpace(source.ConnectionStringEnv) &&
            !string.IsNullOrEmpty(source.ConnectionString);
        string? sourceStaged = null;
        try
        {
            if (sourceLocal || sourceInline)
            {
                string existingConnectionString;
                if (sourceLocal)
                {
                    var stored = LocalCredentialStore.Read(source.ConnectionStringEnv!,
                        LocalCredentialStore.SourceScope(source));
                    if (string.IsNullOrWhiteSpace(stored)) return Conflict("missing_secret_env");
                    existingConnectionString = stored;
                }
                else
                {
                    existingConnectionString = source.ConnectionString;
                }

                var existing = SourceConnectionStringParser.Parse(source.Kind, existingConnectionString);
                if (string.IsNullOrWhiteSpace(existing.Password)) return Conflict("credential_required");
                var host = string.IsNullOrWhiteSpace(draft.Host) ? existing.Host ?? "" : draft.Host.Trim();
                var port = draft.Port == 0 ? existing.Port ?? 0 : draft.Port;
                var database = string.IsNullOrWhiteSpace(draft.Database) ? existing.Database ?? "" : draft.Database.Trim();
                var username = string.IsNullOrWhiteSpace(draft.Username)
                    ? existing.Username ?? "" : draft.Username.Trim();
                if (Uri.CheckHostName(host) is not (UriHostNameType.Dns or UriHostNameType.IPv4) ||
                    port is < 1 or > 65535 || string.IsNullOrWhiteSpace(username) ||
                    string.IsNullOrWhiteSpace(database) ||
                    (source.Kind == SourceKind.Oracle && !Regex.IsMatch(database, @"^[a-zA-Z0-9_.$#-]+$")))
                    return Conflict("connection_invalid");
                bool addressChanged = SavedAddressChanged(draft, existing);
                string connectionString;
                if (!addressChanged)
                {
                    connectionString = existingConnectionString;
                }
                else
                {
                    connectionString = UpdateSourceConnectionString(adapter, existingConnectionString, draft,
                        existing.Password!, out var updateError);
                    if (updateError is not null) return Conflict(updateError);
                }
                var updated = source with
                {
                    ConnectionString = sourceInline ? connectionString : "",
                    ConnectionStringEnv = source.ConnectionStringEnv,
                    CredentialOwner = owner,
                    InstanceId = draft.InstanceId ?? source.InstanceId,
                    CommandTimeoutSeconds = draft.Timeout ?? source.CommandTimeoutSeconds,
                    FetchSizeBytes = draft.Fetch ?? source.FetchSizeBytes
                };
                if (sourceLocal && addressChanged)
                {
                    sourceStaged = LocalCredentialStore.Save(updated.Kind.ToString(), connectionString, owner);
                    updated = updated with { ConnectionStringEnv = sourceStaged, ConnectionString = "" };
                    await store.SaveDatabaseAsync(draft, updated, cfg.Doris, registry, ct, heldGuard, bypassGuard);
                    sourceStaged = null;
                    if (oldRef != null && oldRef != updated.ConnectionStringEnv)
                        LocalCredentialStore.Retire(oldRef, owner);
                }
                else
                {
                    await store.SaveDatabaseAsync(draft, updated, cfg.Doris, registry, ct, heldGuard, bypassGuard);
                }
                return Results.Ok(new { ok = true });
            }

            if (!string.IsNullOrWhiteSpace(source.ConnectionStringEnv))
            {
                // Environment-managed connection string: metadata may change, but address fields cannot be rewritten.
                var resolved = LocalCredentialStore.Read(source.ConnectionStringEnv!,
                    LocalCredentialStore.SourceScope(source));
                if (string.IsNullOrWhiteSpace(resolved)) return Conflict("missing_secret_env");
                var existing = SourceConnectionStringParser.Parse(source.Kind, resolved);
                if (string.IsNullOrWhiteSpace(existing.Password)) return Conflict("credential_required");
                if (SavedAddressChanged(draft, existing)) return Conflict("credential_required");
                var updated = source with
                {
                    CredentialOwner = owner,
                    InstanceId = draft.InstanceId ?? source.InstanceId,
                    CommandTimeoutSeconds = draft.Timeout ?? source.CommandTimeoutSeconds,
                    FetchSizeBytes = draft.Fetch ?? source.FetchSizeBytes
                };
                await store.SaveDatabaseAsync(draft, updated, cfg.Doris, registry, ct, heldGuard, bypassGuard);
                return Results.Ok(new { ok = true });
            }

            return Conflict("credential_required");
        }
        finally
        {
            if (sourceStaged is not null) LocalCredentialStore.Discard(sourceStaged);
        }
    }

    private static async Task<IResult> TestExistingSavedAsync(LetheWakeConfig cfg, DatabaseDraft draft, bool target,
        ISourceAdapter? adapter, IDorisSink? sink, SourceConnectionConfig? oldSource, CancellationToken ct)
    {
        if (draft.Timeout is < 1 or > 3600 || draft.Fetch is < 1 or > 1073741824)
            return Conflict("connection_invalid");
        var timer = Stopwatch.StartNew();
        SourceConnectionConfig? testSource = null;
        DorisSinkConfig? testDoris = null;
        if (target)
        {
            var d = cfg.Doris;
            bool localRef = LocalCredentialStore.IsLocal(d.PasswordEnv);
            bool inline = string.IsNullOrWhiteSpace(d.PasswordEnv) && !string.IsNullOrEmpty(d.Password);
            string password;
            if (localRef)
            {
                var stored = LocalCredentialStore.Read(d.PasswordEnv!, LocalCredentialStore.Scope(d));
                if (string.IsNullOrWhiteSpace(stored)) return Conflict("missing_secret_env");
                password = stored;
            }
            else if (inline)
            {
                password = d.Password;
            }
            else if (!string.IsNullOrWhiteSpace(d.PasswordEnv))
            {
                var resolved = LocalCredentialStore.Read(d.PasswordEnv!, LocalCredentialStore.Scope(d));
                if (string.IsNullOrWhiteSpace(resolved)) return Conflict("missing_secret_env");
                password = resolved;
            }
            else
            {
                return Conflict("credential_required");
            }

            var host = string.IsNullOrWhiteSpace(draft.Host) ? d.QueryHost : draft.Host.Trim();
            var port = draft.Port == 0 ? d.QueryPort : draft.Port;
            var database = string.IsNullOrWhiteSpace(draft.Database) ? d.Database : draft.Database.Trim();
            var username = string.IsNullOrWhiteSpace(draft.Username) ? d.Username : draft.Username.Trim();
            var fe = string.IsNullOrWhiteSpace(draft.Fe) ? d.FeHttpEndpoints : draft.Fe.Trim();
            if (!string.IsNullOrEmpty(d.UsernameEnv) && !string.Equals(username, d.Username, StringComparison.Ordinal))
                return Conflict("username_env_managed");
            if (Uri.CheckHostName(host) is not (UriHostNameType.Dns or UriHostNameType.IPv4) ||
                port is < 1 or > 65535 || string.IsNullOrWhiteSpace(database) ||
                string.IsNullOrWhiteSpace(username) || !ValidDorisEndpoints(fe))
                return Conflict("connection_invalid");
            var direct = draft.Direct ?? d.DirectToBe;
            var be = draft.Be ?? d.BeHttpEndpoints;
            if ((direct && string.IsNullOrWhiteSpace(be)) ||
                (!string.IsNullOrWhiteSpace(be) && !ValidDorisEndpoints(be)))
                return Conflict("connection_invalid");
            testDoris = d with
            {
                QueryHost = host, QueryPort = port, Database = database, Username = username, FeHttpEndpoints = fe,
                DirectToBe = direct, BeHttpEndpoints = be, Password = password, PasswordEnv = null, CredentialOwner = null,
                Compression = draft.Compression ?? d.Compression,
                CompressionMode = draft.CompressionMode ?? d.CompressionMode
            };
        }
        else
        {
            if (oldSource is null || adapter is null) return Conflict("connection_identity_invalid");
            var source = oldSource;
            bool sourceLocal = LocalCredentialStore.IsLocal(source.ConnectionStringEnv);
            bool sourceInline = string.IsNullOrWhiteSpace(source.ConnectionStringEnv) &&
                !string.IsNullOrEmpty(source.ConnectionString);
            string existingConnectionString;
            if (sourceLocal || !sourceInline && !string.IsNullOrWhiteSpace(source.ConnectionStringEnv))
            {
                var stored = LocalCredentialStore.Read(source.ConnectionStringEnv!, LocalCredentialStore.SourceScope(source));
                if (string.IsNullOrWhiteSpace(stored)) return Conflict("missing_secret_env");
                existingConnectionString = stored;
            }
            else if (sourceInline)
            {
                existingConnectionString = source.ConnectionString;
            }
            else
            {
                return Conflict("credential_required");
            }

            var existing = SourceConnectionStringParser.Parse(source.Kind, existingConnectionString);
            if (string.IsNullOrWhiteSpace(existing.Password)) return Conflict("credential_required");
            var host = string.IsNullOrWhiteSpace(draft.Host) ? existing.Host ?? "" : draft.Host.Trim();
            var port = draft.Port == 0 ? existing.Port ?? 0 : draft.Port;
            var database = string.IsNullOrWhiteSpace(draft.Database) ? existing.Database ?? "" : draft.Database.Trim();
            var username = string.IsNullOrWhiteSpace(draft.Username) ? existing.Username ?? "" : draft.Username.Trim();
            if (Uri.CheckHostName(host) is not (UriHostNameType.Dns or UriHostNameType.IPv4) ||
                port is < 1 or > 65535 || string.IsNullOrWhiteSpace(username) ||
                string.IsNullOrWhiteSpace(database) ||
                (source.Kind == SourceKind.Oracle && !Regex.IsMatch(database, @"^[a-zA-Z0-9_.$#-]+$")))
                return Conflict("connection_invalid");
            string connectionString;
            if (!SavedAddressChanged(draft, existing))
            {
                connectionString = existingConnectionString;
            }
            else
            {
                connectionString = UpdateSourceConnectionString(adapter, existingConnectionString, draft,
                    existing.Password!, out var updateError);
                if (updateError is not null) return Conflict(updateError);
            }
            testSource = source with
            {
                ConnectionString = connectionString, ConnectionStringEnv = null, CredentialOwner = null,
                CommandTimeoutSeconds = draft.Timeout ?? source.CommandTimeoutSeconds,
                FetchSizeBytes = draft.Fetch ?? source.FetchSizeBytes
            };
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            if (testDoris is not null) await sink!.TestConnectionAsync(testDoris, timeout.Token);
            else await adapter!.TestConnectionAsync(testSource!, timeout.Token);
            return Results.Ok(new { ok = true, elapsedMs = timer.ElapsedMilliseconds });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Conflict("connection_timeout");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Conflict(ConnectionFailure(ex));
        }
    }

    private static void MapDatabaseEditor(IEndpointRouteBuilder routes, ConfigDocumentStore store, IStateStore state,
        IConnectorRegistry registry, IReadOnlyList<ISourceAdapter> adapters, IDorisSink? sink,
        WebTaskManager taskManager, bool enabled)
    {
        var group = routes.MapGroup("/api/database-connections").AddEndpointFilter(async (context, next) =>
        {
            if (!IsLocalEditor(context.HttpContext))
                return Results.Json(new { error = "local_editor_only" }, statusCode: 403);
            if (!enabled)
                return Results.Json(new { error = "editing_disabled" }, statusCode: 403);
            if (!store.IsWritable)
                return Results.Json(new { error = "local_editor_only" }, statusCode: 403);
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var code = ex is UnauthorizedAccessException ? "credential_store_permissions" : SafeCode(ex);
                return Results.Json(new { error = code }, statusCode: ex is InvalidOperationException ? 409 : 400);
            }
        });
        group.MapGet("", async (CancellationToken ct) =>
        {
            var snapshot = store.Snapshot;
            var cfg = snapshot.Config;
            var items = new List<object>();
            await state.InitializeAsync(ct);
            var open = state is IRecoveryInventory history
                ? await history.ListOpenWorkAsync(cfg.ProjectName, ct) : [];
            object Links(string? source)
            {
                var tables = cfg.Tables.Where(t => source is null ? t.TargetName is null ||
                    cfg.Connections.GetValueOrDefault(t.TargetName)?.ProviderId == BuiltInIds.Doris :
                    t.SourceName.Equals(source, StringComparison.OrdinalIgnoreCase)).ToList();
                return new
                {
                    pipelines = tables.Select(t => t.Name).ToArray(),
                    views = cfg.WideTables.Where(w => source is null ||
                        w.UpstreamTables.Any(name => tables.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))).Select(w => w.Name).ToArray(),
                    pending = open.Count(p => tables.Any(t => (t.PipelineId ?? t.Name) == p.PipelineId))
                };
            }
            object Binding(string? name, string scope)
            {
                bool local = LocalCredentialStore.IsLocal(name);
                return new { mode = local ? "local" : "env", env = local ? null : name,
                    configured = !string.IsNullOrEmpty(name) && !string.IsNullOrWhiteSpace(LocalCredentialStore.Read(name, scope)) };
            }
            foreach (var (name, source) in cfg.Sources)
            {
                var details = ReadSourceDetails(source);
                items.Add(new { name, kind = source.Kind.ToString(), source.InstanceId, timeout = source.CommandTimeoutSeconds,
                    fetch = source.FetchSizeBytes, host = details.Host, port = details.Port, database = details.Database,
                    serviceName = details.ServiceName, sid = details.Sid, username = details.Username,
                    tls = details.Tls, charset = details.Charset,
                    links = Links(name), binding = Binding(source.ConnectionStringEnv, LocalCredentialStore.SourceScope(source)),
                    inline = !string.IsNullOrEmpty(source.ConnectionString) && string.IsNullOrEmpty(source.ConnectionStringEnv) });
            }
            if (HasDoris(cfg) && sink is not null)
            {
                var d = cfg.Doris;
                items.Add(new { name = cfg.Connections.Values.FirstOrDefault(c => c.ProviderId == BuiltInIds.Doris)?.Name ?? "Doris",
                    kind = "Doris", d.QueryHost, d.QueryPort, d.Database, d.FeHttpEndpoints, links = Links(null),
                    instanceId = d.ClusterId, timeout = d.HttpTimeoutSeconds, be = d.BeHttpEndpoints, direct = d.DirectToBe,
                    history = d.ReadStreamLoadHistory, compression = d.Compression.ToString(),
                    compressionMode = d.CompressionMode?.ToString(),
                    username = string.IsNullOrEmpty(d.UsernameEnv) ? d.Username : null, d.UsernameEnv,
                    binding = Binding(d.PasswordEnv, LocalCredentialStore.Scope(d)),
                    inline = !string.IsNullOrEmpty(d.Password) && string.IsNullOrEmpty(d.PasswordEnv) });
            }
            return Results.Ok(new { items, version = snapshot.Version, registry.CatalogVersion, storage = LocalCredentialStore.Available(),
                kinds = adapters.Select(a => a.Kind.ToString()).Concat(sink is null ? [] : new[] { "Doris" }) });
        });

        group.MapGet("/tables", async (string role, string name, string? schema, CancellationToken ct) =>
        {
            var cfg = store.Current;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            if (role == "source" && cfg.Sources.TryGetValue(name, out var source) &&
                adapters.FirstOrDefault(x => x.Kind == source.Kind) is ITableCatalog<SourceConnectionConfig> input)
                return Results.Ok(await input.ListTablesAsync(source, schema, limit.Token));
            if (role == "sink" && HasDoris(cfg) && sink is ITableCatalog<DorisSinkConfig> output &&
                (cfg.DocumentV2 is null || cfg.Connections.Values.Any(x => x.Name == name && x.ProviderId == BuiltInIds.Doris)))
                return Results.Ok(await output.ListTablesAsync(cfg.Doris, null, limit.Token));
            return Conflict("plugin_capability_unsupported");
        });
        group.MapPost("/{operation}", async (string operation, DatabaseDraft draft, CancellationToken ct) =>
        {
            if (operation is not ("save" or "test" or "remove" or "clear" or "cleanup")) return Results.NotFound();
            var snapshot = store.Snapshot;
            if (draft.Version != snapshot.Version || draft.CatalogVersion != registry.CatalogVersion)
                return Conflict("config_version_conflict");
            if (registry is ICatalogStatus { RestartRequired: true }) return Conflict("plugin_restart_required");
            var cfg = snapshot.Config;
            if (operation == "cleanup")
            {
                var users = cfg.Sources.Keys.Select(x => LocalCredentialStore.Owner(cfg.ProjectName, "source", x))
                    .Append(LocalCredentialStore.Owner(cfg.ProjectName, "sink",
                        cfg.Connections.Values.FirstOrDefault(x => x.ProviderId == BuiltInIds.Doris)?.Name ?? "Doris"));
                var active = cfg.Sources.Values.Select(x => x.ConnectionStringEnv).Append(cfg.Doris.PasswordEnv);
                return Results.Ok(new { count = LocalCredentialStore.Collect(users, active) });
            }
            if ((draft.Create && !Regex.IsMatch(draft.Name, @"^[a-zA-Z0-9_.-]{1,100}$")) ||
                draft.Mode is not ("local" or "env" or "saved")) return Conflict("connection_invalid");
            bool saved = draft.Mode == "saved";
            if (saved && draft.Create) return Conflict("connection_invalid");
            var local = draft.Mode == "local";
            if (!local && !saved && (!Regex.IsMatch(draft.Env, @"^[a-zA-Z_][a-zA-Z0-9_]{0,127}$") || LocalCredentialStore.IsLocal(draft.Env)))
                return Conflict("env_name_invalid");
            var target = draft.Kind == "Doris";
            var adapter = adapters.FirstOrDefault(a => a.Kind.ToString() == draft.Kind);
            if (target ? sink is null : adapter is null) return Conflict("plugin_missing");
            if (target && !ValidCompressionDraft(draft)) return Conflict("connection_invalid");
            var oldSource = cfg.Sources.GetValueOrDefault(draft.Name);
            var targetName = cfg.Connections.Values.FirstOrDefault(c => c.ProviderId == BuiltInIds.Doris)?.Name ?? "Doris";
            // V1 has one structural Doris slot that always exists. Treat its empty default as
            // not-yet-created so the first explicit create can default to Auto without ever
            // overwriting an already configured legacy target.
            bool exists = target
                ? cfg.DocumentV2 is not null ? HasDoris(cfg) : !string.IsNullOrWhiteSpace(cfg.Doris.Database)
                : oldSource is not null;
            if (draft.Create == exists || (target && exists && draft.Name != targetName) ||
                (!target && oldSource is not null && oldSource.Kind != adapter!.Kind))
                return Conflict("connection_identity_invalid");

            DaemonOperationGuard? daemonGuard = null;
            if (operation is "save" or "remove" or "clear")
            {
                bool onlineSafe = operation == "save" && local && exists &&
                    IsOnlineRotationSafe(draft, target, oldSource, cfg.Doris);
                if (onlineSafe)
                {
                    if (taskManager.ListRecent(100).Any(x => x.Status == "Running"))
                        return Conflict("target_busy");
                }
                else
                {
                    daemonGuard = DaemonOperationGuard.Acquire(store, taskManager, cfg);
                }
            }
            using var daemonScope = daemonGuard;

            var old = target ? cfg.Doris.PasswordEnv : oldSource?.ConnectionStringEnv;
            var owner = LocalCredentialStore.Owner(cfg.ProjectName, target ? "sink" : "source", draft.Name);
            if (operation is "remove" or "clear")
            {
                if (!exists || draft.Create) return Conflict("connection_identity_invalid");
                if (await HasOpenWorkAsync(cfg, state, draft.Name, target, ct))
                    return Conflict("connection_in_use");
                if (operation == "remove")
                {
                    if ((target && cfg.DocumentV2 is null) || (target && cfg.WideTables.Count != 0) ||
                        cfg.Tables.Any(t => string.Equals(target ? t.TargetName : t.SourceName, draft.Name, StringComparison.OrdinalIgnoreCase)))
                        return Conflict("pipeline_connection_invalid");
                    await store.RemoveDatabaseAsync(draft, registry, ct, daemonGuard, bypassGuard: true);
                }
                else
                {
                    if (!LocalCredentialStore.IsLocal(old)) return Conflict("connection_invalid");
                    var empty = "LETHEWAKE_UNBOUND_" + Guid.NewGuid().ToString("N");
                    await store.SaveDatabaseAsync(draft, target ? null : oldSource! with { ConnectionStringEnv = empty },
                        target ? cfg.Doris with { PasswordEnv = empty } : cfg.Doris, registry, ct, daemonGuard, bypassGuard: true);
                }
                if (old != null) LocalCredentialStore.Retire(old, owner);
                return Results.Ok(new { ok = true });
            }

            if (saved && operation == "save")
                return await SaveExistingSavedAsync(store, registry, cfg, draft, target, adapter, oldSource, owner, old, ct,
                    daemonGuard, bypassGuard: true);
            if (saved && operation == "test")
                return await TestExistingSavedAsync(cfg, draft, target, adapter, sink, oldSource, ct);

            var timer = Stopwatch.StartNew();
            string? staged = null;
            try
            {
                var d = cfg.Doris;
                var src = oldSource ?? new SourceConnectionConfig();
                if (draft.Timeout is < 1 or > 3600 || draft.Fetch is < 1 or > 1073741824) return Conflict("connection_invalid");
                if (!saved && target)
                {
                    if (string.IsNullOrWhiteSpace(draft.Database) || string.IsNullOrWhiteSpace(draft.Username) ||
                        draft.Port is < 1 or > 65535 || !draft.HostValid() ||
                        !ValidDorisEndpoints(draft.Fe)) return Conflict("connection_invalid");
                    if (!string.IsNullOrEmpty(d.UsernameEnv)) return Conflict("username_env_managed");
                    d = d with { QueryHost = draft.Host, QueryPort = draft.Port, FeHttpEndpoints = draft.Fe,
                        Database = draft.Database, Username = draft.Username, Password = "", PasswordEnv = draft.Env,
                        CredentialOwner = owner, ClusterId = draft.InstanceId ?? d.ClusterId,
                        HttpTimeoutSeconds = draft.Timeout ?? d.HttpTimeoutSeconds, DirectToBe = draft.Direct ?? d.DirectToBe,
                        BeHttpEndpoints = draft.Be ?? d.BeHttpEndpoints, ReadStreamLoadHistory = draft.History ?? d.ReadStreamLoadHistory,
                        Compression = draft.Compression ?? d.Compression,
                        // A genuinely new connection defaults to run-level Auto negotiation. Editing
                        // an existing connection (including legacy mode == null) preserves its mode.
                        CompressionMode = draft.CompressionMode ?? (draft.Create ? CompressionSelectionMode.Auto : d.CompressionMode) };
                    if ((d.DirectToBe && string.IsNullOrWhiteSpace(d.BeHttpEndpoints)) ||
                        (!string.IsNullOrWhiteSpace(d.BeHttpEndpoints) && !ValidDorisEndpoints(d.BeHttpEndpoints)))
                        return Conflict("connection_invalid");
                }
                else if (!saved) src = src with { Kind = adapter!.Kind, ConnectionString = "", ConnectionStringEnv = draft.Env,
                    CredentialOwner = owner, InstanceId = draft.InstanceId ?? src.InstanceId,
                    CommandTimeoutSeconds = draft.Timeout ?? src.CommandTimeoutSeconds, FetchSizeBytes = draft.Fetch ?? src.FetchSizeBytes };

                if (local)
                {
                    if (string.IsNullOrEmpty(draft.Password)) return Conflict("credential_required");
                    string secret;
                    if (target)
                    {
                        secret = draft.Password;
                    }
                    else if (oldSource is not null && TryReadExistingSourceRaw(oldSource, out var existingRaw) &&
                        adapter is ISourceConnectionUpdater)
                    {
                        if (!draft.HostValid() || draft.Port is < 1 or > 65535 ||
                            string.IsNullOrWhiteSpace(draft.Username) || string.IsNullOrWhiteSpace(draft.Database) ||
                            (oldSource.Kind == SourceKind.Oracle &&
                             !Regex.IsMatch(draft.Database, @"^[a-zA-Z0-9_.$#-]+$")))
                            return Conflict("connection_invalid");
                        secret = UpdateSourceConnectionString(adapter!, existingRaw, draft, draft.Password, out var updateError);
                        if (updateError is not null) return Conflict(updateError);
                    }
                    else
                    {
                        secret = draft.ConnectionString(adapter!);
                    }
                    if (operation == "save")
                    {
                        staged = LocalCredentialStore.Save(target ? LocalCredentialStore.Destination(d) : src.Kind.ToString(), secret, owner);
                        if (target) d = d with { PasswordEnv = staged };
                        else src = src with { ConnectionStringEnv = staged };
                    }
                    else if (target) d = d with { PasswordEnv = null, Password = secret };
                    else src = src with { ConnectionStringEnv = null, ConnectionString = secret };
                }

                if (operation == "test")
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    try
                    {
                        if (target) await sink!.TestConnectionAsync(d, timeout.Token);
                        else await adapter!.TestConnectionAsync(src, timeout.Token);
                        return Results.Ok(new { ok = true, elapsedMs = timer.ElapsedMilliseconds });
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Conflict("connection_timeout"); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        return Conflict(ConnectionFailure(ex));
                    }
                }
                await store.SaveDatabaseAsync(draft, target ? null : src, d, registry, ct, daemonGuard, bypassGuard: true);
                staged = null;
                if (old != null && old != (target ? d.PasswordEnv : src.ConnectionStringEnv))
                    LocalCredentialStore.Retire(old, owner);
                return Results.Ok(new { ok = true });
            }
            finally
            {
                if (staged is not null) LocalCredentialStore.Discard(staged);
            }
        });
    }
}

internal sealed class DatabaseDraft
{
    public string Version { get; init; } = "";
    public string CatalogVersion { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Create { get; init; }
    public string Mode { get; init; } = "";
    public string Host { get; init; } = "";
    public int Port { get; init; }
    public string Database { get; init; } = "";
    public string Username { get; init; } = "";
    public string Password { get; init; } = "";
    public string Env { get; init; } = "";
    public string Fe { get; init; } = "";
    public bool? Sid { get; init; }
    public int? Fetch { get; init; }
    public int? Timeout { get; init; }
    public string? InstanceId { get; init; }
    public string? Tls { get; init; }
    public string? Charset { get; init; }
    public string? Be { get; init; }
    public bool? Direct { get; init; }
    public bool? History { get; init; }
    public CompressionKind? Compression { get; init; }
    public CompressionSelectionMode? CompressionMode { get; init; }

    public bool HostValid() => Uri.CheckHostName(Host) is UriHostNameType.Dns or UriHostNameType.IPv4;

    public string ConnectionString(ISourceAdapter adapter)
    {
        if (!HostValid() || Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(Username) ||
            string.IsNullOrWhiteSpace(Database)) throw new ArgumentException("connection_invalid");
        if (Kind == "Oracle" && !Regex.IsMatch(Database, @"^[a-zA-Z0-9_.$#-]+$")) throw new ArgumentException("connection_invalid");
        if (adapter is not ISourceConnectionBuilder builder) throw new ArgumentException("plugin_capability_unsupported");
        return builder.BuildConnectionString(Host, Port, Database, Username, Password, Sid ?? false, Tls, Charset);
    }
}

public sealed partial class ConfigDocumentStore
{
    internal Task<string> RemoveDatabaseAsync(DatabaseDraft draft, IConnectorRegistry registry, CancellationToken ct,
        DaemonOperationGuard? heldGuard = null, bool bypassGuard = false) =>
        WriteAsync(current =>
        {
            if (current.DocumentV2 is not null) return PrepareV2(current, "connections", draft.Name, null, registry);
            var sources = new Dictionary<string, SourceConnectionConfig>(current.Sources, StringComparer.OrdinalIgnoreCase);
            if (!sources.Remove(draft.Name)) throw new InvalidOperationException("connection_identity_invalid");
            return (current with { Sources = sources }, draft.Name);
        }, ct, draft.Version, heldGuard, bypassGuard);

    internal Task<string> SaveDatabaseAsync(DatabaseDraft draft, SourceConnectionConfig? source, DorisSinkConfig doris,
        IConnectorRegistry registry, CancellationToken ct, DaemonOperationGuard? heldGuard = null, bool bypassGuard = false) =>
        WriteAsync(current =>
        {
            if (source is null && draft.Create && doris.CompressionMode is null)
            {
                // Store-level guarantee for genuinely new Doris connections even when a caller
                // does not go through the HTTP draft defaults.
                doris = doris with { CompressionMode = CompressionSelectionMode.Auto };
            }
            if (current.DocumentV2 is not null)
            {
                var options = source is null
                    ? new JsonObject { ["Database"] = doris.Database, ["QueryHost"] = doris.QueryHost,
                        ["QueryPort"] = doris.QueryPort, ["FeHttpEndpoints"] = doris.FeHttpEndpoints,
                        ["Username"] = doris.Username, ["PasswordEnv"] = doris.PasswordEnv,
                        ["HttpTimeoutSeconds"] = doris.HttpTimeoutSeconds, ["Compression"] = doris.Compression.ToString(),
                        ["BeHttpEndpoints"] = doris.BeHttpEndpoints, ["DirectToBe"] = doris.DirectToBe,
                        ["ReadStreamLoadHistory"] = doris.ReadStreamLoadHistory }
                    : new JsonObject { ["ConnectionStringEnv"] = source.ConnectionStringEnv, ["CommandTimeoutSeconds"] = source.CommandTimeoutSeconds };
                if (source is null && doris.CompressionMode is { } compressionMode)
                    options["CompressionMode"] = compressionMode.ToString();
                if (source is not null) options["FetchSizeBytes"] = source.FetchSizeBytes;
                var changes = new JsonObject { ["Name"] = draft.Name, ["Role"] = source is null ? "sink" : "source",
                    ["ProviderId"] = source is null ? BuiltInIds.Doris : BuiltInIds.ForSource(source.Kind), ["Options"] = options };
                if (draft.InstanceId != null) changes["InstanceId"] = draft.InstanceId;
                return PrepareV2(current, "connections", draft.Create ? null : draft.Name, changes, registry);
            }
            var sources = new Dictionary<string, SourceConnectionConfig>(current.Sources, StringComparer.OrdinalIgnoreCase);
            if (source is not null) sources[draft.Name] = source;
            // Connection changes must pass the same physical target and pending-work checks as a table edit.
            return (current with { Sources = sources, Doris = doris, Tables = current.Tables.Select(t => t with { }).ToList() }, draft.Name);
        }, ct, draft.Version, heldGuard, bypassGuard);
}
