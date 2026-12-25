using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;
using LetheWake.Core.Mapping;
using LetheWake.Core.Planning;
using LetheWake.Core.Translation;

namespace LetheWake.Host.Cli;

internal sealed record CliMappingCandidateView
{
    public string TargetType { get; init; } = "";
    public int? Precision { get; init; }
    public int? Scale { get; init; }
    public string RuleSource { get; init; } = "";
    public bool IsLossy { get; init; }
    public string? ReasonCode { get; init; }
}

internal sealed record CliMappingDecisionView
{
    public string TargetType { get; init; } = "";
    public int? Precision { get; init; }
    public int? Scale { get; init; }
    public string RuleSource { get; init; } = "";
    public bool IsLossy { get; init; }
    public string? ConfirmationReason { get; init; }
    public string? Fingerprint { get; init; }
    public string? TargetCanonicalType { get; init; }
}

internal sealed record CliMappingColumnView
{
    public string ColumnName { get; init; } = "";
    public string NativeType { get; init; } = "";
    public string CanonicalType { get; init; } = "";
    public string? TargetCanonicalType { get; init; }
    public int? SourcePrecision { get; init; }
    public int? SourceScale { get; init; }
    public int? MaxLength { get; init; }
    public bool Nullable { get; init; }
    public bool IsPrimaryKey { get; init; }
    public string Status { get; init; } = "";
    public CliMappingCandidateView? Candidate { get; init; }
    public CliMappingDecisionView? Decision { get; init; }
    public string? RuleSource { get; init; }
    public bool? IsLossy { get; init; }
    public string? BlockerCode { get; init; }
    public string? SuggestionCode { get; init; }
    public string? ReasonCode { get; init; }
    public string? ConfirmationReason { get; init; }
    public string? DefaultTargetType { get; init; }
    public string? DefaultStatus { get; init; }
    public MappingOverride? CurrentOverride { get; init; }
    public MappingOverride? ProjectedOverride { get; init; }
    public bool Overridden { get; init; }
    public bool Changed { get; init; }
}

internal sealed record CliMappingBlockerView
{
    public string ColumnName { get; init; } = "";
    public string Status { get; init; } = "";
    public string? BlockerCode { get; init; }
    public string? SuggestionCode { get; init; }
    public string? ReasonCode { get; init; }
    public string? CandidateTargetType { get; init; }
}

internal sealed record CliMappingProblem
{
    public string? ColumnName { get; init; }
    public string Code { get; init; } = "";
    public string? Detail { get; init; }
    public string? SuggestionCode { get; init; }
}

internal sealed record CliMappingStateView
{
    public string TableName { get; init; } = "";
    public string? PipelineId { get; init; }
    public string ProjectName { get; init; } = "";
    public string? SourceName { get; init; }
    public string? SourceSchema { get; init; }
    public string? SourceTable { get; init; }
    public string? TargetTable { get; init; }
    public string SchemaFingerprint { get; init; } = "";
    public string ConfigVersion { get; init; } = "";
    public string CatalogVersion { get; init; } = "";
    public bool CanEdit { get; init; }
    public int FormatVersion { get; init; }
    public string MappingHash { get; init; } = "";
    public bool IsDdlReady { get; init; }
    public string? DdlPreview { get; init; }
    public IReadOnlyList<CliMappingBlockerView> Blockers { get; init; } = [];
    public IReadOnlyList<MappingOverride> Overrides { get; init; } = [];
    public IReadOnlyList<CliMappingColumnView> Columns { get; init; } = [];
    public MappingImpactSummary? Impact { get; init; }
    public IReadOnlyList<MappingColumnChange>? Changes { get; init; }
    public IReadOnlyList<CliMappingProblem>? Errors { get; init; }
    public bool? Saved { get; init; }
    public string? PreviousMappingHash { get; init; }
}

internal static partial class Program
{
    private static readonly JsonSerializerOptions s_mappingCliJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed record CliMappingValidationResult(List<MappingOverride> Normalized, List<CliMappingProblem> Errors);

    private sealed record CliMappingBuildResult(CliMappingStateView View, List<CliMappingProblem> Problems);

    /// <summary>
    /// W3-05 zero-conflict CLI hook: <c>lethewake mapping inspect|preview|apply</c>. Every command
    /// shares the numeric resolver, the whitelist DDL type validator, TablePlan hashing and the same
    /// atomic guarded configuration persistence semantics as the Web endpoint.
    /// </summary>
    static partial void TryDispatchW3Mapping(CliCommandContext ctx, ref Task<int>? task)
    {
        task = MappingCommandAsync(ctx);
    }

    private static async Task<int> MappingCommandAsync(CliCommandContext ctx)
    {
        var lang = ctx.Language;
        var args = ctx.Args;
        var sub = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal)
            ? args[1].ToLowerInvariant()
            : string.Empty;
        if (sub is not ("inspect" or "preview" or "apply"))
        {
            if (sub.Length > 0)
            {
                Console.Error.WriteLine(Messages.Format(lang, "w3.mapping.cli.unknownSubcommand", args[1]));
            }

            Console.Error.WriteLine(Messages.Get(lang, "w3.mapping.cli.usage"));
            return 2;
        }

        var overrideSpecs = new List<string>();
        var resetColumns = new List<string>();
        var json = false;
        var confirm = false;
        for (var i = 2; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.Equals("--json", StringComparison.OrdinalIgnoreCase))
            {
                json = true;
                continue;
            }

            if (arg.Equals("--confirm", StringComparison.OrdinalIgnoreCase))
            {
                confirm = true;
                continue;
            }

