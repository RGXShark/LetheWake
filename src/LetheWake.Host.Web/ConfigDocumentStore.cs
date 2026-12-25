using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;
using LetheWake.Core.Translation;

namespace LetheWake.Host.Web;

/// <summary>
/// Thread-safe holder for LetheWakeConfig supporting redacted inspection and atomic table-level JSON updates.
/// Never exposes plaintext credentials or passwords over HTTP.
/// </summary>
public sealed partial class ConfigDocumentStore
{
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly string? _configFilePath;
    private HostConfiguration _current;
    private IStateStore? _state;
    internal WorkspaceHost? Workspace { get; set; }
    internal WebTaskManager? Tasks { get; set; }

    internal void BindState(IStateStore state) => _state = state;

    public ConfigDocumentStore(LetheWakeConfig initialConfig, string? configFilePath = null)
    {
        _current = new HostConfiguration(initialConfig);
        _configFilePath = string.IsNullOrWhiteSpace(configFilePath) ? null : Path.GetFullPath(configFilePath);
    }

    public HostConfiguration Snapshot => Volatile.Read(ref _current);
    public LetheWakeConfig Current => Snapshot.Config;

    public bool IsWritable => _configFilePath is not null;
    public string? ConfigFilePath => _configFilePath;

    public object BuildSanitizedSnapshot()
    {
        var snapshot = Snapshot;
        var cfg = snapshot.Config;
        return new
        {
            configVersion = snapshot.Version,
            formatVersion = cfg.DocumentV2 is null ? 1 : 2,
            cfg.ProjectName,
            cfg.Limits,
            cfg.Language,
            cfg.StateDbPath,
            ConfigFilePath = _configFilePath,
            CanEditTables = IsWritable,
            Sources = cfg.DocumentV2 is not null
                ? (object)cfg.Connections.Values.Where(c => c.Role == "source").Select(c => new { c.Name, Kind = c.ProviderId })
                : cfg.Sources.Select(kv => new
            {
                Name = kv.Key,
                kv.Value.InstanceId,
                Kind = kv.Value.Kind.ToString(),
                AuthMode = !string.IsNullOrWhiteSpace(kv.Value.ConnectionStringEnv)
                    ? $"ENV:{kv.Value.ConnectionStringEnv}"
                    : "Inline (masked)",
                ConnectionSummary = !string.IsNullOrWhiteSpace(kv.Value.ConnectionStringEnv)
                    ? $"${kv.Value.ConnectionStringEnv}"
                    : MaskConnectionString(kv.Value.ConnectionString),
                kv.Value.FetchSizeBytes,
                kv.Value.CommandTimeoutSeconds
            }).ToList(),
            Doris = cfg.DocumentV2 is not null && !cfg.Connections.Values.Any(c => c.ProviderId == "lethewake.doris")
                ? null : new
            {
                cfg.Doris.ClusterId,
                cfg.Doris.FeHttpEndpoints,
                cfg.Doris.BeHttpEndpoints,
                cfg.Doris.DirectToBe,
                cfg.Doris.QueryHost,
                cfg.Doris.QueryPort,
                cfg.Doris.Database,
                Username = !string.IsNullOrWhiteSpace(cfg.Doris.UsernameEnv) ? $"${cfg.Doris.UsernameEnv}" : cfg.Doris.Username,
                PasswordMode = !string.IsNullOrWhiteSpace(cfg.Doris.PasswordEnv) ? $"ENV:{cfg.Doris.PasswordEnv}" : (string.IsNullOrEmpty(cfg.Doris.Password) ? "Empty" : "Inline (masked)"),
                Compression = cfg.Doris.Compression.ToString(),
                CompressionMode = cfg.Doris.CompressionMode?.ToString(),
                cfg.Doris.MaxRetries,
                cfg.Doris.HttpTimeoutSeconds
            },
            cfg.Inspection,
            Alerts = new
            {
                Channel = cfg.Alerts.Channel.ToString(),
                WebhookMode = !string.IsNullOrWhiteSpace(cfg.Alerts.WebhookUrlEnv)
                    ? $"ENV:{cfg.Alerts.WebhookUrlEnv}"
                    : (!string.IsNullOrWhiteSpace(cfg.Alerts.WebhookUrl) ? "Inline (masked)" : "Not configured"),
                cfg.Alerts.NotifyOnSyncFailure,
                cfg.Alerts.NotifyOnInspectionMismatch
            },
            cfg.Logging,
            Watchdog = new
            {
                cfg.Watchdog.HeartbeatFilePath,
                cfg.Watchdog.WatchdogStateFilePath,
                cfg.Watchdog.HeartbeatIntervalSeconds,
                cfg.Watchdog.ProgressTimeoutSeconds,
                cfg.Watchdog.StaleThresholdSeconds,
                cfg.Watchdog.RepeatAlertIntervalSeconds,
                cfg.Watchdog.CheckProcessAlive,
                cfg.Watchdog.NotifyOnRecovery,
                DeadMansSwitchMode = !string.IsNullOrWhiteSpace(cfg.Watchdog.DeadMansSwitchUrlEnv)
                    ? $"ENV:{cfg.Watchdog.DeadMansSwitchUrlEnv}"
                    : (!string.IsNullOrWhiteSpace(cfg.Watchdog.DeadMansSwitchUrl) ? "Inline (masked)" : "Not configured")
            }
        };
    }

