using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Plugins;
using LetheWake.Contracts;
using LetheWake.Core.Planning;

namespace LetheWake.Core.Diagnostics;

/// <summary>
/// Typed config versions ignore whitespace, comments and JSON property order. Never publish the
/// serialized config itself: it can include inline credentials. The version is only a change marker.
/// </summary>
public sealed class HostConfiguration
{
    public HostConfiguration(LetheWakeConfig config)
    {
        Config = config;
        var canonical = config.DocumentV2 is null ? JsonSerializer.SerializeToUtf8Bytes(config)
            : JsonSerializer.SerializeToUtf8Bytes(config.DocumentV2);
        if (config.DocumentV2 is null && ConfigDocument.CanonicalUnknownV1(config) is { } unknownV1)
        {
            canonical = [.. canonical, .. Encoding.UTF8.GetBytes(unknownV1)];
        }

        Version = Convert.ToHexStringLower(SHA256.HashData(canonical))[..16];
    }

    public LetheWakeConfig Config { get; }
    public string Version { get; }

    public static async Task<HostConfiguration> ReadAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, useAsync: true);
        using var reader = new StreamReader(stream);
        return new HostConfiguration(ConfigDocument.Parse(await reader.ReadToEndAsync(ct), path));
    }

    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Config.ProjectName);
        ArgumentException.ThrowIfNullOrWhiteSpace(Config.StateDbPath);
        if (Config.Watchdog.HeartbeatIntervalSeconds <= 0 || Config.Watchdog.ProgressTimeoutSeconds <= 0)
        {
            throw new ArgumentException("invalid_watchdog_interval");
        }

        var tableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in Config.Tables)
        {
            if (!tableNames.Add(table.Name))
            {
                throw new ArgumentException("duplicate_table");
            }

            if (!ids.Add(TablePlan.Create(Config, table).PipelineId))
            {
                throw new ArgumentException("duplicate_pipeline_id");
            }
        }

        var wideNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var wide in Config.WideTables)
        {
            if (string.IsNullOrWhiteSpace(wide.Name) || string.IsNullOrWhiteSpace(wide.QuerySql)
                || !Enum.IsDefined(wide.Kind) || !wideNames.Add(wide.Name))
            {
                throw new ArgumentException("invalid_wide_table");
            }
        }
    }

    public void Validate(IConnectorRegistry registry)
    {
        Validate();
        foreach (var table in Config.Tables) PlanCompiler.Validate(Config, table, registry);
    }

    public bool RequiresRestart(HostConfiguration candidate)
    {
        var next = candidate.Config;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // These resources are constructed once by the process and cannot migrate independently.
        return !string.Equals(Path.GetFullPath(Config.StateDbPath), Path.GetFullPath(next.StateDbPath), comparison)
            || !string.Equals(HeartbeatFileStore.ResolveHeartbeatPath(Config), HeartbeatFileStore.ResolveHeartbeatPath(next), comparison)
            || !string.Equals(Config.ProjectName, next.ProjectName, StringComparison.Ordinal)
            || Config.Logging != next.Logging;
    }
}

/// <summary>A candidate becomes active only at a cycle boundary after complete validation.</summary>
public sealed class DaemonConfiguration(HostConfiguration initial)
{
    public IConnectorRegistry? Registry { get; init; }
    public HostConfiguration Active { get; private set; } = initial;
    public string? RequestedVersion { get; private set; } = initial.Version;
    public string? ReloadError { get; private set; }
    public bool RestartRequired { get; private set; }

    public async Task ReloadAsync(string path, IDiagnosticLog logger, CancellationToken ct)
    {
        try
        {
            var candidate = await HostConfiguration.ReadAsync(path, ct);
            RequestedVersion = candidate.Version;
            candidate.Validate();
            if (Active.RequiresRestart(candidate) || Registry is ICatalogStatus { RestartRequired: true })
            {
                if (!RestartRequired)
                {
                    logger.Info($"configuration_restart_required: active={Active.Version}, requested={candidate.Version}");
                }

                RestartRequired = true;
                ReloadError = null;
                return;
            }

            if (candidate.Version != Active.Version)
            {
                if (Registry is not null && candidate.Config.DocumentV2 is not null)
                    candidate.Validate(Registry);
                Active = candidate;
                logger.Info($"configuration_applied: {Active.Version}");
            }

            RestartRequired = false;
            ReloadError = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RequestedVersion = null;
            ReloadError = "configuration_rejected";
            RestartRequired = false;
            logger.Error($"configuration_rejected: active={Active.Version}", ex);
        }
    }
}