            if (arg.Equals("--override", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("--override=", StringComparison.OrdinalIgnoreCase))
            {
                if (!TakeMappingOptionValue(args, ref i, "--override", out var value) || value.Length == 0)
                {
                    Console.Error.WriteLine(Messages.Format(lang, "w3.mapping.cli.optionValueRequired", "--override"));
                    return 2;
                }

                overrideSpecs.Add(value);
                continue;
            }

            if (arg.Equals("--reset", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("--reset=", StringComparison.OrdinalIgnoreCase))
            {
                if (!TakeMappingOptionValue(args, ref i, "--reset", out var value) || value.Length == 0)
                {
                    Console.Error.WriteLine(Messages.Format(lang, "w3.mapping.cli.optionValueRequired", "--reset"));
                    return 2;
                }

                resetColumns.Add(value);
                continue;
            }

            if (arg.Equals("--config", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--lang", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--table", StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }

            if (arg.StartsWith("--config=", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("--lang=", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("--table=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Console.Error.WriteLine(Messages.Format(lang, "w3.mapping.cli.unknownOption", arg));
            return 2;
        }

        if (ctx.Targets.Count != 1)
        {
            Console.Error.WriteLine(Messages.Get(lang, "w3.mapping.cli.tableRequired"));
            Console.Error.WriteLine(Messages.Get(lang, "w3.mapping.cli.usage"));
            return 2;
        }

        if (sub == "apply" && overrideSpecs.Count == 0 && resetColumns.Count == 0)
        {
            Console.Error.WriteLine(Messages.Get(lang, "w3.mapping.cli.changesRequired"));
            Console.Error.WriteLine(Messages.Get(lang, "w3.mapping.cli.usage"));
            return 2;
        }

        var table = ctx.Targets[0];
        var ct = ctx.CancellationToken;
        TableSchema schema;
        try
        {
            schema = await ctx.Engine.DescribeTableAsync(ctx.Config, table, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(Messages.Format(lang, "w3.mapping.cli.describeFailed", ex.Message));
            return 1;
        }

        var persisted = table.MappingOverrides ?? [];
        var merged = persisted.ToList();
        foreach (var reset in resetColumns)
        {
            var columnName = ResolveCliColumnName(schema, reset);
            if (columnName is null)
            {
                Console.Error.WriteLine(Messages.Format(lang, "w3.mapping.cli.resetUnknown", reset));
                return 2;
            }

            merged.RemoveAll(o => string.Equals(o.SourceColumn, columnName, StringComparison.Ordinal));
        }

        foreach (var spec in overrideSpecs)
        {
            if (!TryParseMappingOverrideSpec(spec, out var parsed))
            {
                Console.Error.WriteLine(Messages.Format(lang, "w3.mapping.cli.overrideInvalid", spec));
                return 2;
            }

            var columnName = ResolveCliColumnName(schema, parsed.SourceColumn) ?? parsed.SourceColumn;
            var item = parsed with
            {
                SourceColumn = columnName,
                Confirmed = confirm,
                Reason = string.IsNullOrWhiteSpace(parsed.Reason) ? null : parsed.Reason.Trim()
            };
            merged.RemoveAll(o => string.Equals(o.SourceColumn, columnName, StringComparison.Ordinal));
            merged.Add(item);
        }

        // A stable ordinal order keeps the written document deterministic (hashing sorts anyway).
        merged.Sort((a, b) => StringComparer.Ordinal.Compare(a.SourceColumn, b.SourceColumn));

        if (sub == "inspect")
        {
            return await InspectMappingCliAsync(ctx, table, schema, persisted, merged, json);
        }

        if (sub == "preview")
        {
            return await PreviewMappingCliAsync(ctx, table, schema, persisted, merged, json);
        }

        return await ApplyMappingCliAsync(ctx, table, schema, persisted, merged, json);
    }

    private static async Task<int> InspectMappingCliAsync(CliCommandContext ctx, TableSyncConfig table,
        TableSchema schema, IReadOnlyList<MappingOverride> persisted, IReadOnlyList<MappingOverride> merged, bool json)
    {
        var ct = ctx.CancellationToken;
        var display = CliMappingDisplayOverrides(schema, persisted);
        var impact = await MappingCliImpactSafeAsync(ctx.StateStore, ctx.Config, table, persisted, persisted, ct);
        var built = BuildCliMappingState(ctx, schema, table, display.Valid, display.Valid, persisted, ctx.Initial.Version,
            impact, null, null, display.Problems, ct, showChanges: false);
        if (json)
        {
            WriteCliMappingJson(built.View);
        }
        else
        {
            PrintCliMappingText(ctx, built.View, inspect: true);
        }

        return 0;
    }

    private static async Task<int> PreviewMappingCliAsync(CliCommandContext ctx, TableSyncConfig table,
        TableSchema schema, IReadOnlyList<MappingOverride> persisted, IReadOnlyList<MappingOverride> projected, bool json)
    {
        var ct = ctx.CancellationToken;
        var lang = ctx.Language;
        var validation = ValidateCliMappingOverrides(schema, projected, forSave: false, ct);
        var impact = await MappingCliImpactSafeAsync(ctx.StateStore, ctx.Config, table, persisted,
            validation.Normalized, ct);
        var built = BuildCliMappingState(ctx, schema, table, persisted, validation.Normalized, persisted,
            ctx.Initial.Version, impact, null, null, validation.Errors, ct, showChanges: true);
        if (json)
        {
            WriteCliMappingJson(built.View);
        }
        else
        {
            PrintCliMappingText(ctx, built.View, inspect: false);
        }

        return built.Problems.Count > 0 ? 2 : 0;
    }

    private static async Task<int> ApplyMappingCliAsync(CliCommandContext ctx, TableSyncConfig table,
        TableSchema schema, IReadOnlyList<MappingOverride> persisted, IReadOnlyList<MappingOverride> projected, bool json)
    {
        var ct = ctx.CancellationToken;
        var lang = ctx.Language;
        var cfg = ctx.Config;
        var validation = ValidateCliMappingOverrides(schema, projected, forSave: true, ct);
        if (validation.Errors.Count > 0)
        {
            var rejectedImpact = await MappingCliImpactSafeAsync(ctx.StateStore, cfg, table, persisted,
                validation.Normalized, ct);
            var rejected = BuildCliMappingState(ctx, schema, table, persisted, validation.Normalized, persisted,
                ctx.Initial.Version, rejectedImpact, null, null, validation.Errors, ct, showChanges: true,
                forceNotReady: true);
            if (json)
            {
                WriteCliMappingJson(rejected.View);
            }
            else
            {
                PrintCliMappingText(ctx, rejected.View, inspect: false);
                Console.Error.WriteLine(Messages.Get(lang, "w3.mapping.cli.invalidDraft"));
            }

            return 2;
        }

        var desired = validation.Normalized;
        TablePlan oldPlan;
        TablePlan newPlan;
        try
        {
            oldPlan = TablePlan.Create(cfg, table with { MappingOverrides = persisted.ToList() });
            newPlan = TablePlan.Create(cfg, table with { MappingOverrides = desired.ToList() });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            Console.Error.WriteLine(Messages.Format(lang, "w3.mapping.cli.conflict", ex.Message));
            return 2;
        }

        var mappingChanged = !string.Equals(oldPlan.MappingHash, newPlan.MappingHash, StringComparison.Ordinal);
        await ctx.StateStore.InitializeAsync(ct);
        var leases = new List<IAsyncDisposable>();
        FileStream? daemonLock = null;
        try
        {
            // Same non-blocking daemon heartbeat lock as Host.Web DaemonOperationGuard.
            var heartbeatLockPath = Path.GetFullPath(HeartbeatFileStore.ResolveHeartbeatPath(cfg)) + ".daemon.lock";
            var heartbeatDir = Path.GetDirectoryName(heartbeatLockPath);
            if (!string.IsNullOrEmpty(heartbeatDir))
            {
                Directory.CreateDirectory(heartbeatDir);
            }

            try
            {
                daemonLock = new FileStream(heartbeatLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine(Messages.Get(lang, "w3.mapping.cli.daemonRunning"));
                return 2;
            }

            if (mappingChanged)
            {
                if (ctx.StateStore is not IRecoveryStore recovery)
                {
                    Console.Error.WriteLine(Messages.Get(lang, "w3.mapping.cli.durableRequired"));
                    return 2;
                }

                var targets = new SortedSet<string>(StringComparer.Ordinal) { oldPlan.TargetKey, newPlan.TargetKey };
                foreach (var key in targets)
                {
                    var lease = await ctx.StateStore.TryAcquireTableLockAsync("target", key, ct);
                    if (lease is null)
                    {
                        Console.Error.WriteLine(Messages.Get(lang, "w3.mapping.cli.targetBusy"));
                        return 2;
                    }

                    leases.Add(lease);
                }

                if (await recovery.HasIncompatibleWorkAsync(oldPlan.Identity, ct) ||
                    (await recovery.GetOpenBatchesAsync(oldPlan.Identity, ct)).Count != 0 ||
                    (await recovery.GetPendingAsync(oldPlan.Identity, ct)).Count != 0 ||
                    await recovery.HasIncompatibleWorkAsync(newPlan.Identity, ct))
                {
                    Console.Error.WriteLine(Messages.Get(lang, "w3.mapping.cli.unfinished"));
                    return 2;
                }
            }
            else
            {
                // Even an identical mapping save must not race an executing target writer.
                var lease = await ctx.StateStore.TryAcquireTableLockAsync("target", newPlan.TargetKey, ct);
                if (lease is null)
                {
                    Console.Error.WriteLine(Messages.Get(lang, "w3.mapping.cli.targetBusy"));
                    return 2;
                }

                leases.Add(lease);
            }

            await using var fileLock = new FileStream(ctx.ConfigPath + ".lock", FileMode.OpenOrCreate,
                FileAccess.Write, FileShare.None);
            var disk = await HostConfiguration.ReadAsync(ctx.ConfigPath, ct);
            if (!string.Equals(disk.Version, ctx.Initial.Version, StringComparison.Ordinal))
            {
                Console.Error.WriteLine(Messages.Get(lang, "w3.mapping.cli.configChanged"));
                return 2;
            }

            LetheWakeConfig next;
            try
            {
                next = BuildCliMappedConfig(cfg, table, desired, ctx.ConfigPath);
                new HostConfiguration(next).Validate();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException or InvalidDataException)
            {
                Console.Error.WriteLine(Messages.Format(lang, "w3.mapping.cli.conflict", ex.Message));
                return 2;
            }

            var version = new HostConfiguration(next).Version;
            var text = ConfigDocument.Serialize(next);
            var tmpPath = $"{ctx.ConfigPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllTextAsync(tmpPath, text, Encoding.UTF8, ct);
                ct.ThrowIfCancellationRequested();
                File.Move(tmpPath, ctx.ConfigPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }

            var impact = await MappingCliImpactSafeAsync(ctx.StateStore, cfg, table, persisted, desired, ct);
            var built = BuildCliMappingState(ctx, schema, table, desired, desired, persisted, version, impact,
                oldPlan.MappingHash, true, [], ct, showChanges: true);
            if (json)
            {
                WriteCliMappingJson(built.View);
            }
            else
            {
                PrintCliMappingText(ctx, built.View, inspect: false);
            }

            return 0;
        }
        finally
        {
            for (var i = leases.Count - 1; i >= 0; i--)
            {
                try
                {
                    await leases[i].DisposeAsync();
                }
                catch (Exception)
                {
                    // Releasing a lock must never mask the command result.
                }
            }

            daemonLock?.Dispose();
        }
    }

    // ---------------------------------------------------------------- argument parsing / config write

    private static bool TakeMappingOptionValue(string[] args, ref int index, string name, out string value)
    {
        var arg = args[index];
        var prefix = name + "=";
        if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = arg[prefix.Length..];
            return true;
        }

        if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            index++;
            value = args[index];
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static string? ResolveCliColumnName(TableSchema schema, string name)
    {
        foreach (var column in schema.Columns)
        {
            if (string.Equals(column.Name, name, StringComparison.Ordinal))
            {
                return column.Name;
            }
        }

        foreach (var column in schema.Columns)
        {
            if (string.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return column.Name;
            }
        }

        return null;
    }

    private static bool TryParseMappingOverrideSpec(string spec, out MappingOverride parsed)
    {
        parsed = null!;
        var equals = spec.IndexOf('=');
        if (equals <= 0)
        {
            return false;
        }

        var column = spec[..equals].Trim();
        if (column.Length == 0)
        {
            return false;
        }

        var rest = spec[(equals + 1)..];
        string? reason = null;
        var colon = rest.IndexOf(':');
        var typeText = rest;
        if (colon >= 0)
        {
            typeText = rest[..colon].Trim();
            var rawReason = rest[(colon + 1)..].Trim();
            reason = rawReason.Length == 0 ? null : rawReason;
        }

        if (!DorisTargetTypes.TryParse(typeText, out var target))
        {
            return false;
        }

        parsed = new MappingOverride
        {
            SourceColumn = column,
            TargetType = target.Text,
            Precision = target.Kind == DorisTargetKind.Decimal ? target.Precision : null,
            Scale = target.Kind == DorisTargetKind.Decimal ? target.Scale : null,
            Confirmed = false,
            Reason = reason,
            FormatVersion = 1
        };
        return true;
    }

    private static LetheWakeConfig BuildCliMappedConfig(LetheWakeConfig current, TableSyncConfig table,
        IReadOnlyList<MappingOverride> overrides, string configPath)
    {
        if (current.DocumentV2 is JsonObject document)
        {
            var clone = document.DeepClone().AsObject();
            var pipelines = FindCliJsonProperty(clone, "Pipelines") as JsonArray
                ?? throw new InvalidOperationException("config_v2_required");
            JsonObject? target = null;
            foreach (var node in pipelines)
            {
                if (node is JsonObject pipeline &&
                    FindCliJsonProperty(pipeline, "PipelineId")?.ToString() is { } id &&
                    string.Equals(id, table.PipelineId, StringComparison.OrdinalIgnoreCase))
                {
                    target = pipeline;
                    break;
                }
            }

            if (target is null)
            {
                throw new KeyNotFoundException("table_not_found");
            }

            var existingKey = FindCliJsonPropertyKey(target, "MappingOverrides");
            if (overrides.Count == 0)
            {
                if (existingKey is not null)
                {
                    target.Remove(existingKey);
                }
            }
            else
            {
                var array = JsonSerializer.SerializeToNode(overrides, new JsonSerializerOptions())!.AsArray();
                if (existingKey is not null)
                {
                    target[existingKey] = array;
                }
                else
                {
                    target["MappingOverrides"] = array;
                }
            }

            var parsed = ConfigDocument.Parse(clone.ToJsonString(), configPath);
            return parsed with { DocumentV2 = clone };
        }

        var tables = new List<TableSyncConfig>(current.Tables.Count);
        foreach (var item in current.Tables)
        {
            tables.Add(item.Name.Equals(table.Name, StringComparison.OrdinalIgnoreCase)
                ? item with { MappingOverrides = overrides.ToList() }
                : item);
        }

        return ConfigDocument.MergeV1(current, current with { Tables = tables });
    }

    private static JsonNode? FindCliJsonProperty(JsonObject obj, string name)
    {
        foreach (var pair in obj)
        {
            if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private static string? FindCliJsonPropertyKey(JsonObject obj, string name)
    {
        foreach (var pair in obj)
        {
            if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Key;
            }
        }

        return null;
    }

    // ---------------------------------------------------------------- validation (same rules as Web)

    private static CliMappingProblem CliProblem(string? columnName, string code, string? detail = null,
        string? suggestion = null) =>
        new() { ColumnName = columnName, Code = code, Detail = detail, SuggestionCode = suggestion };

    private static string FirstCliMappingCode(string message)
    {
        var code = message.Split(':', 2)[0].Trim();
        return code.Length == 0 ? MappingResolutionCodes.InvalidDecision : code;
    }

    private static CliMappingValidationResult ValidateCliMappingOverrides(TableSchema schema,
        IReadOnlyList<MappingOverride>? requested, bool forSave, CancellationToken ct)
    {
        var errors = new List<CliMappingProblem>();
        var normalized = new List<MappingOverride>();
        if (requested is null)
        {
            return new CliMappingValidationResult(normalized, errors);
        }

        var columns = schema.Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var raw in requested)
        {
            index++;
            if (raw is null)
            {
                errors.Add(CliProblem(null, MappingResolutionCodes.InvalidCandidate, $"override #{index} is null"));
                continue;
            }

            var columnName = raw.SourceColumn;
            if (string.IsNullOrWhiteSpace(columnName) || !columns.TryGetValue(columnName, out var column))
            {
                errors.Add(CliProblem(columnName, MappingResolutionCodes.UnknownOverrideColumn,
                    "override_column_not_in_schema"));
                continue;
            }

            if (!seen.Add(columnName))
            {
                errors.Add(CliProblem(columnName, MappingResolutionCodes.DuplicateColumn,
                    "duplicate_override_for_column"));
                continue;
            }

            if (raw.FormatVersion != 1)
            {
                errors.Add(CliProblem(columnName, MappingResolutionCodes.InvalidCandidate,
                    "unsupported_override_format_version"));
                continue;
            }

            var reason = string.IsNullOrWhiteSpace(raw.Reason) ? null : raw.Reason.Trim();
            if (reason is { Length: > 1000 })
            {
                errors.Add(CliProblem(columnName, MappingResolutionCodes.InvalidCandidate,
                    "confirmation_reason_too_long"));
                continue;
            }

            var candidate = raw with { SourceColumn = column.Name, Reason = reason };
            if (!string.IsNullOrWhiteSpace(candidate.TargetType))
            {
                if (!DorisTargetTypes.TryParse(candidate.TargetType, out var parsedTarget))
                {
                    errors.Add(CliProblem(columnName, NumericMappingCodes.InvalidTargetType,
                        "target_type_not_in_whitelist"));
                    continue;
                }

                if (parsedTarget.Kind == DorisTargetKind.Decimal)
                {
                    if (candidate.Precision is not null || candidate.Scale is not null)
                    {
                        if (candidate.Precision != parsedTarget.Precision || candidate.Scale != parsedTarget.Scale)
                        {
                            errors.Add(CliProblem(columnName, MappingResolutionCodes.InvalidCandidate,
                                "override_dimensions_must_match_target_type"));
                            continue;
                        }
                    }
                }
                else if (candidate.Precision is not null || candidate.Scale is not null)
                {
                    errors.Add(CliProblem(columnName, MappingResolutionCodes.InvalidCandidate,
                        "override_dimensions_must_be_empty_for_non_decimal_target"));
                    continue;
                }

                candidate = candidate with { TargetType = parsedTarget.Text };
            }
            else
            {
                if (candidate.Precision is not null || candidate.Scale is not null)
                {
                    if (candidate.Precision is null || candidate.Scale is null ||
                        candidate.Precision is < 1 or > 38 || candidate.Scale is < 0 or > 38 ||
                        candidate.Scale > candidate.Precision)
                    {
                        errors.Add(CliProblem(columnName, MappingResolutionCodes.InvalidCandidate,
                            "invalid_decimal_dimensions"));
                        continue;
                    }

                    candidate = candidate with
                    {
                        TargetType = $"DECIMAL({candidate.Precision.Value}, {candidate.Scale.Value})"
                    };
                }
                else
                {
                    errors.Add(CliProblem(columnName, NumericMappingCodes.MissingOverrideTarget,
                        "override_requires_target_or_dimensions"));
                    continue;
                }
            }

            if (forSave)
            {
                DorisTargetTypes.TryParse(candidate.TargetType, out var typed);
                var lossless = NumericMappingDecisionResolver.LosslessDefaultTarget(column);
                var lossyTarget = lossless is null ||
                    !string.Equals(DorisTargetTypes.Key(lossless), typed.Key, StringComparison.Ordinal);
                if (lossyTarget && (!candidate.Confirmed || candidate.Reason is null))
                {
                    errors.Add(CliProblem(columnName, MappingResolutionCodes.ConfirmationRequired,
                        "lossy_override_requires_confirmed_and_reason", "confirm_explicit_lossy_mapping"));
                    continue;
                }

                if (candidate.Confirmed && candidate.Reason is null)
                {
                    errors.Add(CliProblem(columnName, NumericMappingCodes.ConfirmationReasonRequired,
                        "confirmation_reason_required"));
                    continue;
                }

                if (!candidate.Confirmed)
                {
                    errors.Add(CliProblem(columnName, NumericMappingCodes.OverrideNotConfirmed,
                        "override_not_confirmed", "confirm_explicit_mapping"));
                    continue;
                }
            }

            var one = new TableSchema(schema.SchemaName, schema.TableName, [column], schema.Fingerprint);
            MappingResolution oneResolution;
            try
            {
                oneResolution = NumericMappingDecisionResolver.Default.Resolve(one, [candidate], ct).Columns[0];
            }
            catch (ArgumentException ex)
            {
                errors.Add(CliProblem(columnName, MappingResolutionCodes.InvalidCandidate, ex.Message));
                continue;
            }

            if (oneResolution.Status == MappingResolutionStatus.Blocked)
            {
                errors.Add(CliProblem(columnName,
                    oneResolution.BlockerCode ?? MappingResolutionCodes.InvalidCandidate,
                    "override_resolution_blocked", oneResolution.SuggestionCode));
                continue;
            }

            if (oneResolution.Status == MappingResolutionStatus.Decided)
            {
                var decision = oneResolution.Decision;
                if (decision is null)
                {
                    errors.Add(CliProblem(columnName, MappingResolutionCodes.InvalidDecision,
                        "decided_without_decision"));
                    continue;
                }

                if (decision.IsLossy && (!candidate.Confirmed || candidate.Reason is null))
                {
                    errors.Add(CliProblem(columnName, MappingResolutionCodes.ConfirmationRequired,
                        "lossy_mapping_requires_confirmed_and_reason"));
                    continue;
                }

                try
                {
                    candidate = candidate with
                    {
                        TargetType = DdlTypeValidator.ValidateAndNormalize(one, [decision])[0].TargetType
                    };
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add(CliProblem(columnName, FirstCliMappingCode(ex.Message), ex.Message));
                    continue;
                }
            }
            else if (forSave)
            {
                var code = oneResolution.Candidate?.ConfirmationReason ?? oneResolution.SuggestionCode ??
                    MappingResolutionCodes.ConfirmationRequired;
                errors.Add(CliProblem(columnName, code, "override_is_not_confirmed", oneResolution.SuggestionCode));
                continue;
            }

            normalized.Add(candidate);
        }

        normalized.Sort((a, b) => StringComparer.Ordinal.Compare(a.SourceColumn, b.SourceColumn));
        return new CliMappingValidationResult(normalized, errors);
    }

    // ---------------------------------------------------------------- view construction (contract parity with Web)

    private static (List<MappingOverride> Valid, List<CliMappingProblem> Problems) CliMappingDisplayOverrides(
        TableSchema schema, IReadOnlyList<MappingOverride> overrides)
    {
        var names = schema.Columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var valid = new List<MappingOverride>();
        var problems = new List<CliMappingProblem>();
        foreach (var item in overrides)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.SourceColumn) || !names.Contains(item.SourceColumn))
            {
                problems.Add(CliProblem(item?.SourceColumn, MappingResolutionCodes.UnknownOverrideColumn,
                    "override_column_not_in_schema"));
                continue;
            }

            valid.Add(item);
        }

        return (valid, problems);
    }

    private static CliMappingBuildResult BuildCliMappingState(CliCommandContext ctx, TableSchema schema,
        TableSyncConfig table, IReadOnlyList<MappingOverride> persisted, IReadOnlyList<MappingOverride> projected,
        IReadOnlyList<MappingOverride> changesBaseline, string configVersion, MappingImpactSummary? impact,
        string? previousMappingHash, bool? saved, IReadOnlyList<CliMappingProblem> extraProblems,
        CancellationToken ct, bool showChanges, bool forceNotReady = false)
    {
        var problems = new List<CliMappingProblem>(extraProblems);
        var defaultReport = NumericMappingDecisionResolver.Default.Resolve(schema, null, ct);
        MappingResolutionReport baselineReport;
        if (!showChanges || changesBaseline.Count == 0)
        {
            baselineReport = defaultReport;
        }
        else
        {
            try
            {
                baselineReport = NumericMappingDecisionResolver.Default.Resolve(schema, changesBaseline, ct);
            }
            catch (ArgumentException)
            {
                baselineReport = defaultReport;
            }
        }

        var projectedReport = projected.Count == 0
            ? NumericMappingDecisionResolver.Default.Resolve(schema, null, ct)
            : NumericMappingDecisionResolver.Default.Resolve(schema, projected, ct);
        var ready = !forceNotReady && MappingResolutionRules.IsDdlReady(schema, projectedReport);
        string? ddl = null;
        if (ready && problems.Count == 0)
        {
            try
            {
                ddl = DorisSqlWriter.WriteCreateTableDdl(ctx.Config.Doris.Database,
                    table with { MappingOverrides = projected.ToList() }, schema, projectedReport);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException)
            {
                ready = false;
                problems.Add(CliProblem(null, FirstCliMappingCode(ex.Message), TrimCliDetail(ex.Message)));
            }
        }

        var currentByColumn = IndexCliOverrides(persisted);
        var projectedByColumn = IndexCliOverrides(projected);
        var columns = new List<CliMappingColumnView>(schema.Columns.Count);
        for (var i = 0; i < schema.Columns.Count; i++)
        {
            var column = schema.Columns[i];
            var resolution = projectedReport.Columns[i];
            var defaultResolution = defaultReport.Columns[i];
            var baselineResolution = baselineReport.Columns[i];
            currentByColumn.TryGetValue(column.Name, out var currentOverride);
            projectedByColumn.TryGetValue(column.Name, out var projectedOverride);
            var changed = showChanges &&
                CliMappingColumnChanged(baselineResolution, resolution, currentOverride, projectedOverride);
            columns.Add(BuildCliMappingColumn(column, resolution, defaultResolution, currentOverride,
                projectedOverride, changed));
        }

        var blockers = new List<CliMappingBlockerView>();
        for (var i = 0; i < schema.Columns.Count; i++)
        {
            var resolution = projectedReport.Columns[i];
            if (resolution.Status == MappingResolutionStatus.Decided)
            {
                continue;
            }

            blockers.Add(new CliMappingBlockerView
            {
                ColumnName = schema.Columns[i].Name,
                Status = CliMappingStatusText(resolution.Status),
                BlockerCode = resolution.BlockerCode,
                SuggestionCode = resolution.SuggestionCode,
                ReasonCode = resolution.Candidate?.ConfirmationReason ?? resolution.SuggestionCode,
                CandidateTargetType = resolution.Candidate?.TargetType
            });
        }

        var changes = new List<MappingColumnChange>();
        if (showChanges && baselineReport.Columns.Count == schema.Columns.Count &&
            projectedReport.Columns.Count == schema.Columns.Count)
        {
            for (var i = 0; i < schema.Columns.Count; i++)
            {
                var name = schema.Columns[i].Name;
                currentByColumn.TryGetValue(name, out var currentOverride);
                projectedByColumn.TryGetValue(name, out var projectedOverride);
                var oldResolution = baselineReport.Columns[i];
                var newResolution = projectedReport.Columns[i];
                if (!CliMappingColumnChanged(oldResolution, newResolution, currentOverride, projectedOverride))
                {
                    continue;
                }

                var oldTarget = CliEffectiveTarget(oldResolution);
                var newTarget = CliEffectiveTarget(newResolution);
                var (oldPrecision, oldScale) = CliTargetDimensions(oldTarget, currentOverride);
                var (newPrecision, newScale) = CliTargetDimensions(newTarget, projectedOverride);
                changes.Add(new MappingColumnChange
                {
                    SourceColumn = name,
                    CurrentTargetType = oldTarget,
                    ProjectedTargetType = newTarget,
                    CurrentPrecision = oldPrecision,
                    ProjectedPrecision = newPrecision,
                    CurrentScale = oldScale,
                    ProjectedScale = newScale,
                    CurrentConfirmed = currentOverride?.Confirmed ??
                        oldResolution.Decision?.RuleSource == MappingRuleSource.Confirmed,
                    ProjectedConfirmed = projectedOverride?.Confirmed ??
                        newResolution.Decision?.RuleSource == MappingRuleSource.Confirmed,
                    CurrentRuleSource = oldResolution.Decision?.RuleSource ?? oldResolution.Candidate?.RuleSource,
                    ProjectedRuleSource = newResolution.Decision?.RuleSource ?? newResolution.Candidate?.RuleSource,
                    IsLossy = newResolution.Decision?.IsLossy ?? newResolution.Candidate?.IsLossy,
                    WarningCode = newResolution.Status switch
                    {
                        MappingResolutionStatus.NeedsConfirmation => "mapping_requires_confirmation",
                        MappingResolutionStatus.Blocked => "mapping_blocked",
                        _ => null
                    },
                    BlockerCode = newResolution.Status == MappingResolutionStatus.Blocked
                        ? newResolution.BlockerCode
                        : newResolution.Status == MappingResolutionStatus.NeedsConfirmation
                            ? newResolution.Candidate?.ConfirmationReason ?? newResolution.SuggestionCode
                            : null
                });
            }
        }

        string mappingHash = "";
        try
        {
            mappingHash = TablePlan.Create(ctx.Config, table with { MappingOverrides = projected.ToList() }).MappingHash;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            mappingHash = string.Empty;
        }

        var view = new CliMappingStateView
        {
            TableName = table.Name,
            PipelineId = string.IsNullOrWhiteSpace(table.PipelineId) ? table.Name : table.PipelineId,
            ProjectName = ctx.Config.ProjectName,
            SourceName = table.SourceName,
            SourceSchema = table.SourceSchema,
            SourceTable = table.SourceTable,
            TargetTable = table.TargetTable,
            SchemaFingerprint = schema.Fingerprint,
            ConfigVersion = configVersion,
            CatalogVersion = ctx.Registry.CatalogVersion,
            CanEdit = true,
            FormatVersion = ctx.Config.DocumentV2 is null ? 1 : 2,
            MappingHash = mappingHash,
            IsDdlReady = ready && problems.Count == 0,
            DdlPreview = problems.Count == 0 ? ddl : null,
            Blockers = blockers,
            Overrides = projected,
            Columns = columns,
            Impact = impact,
            Changes = showChanges ? changes : null,
            Errors = problems.Count > 0 ? problems : null,
            Saved = saved,
            PreviousMappingHash = previousMappingHash
        };
        return new CliMappingBuildResult(view, problems);
    }

    private static Dictionary<string, MappingOverride> IndexCliOverrides(IReadOnlyList<MappingOverride> overrides)
    {
        var map = new Dictionary<string, MappingOverride>(StringComparer.Ordinal);
        foreach (var item in overrides)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.SourceColumn))
            {
                continue;
            }

            map.TryAdd(item.SourceColumn, item);
        }

        return map;
    }

    private static string CliMappingStatusText(MappingResolutionStatus? status) => status switch
    {
        MappingResolutionStatus.Decided => nameof(MappingResolutionStatus.Decided),
        MappingResolutionStatus.NeedsConfirmation => nameof(MappingResolutionStatus.NeedsConfirmation),
        _ => nameof(MappingResolutionStatus.Blocked)
    };

    private static string? CliEffectiveTarget(MappingResolution resolution) =>
        resolution.Decision?.TargetType ?? resolution.Candidate?.TargetType;

    private static bool CliMappingColumnChanged(MappingResolution before, MappingResolution after,
        MappingOverride? beforeOverride, MappingOverride? afterOverride)
    {
        if (!string.Equals(CliEffectiveTarget(before), CliEffectiveTarget(after), StringComparison.Ordinal))
        {
            return true;
        }

        if (before.Status != after.Status)
        {
            return true;
        }

        if ((before.Decision?.RuleSource ?? before.Candidate?.RuleSource) !=
            (after.Decision?.RuleSource ?? after.Candidate?.RuleSource))
        {
            return true;
        }

        if ((before.Decision?.IsLossy ?? before.Candidate?.IsLossy) !=
            (after.Decision?.IsLossy ?? after.Candidate?.IsLossy))
        {
            return true;
        }

        if (!string.Equals(before.Decision?.ConfirmationReason ?? before.Candidate?.ConfirmationReason,
                after.Decision?.ConfirmationReason ?? after.Candidate?.ConfirmationReason, StringComparison.Ordinal))
        {
            return true;
        }

        return !Equals(beforeOverride, afterOverride);
    }

    private static (int? Precision, int? Scale) CliTargetDimensions(string? targetText, MappingOverride? item)
    {
        if (item is not null && (item.Precision is not null || item.Scale is not null))
        {
            return (item.Precision, item.Scale);
        }

        if (targetText is not null && DorisTargetTypes.TryParse(targetText, out var target) &&
            target.Kind == DorisTargetKind.Decimal)
        {
            return (target.Precision, target.Scale);
        }

        return (null, null);
    }

    private static CliMappingColumnView BuildCliMappingColumn(ColumnSchema column, MappingResolution resolution,
        MappingResolution defaultResolution, MappingOverride? currentOverride, MappingOverride? projectedOverride,
        bool changed)
    {
        var decision = resolution.Decision;
        var candidate = resolution.Candidate;
        var defaultDecision = defaultResolution.Decision;
        var defaultCandidate = defaultResolution.Candidate;
        return new CliMappingColumnView
        {
            ColumnName = column.Name,
            NativeType = column.NativeType,
            CanonicalType = column.CanonicalType.ToString(),
            TargetCanonicalType = decision?.TargetCanonicalType?.ToString(),
            SourcePrecision = column.Precision,
            SourceScale = column.Scale,
            MaxLength = column.MaxLength,
            Nullable = column.Nullable,
            IsPrimaryKey = column.IsPrimaryKey,
            Status = CliMappingStatusText(resolution.Status),
            Candidate = candidate is null
                ? null
                : new CliMappingCandidateView
                {
                    TargetType = candidate.TargetType,
                    Precision = candidate.Precision,
                    Scale = candidate.Scale,
                    RuleSource = candidate.RuleSource.ToString(),
                    IsLossy = candidate.IsLossy,
                    ReasonCode = candidate.ConfirmationReason
                },
            Decision = decision is null
                ? null
                : new CliMappingDecisionView
                {
                    TargetType = decision.TargetType,
                    Precision = decision.Precision,
                    Scale = decision.Scale,
                    RuleSource = decision.RuleSource.ToString(),
                    IsLossy = decision.IsLossy,
                    ConfirmationReason = decision.ConfirmationReason,
                    Fingerprint = decision.Fingerprint,
                    TargetCanonicalType = decision.TargetCanonicalType?.ToString()
                },
            RuleSource = decision?.RuleSource.ToString() ?? candidate?.RuleSource.ToString(),
            IsLossy = decision?.IsLossy ?? candidate?.IsLossy,
            BlockerCode = resolution.BlockerCode,
            SuggestionCode = resolution.SuggestionCode,
            ReasonCode = candidate?.ConfirmationReason,
            ConfirmationReason = decision?.ConfirmationReason,
            DefaultTargetType = defaultDecision?.TargetType ?? defaultCandidate?.TargetType,
            DefaultStatus = CliMappingStatusText(defaultResolution.Status),
            CurrentOverride = currentOverride,
            ProjectedOverride = projectedOverride,
            Overridden = projectedOverride is not null,
            Changed = changed
        };
    }

    private static string TrimCliDetail(string detail) => detail.Length <= 600 ? detail : detail[..600];

    // ---------------------------------------------------------------- impact summary

    private static async Task<MappingImpactSummary?> MappingCliImpactSafeAsync(IStateStore state,
        LetheWakeConfig cfg, TableSyncConfig table, IReadOnlyList<MappingOverride> currentOverrides,
        IReadOnlyList<MappingOverride> projectedOverrides, CancellationToken ct)
    {
        try
        {
            return await MappingCliImpactAsync(state, cfg, table, currentOverrides, projectedOverrides, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<MappingImpactSummary> MappingCliImpactAsync(IStateStore state, LetheWakeConfig cfg,
        TableSyncConfig table, IReadOnlyList<MappingOverride> currentOverrides,
        IReadOnlyList<MappingOverride> projectedOverrides, CancellationToken ct)
    {
        var currentPlan = TablePlan.Create(cfg, table with { MappingOverrides = currentOverrides.ToList() });
        var projectedPlan = TablePlan.Create(cfg, table with { MappingOverrides = projectedOverrides.ToList() });
        await state.InitializeAsync(ct);
        var hasWatermark = await state.GetWatermarkAsync(cfg.ProjectName, table.Name, ct) is not null;
        var openBatches = 0;
        var pending = 0;
        var recovery = state as IRecoveryStore;
        if (recovery is not null)
        {
            if (await recovery.GetCheckpointAsync(currentPlan.Identity, ct) is not null)
            {
                hasWatermark = true;
            }

            var checkpoints = await recovery.ListCheckpointsAsync(cfg.ProjectName, ct);
            if (checkpoints.Any(c =>
                    c.Name.Equals(table.Name, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrWhiteSpace(c.PipelineId) &&
                     c.PipelineId.Equals(currentPlan.PipelineId, StringComparison.Ordinal))))
            {
                hasWatermark = true;
            }
        }

        if (state is IRecoveryInventory inventory)
        {
            foreach (var item in await inventory.ListOpenWorkAsync(cfg.ProjectName, ct))
            {
                var samePipeline = !string.IsNullOrWhiteSpace(item.PipelineId) &&
                    item.PipelineId.Equals(currentPlan.PipelineId, StringComparison.Ordinal);
                var sameTarget = string.Equals(item.TargetKey, currentPlan.TargetKey, StringComparison.Ordinal);
                var sameMapping = string.Equals(item.MappingHash, currentPlan.MappingHash, StringComparison.Ordinal);
                if (!samePipeline && !sameTarget && !sameMapping)
                {
                    continue;
                }

                if (string.Equals(item.Kind, "Batch", StringComparison.OrdinalIgnoreCase))
                {
                    openBatches++;
                }
                else
                {
                    pending++;
                }
            }
        }
        else if (recovery is not null)
        {
            openBatches = (await recovery.GetOpenBatchesAsync(currentPlan.Identity, ct)).Count;
            pending = (await recovery.GetPendingAsync(currentPlan.Identity, ct)).Count;
        }

        var willChange = !string.Equals(currentPlan.MappingHash, projectedPlan.MappingHash, StringComparison.Ordinal);
        return new MappingImpactSummary
        {
            HasExistingWatermark = hasWatermark,
            OpenBatchCount = openBatches,
            PendingOperationCount = pending,
            MappingHashWillChange = willChange,
            CurrentMappingHash = currentPlan.MappingHash,
            ProjectedMappingHash = projectedPlan.MappingHash,
            WarningCode = willChange
                ? "mapping_hash_will_change"
                : openBatches + pending > 0 ? "mapping_has_unfinished_work" : null
        };
    }

    // ---------------------------------------------------------------- output

    private static void WriteCliMappingJson(CliMappingStateView view) =>
        Console.WriteLine(JsonSerializer.Serialize(view, s_mappingCliJson));

    private static void PrintCliMappingProblems(CliCommandContext ctx, IReadOnlyList<CliMappingProblem> problems)
    {
        foreach (var problem in problems)
        {
            Console.Error.WriteLine(Messages.Format(ctx.Language, "w3.mapping.cli.invalid",
                problem.ColumnName ?? "-", problem.Code, problem.Detail ?? ""));
        }
    }

    private static void PrintCliMappingText(CliCommandContext ctx, CliMappingStateView view, bool inspect)
    {
        var lang = ctx.Language;
        var yes = Messages.Get(lang, "w3.mapping.impact.yes");
        var no = Messages.Get(lang, "w3.mapping.impact.no");
        Console.WriteLine(Messages.Format(lang, "w3.mapping.cli.title", view.TableName, view.PipelineId ?? "-",
            view.FormatVersion));
        Console.WriteLine(Messages.Format(lang, "w3.mapping.cli.meta", view.SchemaFingerprint, view.ConfigVersion,
            view.CatalogVersion));
        if (view.Impact is { } impact)
        {
            Console.WriteLine(Messages.Format(lang, "w3.mapping.cli.impact",
                impact.HasExistingWatermark ? yes : no, impact.OpenBatchCount, impact.PendingOperationCount,
                impact.MappingHashWillChange ? yes : no));
            Console.WriteLine(Messages.Format(lang, "w3.mapping.cli.impactHash",
                impact.CurrentMappingHash ?? "-", impact.ProjectedMappingHash ?? "-"));
        }

        if (view.Overrides.Count > 0)
        {
            Console.WriteLine(Messages.Format(lang, "w3.mapping.cli.overridesTitle", view.Overrides.Count));
            foreach (var item in view.Overrides)
            {
                Console.WriteLine(Messages.Format(lang, "w3.mapping.cli.overrideEntry", item.SourceColumn,
                    item.TargetType ?? "-", item.Confirmed ? yes : no, item.Reason ?? "-"));
            }
        }

        Console.WriteLine(Messages.Format(lang, "w3.mapping.cli.columnsTitle", view.Columns.Count));
        foreach (var column in view.Columns)
        {
            var precision = column.SourcePrecision?.ToString() ?? Messages.Get(lang, "w3.mapping.unstated");
            var scale = column.SourceScale?.ToString() ?? Messages.Get(lang, "w3.mapping.unstated");
            var target = column.Decision?.TargetType ?? column.Candidate?.TargetType ?? "-";
            var lossy = column.IsLossy is { } flag ? (flag ? yes : no) : no;
            Console.WriteLine(Messages.Format(lang, "w3.mapping.cli.column", column.ColumnName, column.Status,
                column.NativeType, precision, scale, target, column.RuleSource ?? "-", lossy,
                column.BlockerCode is null ? "" : $" {column.BlockerCode}"));
            if (column.ReasonCode is not null || column.ConfirmationReason is not null)
            {
                Console.WriteLine(Messages.Format(lang, "w3.mapping.cli.columnDetail",
                    column.ReasonCode ?? column.ConfirmationReason, column.SuggestionCode ?? "-", ""));
            }
        }

        Console.WriteLine(view.Blockers.Count == 0
            ? Messages.Get(lang, "w3.mapping.cli.noBlockers")
            : Messages.Format(lang, "w3.mapping.cli.blockersTitle", view.Blockers.Count));
        foreach (var blocker in view.Blockers)
        {
            Console.WriteLine(Messages.Format(lang, "w3.mapping.cli.blocker", blocker.ColumnName, blocker.Status,
                blocker.BlockerCode ?? "-", blocker.ReasonCode ?? "-", blocker.SuggestionCode ?? "-"));
        }

        if (view.Changes is { Count: > 0 } changes)
        {
            Console.WriteLine(Messages.Format(lang, "w3.mapping.cli.changesTitle", changes.Count));
            foreach (var change in changes)
            {
                Console.WriteLine(Messages.Format(lang, "w3.mapping.cli.change", change.SourceColumn,
                    change.CurrentTargetType ?? "-", change.CurrentRuleSource?.ToString() ?? "-",
                    change.ProjectedTargetType ?? "-", change.ProjectedRuleSource?.ToString() ?? "-",
                    change.IsLossy == true ? yes : no, change.WarningCode ?? "-", change.BlockerCode ?? "-"));
            }
        }
        else if (view.Saved is not null)
        {
            Console.WriteLine(Messages.Get(lang, "w3.mapping.cli.changesNone"));
        }

        Console.WriteLine(view.IsDdlReady
            ? Messages.Get(lang, "w3.mapping.cli.ddlReady")
            : Messages.Format(lang, "w3.mapping.cli.ddlBlocked", view.Blockers.Count));
        Console.WriteLine(Messages.Get(lang, "w3.mapping.cli.ddlTitle"));
        Console.WriteLine(view.DdlPreview ?? Messages.Get(lang, "w3.mapping.cli.ddlEmpty"));

        if (view.Errors is { Count: > 0 } errors)
        {
            PrintCliMappingProblems(ctx, errors);
        }

        if (view.Saved == true)
        {
            Console.WriteLine(Messages.Format(lang, "w3.mapping.cli.saved", view.TableName, view.ConfigVersion,
                view.MappingHash));
        }
        else if (inspect)
        {
            Console.WriteLine(Messages.Get(lang, "w3.mapping.cli.inspectTitle"));
        }
        else
        {
            Console.WriteLine(Messages.Get(lang, "w3.mapping.cli.previewTitle"));
        }
    }
}