    public Task<TableSyncConfig> UpsertTableAsync(TableSyncConfig incoming, string? originalName, CancellationToken ct)
    {
        ValidateTable(incoming);
        return WriteAsync(current =>
        {
            var tables = current.Tables.ToList();
            int index = CheckName(tables.Select(t => t.Name), incoming.Name, originalName, current.Language);
            var saved = incoming;
            if (index >= 0)
            {
                var old = tables[index];
                // Legacy pipelines default their ID to the old logical name. Freeze that ID on rename.
                saved = incoming with { PipelineId = string.IsNullOrWhiteSpace(old.PipelineId) ? old.Name : old.PipelineId };
                tables[index] = saved;
            }
            else
            {
                saved = incoming with { PipelineId = incoming.PipelineId ?? Guid.NewGuid().ToString("N") };
                tables.Add(saved);
            }

            var linked = current.WideTables;
            if (index >= 0 && originalName != saved.Name)
            {
                linked = linked.Select(w => w with
                {
                    UpstreamTables = w.UpstreamTables.Select(name =>
                        string.Equals(name, originalName, StringComparison.OrdinalIgnoreCase) ? saved.Name : name).ToList()
                }).ToList();
            }

            return (current with { Tables = tables, WideTables = linked }, saved);
        }, ct, renamedTableFrom: originalName, renamedTableTo: incoming.Name);
    }

    public Task<bool> DeleteTableAsync(string name, CancellationToken ct) =>
        WriteAsync(current =>
        {
            var tables = current.Tables.ToList();
            var deleted = tables.RemoveAll(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) > 0;
            return (deleted ? current with { Tables = tables } : current, deleted);
        }, ct);

    public Task<WideTableConfig> UpsertWideTableAsync(WideTableConfig incoming, string? originalName, CancellationToken ct)
    {
        ValidateWideTable(incoming);
        return WriteAsync(current =>
        {
            var wideTables = current.WideTables.ToList();
            int index = CheckName(wideTables.Select(w => w.Name), incoming.Name, originalName, current.Language);
            if (index >= 0)
            {
                wideTables[index] = incoming;
            }
            else
            {
                wideTables.Add(incoming);
            }

            return (current with { WideTables = wideTables }, incoming);
        }, ct, renamedWideTableFrom: originalName, renamedWideTableTo: incoming.Name);
    }

    public Task<bool> DeleteWideTableAsync(string name, CancellationToken ct) =>
        WriteAsync(current =>
        {
            var wideTables = current.WideTables.ToList();
            var deleted = wideTables.RemoveAll(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) > 0;
            return (deleted ? current with { WideTables = wideTables } : current, deleted);
        }, ct);

    private static int CheckName(IEnumerable<string> names, string name, string? originalName, string? language)
    {
        var list = names.ToList();
        int index = originalName is null ? -1 : list.FindIndex(n => n.Equals(originalName, StringComparison.OrdinalIgnoreCase));
        if (originalName is not null && index < 0)
        {
            throw new ArgumentException(Messages.Get(Messages.Resolve(null, language), "web.ui.notFound"));
        }

        int existing = list.FindIndex(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0 && existing != index)
        {
            throw new ArgumentException(Messages.Get(Messages.Resolve(null, language), "web.editor.duplicate"));
        }

        return index;
    }

    private async Task<T> WriteAsync<T>(Func<LetheWakeConfig, (LetheWakeConfig Next, T Result)> update,
        CancellationToken ct, string? expectedVersion = null,
        DaemonOperationGuard? heldGuard = null, bool bypassGuard = false,
        string? renamedTableFrom = null, string? renamedTableTo = null,
        string? renamedWideTableFrom = null, string? renamedWideTableTo = null)
    {
        // Serialize the entire read/modify/persist/publish sequence. Readers keep seeing the
        // previous snapshot up to the atomic file move, including when an I/O error occurs.
        await _writer.WaitAsync(ct);
        DaemonOperationGuard? ownGuard = null;
        try
        {
            var current = Snapshot;
            if (current.Config.DocumentV2 is not null && expectedVersion is null)
            {
                throw new InvalidOperationException("config_v2_required");
            }
            if (expectedVersion is not null && current.Version != expectedVersion)
            {
                throw new InvalidOperationException("config_version_conflict");
            }
            if (!bypassGuard && heldGuard is null)
            {
                ownGuard = DaemonOperationGuard.Acquire(this, Tasks, current.Config);
            }

            var (next, result) = update(current.Config);
            if (ReferenceEquals(current.Config, next))
            {
                return result;
            }
            if (next.DocumentV2 is null)
            {
                next = ConfigDocument.MergeV1(current.Config, next,
                    renamedTableFrom, renamedTableTo, renamedWideTableFrom, renamedWideTableTo);
            }

            var candidate = new HostConfiguration(next);
            candidate.Validate();
            await using var guard = await ConfigChangeGuard.AcquireAsync(_state, current.Config, next, ct);
            await PersistIfConfiguredAsync(current, next, ct);
            Volatile.Write(ref _current, candidate);
            return result;
        }
        finally
        {
            ownGuard?.Dispose();
            _writer.Release();
        }
    }

