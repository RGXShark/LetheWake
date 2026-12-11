using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LetheWake.Contracts;
using LetheWake.Core.Translation;

namespace LetheWake.Host.Web;

/// <summary>
/// Thread-safe holder for LetheWakeConfig supporting redacted inspection and atomic table-level JSON updates.
/// Never exposes plaintext credentials or passwords over HTTP.
/// </summary>
public sealed partial class ConfigDocumentStore
{
    private readonly Lock _gate = new();
    private readonly string? _configFilePath;
    private LetheWakeConfig _current;

    public ConfigDocumentStore(LetheWakeConfig initialConfig, string? configFilePath = null)
    {
        _current = initialConfig;
        _configFilePath = string.IsNullOrWhiteSpace(configFilePath) ? null : Path.GetFullPath(configFilePath);
    }

    public LetheWakeConfig Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public bool IsWritable => _configFilePath is not null;
    public string? ConfigFilePath => _configFilePath;

    public object BuildSanitizedSnapshot()
    {
        var cfg = Current;
        return new
        {
            cfg.ProjectName,
            cfg.Language,
            cfg.StateDbPath,
            ConfigFilePath = _configFilePath,
            CanEditTables = IsWritable,
            Sources = cfg.Sources.Select(kv => new
            {
                Name = kv.Key,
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
            Doris = new
            {
                cfg.Doris.FeHttpEndpoints,
                cfg.Doris.BeHttpEndpoints,
                cfg.Doris.DirectToBe,
                cfg.Doris.QueryHost,
                cfg.Doris.QueryPort,
                cfg.Doris.Database,
                Username = !string.IsNullOrWhiteSpace(cfg.Doris.UsernameEnv) ? $"${cfg.Doris.UsernameEnv}" : cfg.Doris.Username,
                PasswordMode = !string.IsNullOrWhiteSpace(cfg.Doris.PasswordEnv) ? $"ENV:{cfg.Doris.PasswordEnv}" : (string.IsNullOrEmpty(cfg.Doris.Password) ? "Empty" : "Inline (masked)"),
                Compression = cfg.Doris.Compression.ToString(),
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

    public async Task<TableSyncConfig> UpsertTableAsync(TableSyncConfig incoming, string? originalName, CancellationToken ct)
    {
        ValidateTable(incoming);

        LetheWakeConfig next;
        lock (_gate)
        {
            if (!_current.Sources.ContainsKey(incoming.SourceName))
            {
                throw new ArgumentException($"Source '{incoming.SourceName}' does not exist in configuration.");
            }

            var updatedTables = _current.Tables.ToList();
            var matchKey = string.IsNullOrWhiteSpace(originalName) ? incoming.Name : originalName;
            var existingIdx = updatedTables.FindIndex(t => t.Name.Equals(matchKey, StringComparison.OrdinalIgnoreCase));

            if (existingIdx >= 0)
            {
                // Guard against renaming onto another existing table's name.
                if (!incoming.Name.Equals(matchKey, StringComparison.OrdinalIgnoreCase) &&
                    updatedTables.Any(t => t.Name.Equals(incoming.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException($"Another table named '{incoming.Name}' already exists.");
                }

                updatedTables[existingIdx] = incoming;
            }
            else
            {
                if (updatedTables.Any(t => t.Name.Equals(incoming.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException($"Table '{incoming.Name}' already exists.");
                }

                updatedTables.Add(incoming);
            }

            next = _current with { Tables = updatedTables };
            _current = next;
        }

        await PersistIfConfiguredAsync(next, ct);
        return incoming;
    }

    public async Task<bool> DeleteTableAsync(string name, CancellationToken ct)
    {
        LetheWakeConfig? next = null;
        lock (_gate)
        {
            var updatedTables = _current.Tables.ToList();
            var removed = updatedTables.RemoveAll(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
            {
                return false;
            }

            next = _current with { Tables = updatedTables };
            _current = next;
        }

        await PersistIfConfiguredAsync(next, ct);
        return true;
    }

    public async Task<WideTableConfig> UpsertWideTableAsync(WideTableConfig incoming, string? originalName, CancellationToken ct)
    {
        ValidateWideTable(incoming);

        LetheWakeConfig next;
        lock (_gate)
        {
            var updated = _current.WideTables.ToList();
            var matchKey = string.IsNullOrWhiteSpace(originalName) ? incoming.Name : originalName;
            var existingIdx = updated.FindIndex(w => w.Name.Equals(matchKey, StringComparison.OrdinalIgnoreCase));

            if (existingIdx >= 0)
            {
                if (!incoming.Name.Equals(matchKey, StringComparison.OrdinalIgnoreCase) &&
                    updated.Any(w => w.Name.Equals(incoming.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException($"Another wide table named '{incoming.Name}' already exists.");
                }

                updated[existingIdx] = incoming;
            }
            else
            {
                if (updated.Any(w => w.Name.Equals(incoming.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException($"Wide table '{incoming.Name}' already exists.");
                }

                updated.Add(incoming);
            }

            next = _current with { WideTables = updated };
            _current = next;
        }

        await PersistIfConfiguredAsync(next, ct);
        return incoming;
    }

    public async Task<bool> DeleteWideTableAsync(string name, CancellationToken ct)
    {
        LetheWakeConfig? next = null;
        lock (_gate)
        {
            var updated = _current.WideTables.ToList();
            var removed = updated.RemoveAll(w => w.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
            {
                return false;
            }

            next = _current with { WideTables = updated };
            _current = next;
        }

        await PersistIfConfiguredAsync(next, ct);
        return true;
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

    private async Task PersistIfConfiguredAsync(LetheWakeConfig config, CancellationToken ct)
    {
        if (_configFilePath is null)
        {
            return;
        }

        var json = JsonSerializer.Serialize(config, LetheWakeWebApp.WriteJsonOptions);
        var tmpPath = $"{_configFilePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tmpPath, json, Encoding.UTF8, ct);
            File.Move(tmpPath, _configFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try
                {
                    File.Delete(tmpPath);
                }
                catch
                {
                }
            }
        }
    }

    public static string MaskConnectionString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "(empty)";
        }

        return SecretValuePattern().Replace(raw, "$1=******");
    }

    [GeneratedRegex(@"(?i)(Password|Pwd)\s*=\s*[^;]*")]
    private static partial Regex SecretValuePattern();
}