    private static void ValidateWideTable(WideTableConfig wt)
    {
        NameGuard.ValidateIdentifier(wt.Name, nameof(wt.Name));

        if (!string.IsNullOrWhiteSpace(wt.PartitionColumn))
        {
            NameGuard.ValidateIdentifier(wt.PartitionColumn, nameof(wt.PartitionColumn));
        }

        if (!string.IsNullOrWhiteSpace(wt.DistributedByColumn))
        {
            NameGuard.ValidateIdentifier(wt.DistributedByColumn, nameof(wt.DistributedByColumn));
        }

        if (string.IsNullOrWhiteSpace(wt.QuerySql))
        {
            throw new ArgumentException("QuerySql is required for a Doris wide table.");
        }
    }

    private static void ValidateTable(TableSyncConfig table)
    {
        if (string.IsNullOrWhiteSpace(table.Name))
        {
            throw new ArgumentException("Table Name is required.");
        }

        if (string.IsNullOrWhiteSpace(table.SourceName))
        {
            throw new ArgumentException("SourceName is required.");
        }

        NameGuard.ValidateIdentifier(table.SourceTable, nameof(table.SourceTable));
        NameGuard.ValidateIdentifier(table.TargetTable, nameof(table.TargetTable));

        if (!string.IsNullOrWhiteSpace(table.SourceSchema))
        {
            NameGuard.ValidateIdentifier(table.SourceSchema, nameof(table.SourceSchema));
        }

        foreach (var pk in table.PrimaryKeys)
        {
            NameGuard.ValidateIdentifier(pk, nameof(table.PrimaryKeys));
        }

        foreach (var col in table.Columns)
        {
            NameGuard.ValidateIdentifier(col, nameof(table.Columns));
        }

        if (!string.IsNullOrWhiteSpace(table.PartitionColumn))
        {
            NameGuard.ValidateIdentifier(table.PartitionColumn, nameof(table.PartitionColumn));
        }

        if (!string.IsNullOrWhiteSpace(table.UpdateTimeColumn))
        {
            NameGuard.ValidateIdentifier(table.UpdateTimeColumn, nameof(table.UpdateTimeColumn));
        }

        if (!string.IsNullOrWhiteSpace(table.OracleMlogTable))
        {
            NameGuard.ValidateIdentifier(table.OracleMlogTable, nameof(table.OracleMlogTable));
        }

        if (!string.IsNullOrWhiteSpace(table.ChecksumNumericColumn))
        {
            NameGuard.ValidateIdentifier(table.ChecksumNumericColumn, nameof(table.ChecksumNumericColumn));
        }

        foreach (var col in table.ChecksumColumns)
        {
            NameGuard.ValidateIdentifier(col, nameof(table.ChecksumColumns));
        }

        foreach (var mv in table.DownstreamMaterializedViews)
        {
            NameGuard.ValidateIdentifier(mv, nameof(table.DownstreamMaterializedViews));
        }
    }

    private async Task PersistIfConfiguredAsync(HostConfiguration current, LetheWakeConfig config, CancellationToken ct)
    {
        if (_configFilePath is null)
        {
            return;
        }

        // Other web processes sharing a config use the same persistent lock. Refuse
        // stale writes instead of silently overwriting a newer on-disk configuration.
        await using var writeLock = new FileStream(_configFilePath + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (File.Exists(_configFilePath))
        {
            var disk = await HostConfiguration.ReadAsync(_configFilePath, ct);
            if (disk.Version != current.Version)
            {
                throw new InvalidOperationException("config_disk_changed");
            }
        }

        var json = config.DocumentV2?.ToJsonString(LetheWakeWebApp.WriteJsonOptions)
            ?? config.DocumentV1?.ToJsonString(LetheWakeWebApp.WriteJsonOptions)
            ?? JsonSerializer.Serialize(config, LetheWakeWebApp.WriteJsonOptions);
        var tmpPath = $"{_configFilePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tmpPath, json, Encoding.UTF8, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(tmpPath, _configFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                File.Delete(tmpPath);
            }
        }
    }

    public static string MaskConnectionString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "(empty)";
        }

        var masked = EmbeddedCredentialsPattern().Replace(raw, "://$1:******@");
        return SecretValuePattern().Replace(masked, "$1=******");
    }

    [GeneratedRegex(@"(?i)://([^/\s:@]*):([^/\s@]*)@")]
    private static partial Regex EmbeddedCredentialsPattern();

    [GeneratedRegex(@"(?i)\b(Password|Pwd|Secret|Token|RefreshToken|AccessToken|ApiKey|Api_Key|ClientSecret)\s*=\s*(?:""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*'|[^;\r\n]*)")]
    private static partial Regex SecretValuePattern();
}
