using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Plugins;
using LetheWake.Core.Recovery;

namespace LetheWake.Core.Planning;

/// <summary>
/// Inputs for the one unified pre-sync gate. Every reference belongs to the same frozen execution
/// snapshot: <see cref="Input"/> is the resolved source-side table and <see cref="Output"/> is the
/// final target table after the transform projection. A caller never hands over an ad-hoc boolean
/// "ready" flag; the report below is the single authority for whether the operation may proceed.
/// </summary>
public sealed record SyncExecutionGateRequest
{
    public required LetheWakeConfig Config { get; init; }
    public required TableSyncConfig Input { get; init; }
    public required TableSyncConfig Output { get; init; }
    public TableSchema? SourceSchema { get; init; }
    public TableSchema? OutputSchema { get; init; }
    public required ExecutionPlanBinding TrustedBinding { get; init; }
    public string? PlanBinding { get; init; }
    public required IProvider Provider { get; init; }
    public SourceCapabilityFacts? SourceCapabilityFacts { get; init; }
    public required IRecoveryStore Journal { get; init; }
    public required PreflightOperation Operation { get; init; }
    public bool SourceIsExternal { get; init; }
    public string? ConfigVersion { get; init; }
    public string? ActiveTemporaryPartition { get; init; }
    public string? ActiveOperationId { get; init; }
    public DateOnly? TargetPartitionDay { get; init; }
    public RecoveryOperationKind? RecoveryOperationOverride { get; init; }
    public bool SkipSourceStrategy { get; init; }
}

/// <summary>
/// Composes the recovery operation gate (02), the optional target readiness probe (03), the source
/// strategy advisor (06) and the preflight aggregator (01) into one <see cref="PreflightReport"/>.
/// All independent checks are collected in a fixed order (recovery, target, strategy) and are never
/// merged or swallowed. No method writes to a target, creates a table, sends a Stream Load PUT,
/// initializes a watermark or opens a SQLite write transaction.
/// </summary>
/// <remarks>
/// <see cref="EvaluateAsync"/> returns the complete diagnostic report used by read-only preflight
/// callers (CLI, Web, schedulers). <see cref="EvaluateBeforeSyncAsync"/> is the execution-point gate
/// for a real <c>SyncFull</c>/<c>SyncIncremental</c> run. The runtime view only keeps a source-side
/// blocking bit for explicitly confirmed defects and an explicitly unobserved Oracle MLOG
/// incremental capability. Unknown/legacy evidence (for example an old plugin without a capability
/// probe, a missing primary key in a legacy full snapshot, or unproven time semantics) stays visible
/// as a non-blocking finding instead of rejecting previously valid runs.
/// Target readiness is never weakened: missing/unreadable/denied/permission-failed targets remain
/// blocking for write operations even at runtime.
/// <see cref="EvaluateBeforeOperationAsync"/> is the shared execution-point gate for any defined
/// operation (sync, inspection/auto-heal, partition rebuild and guarded target creation). It keeps
/// recovery and target readiness authoritative and can omit unrelated source strategy diagnostics
/// when the caller explicitly requests that via <see cref="SyncExecutionGateRequest.SkipSourceStrategy"/>.
/// </remarks>
public static class SyncExecutionGate
{
    private static readonly HashSet<string> s_confirmedRuntimeSourceBlockers = new(StringComparer.Ordinal)
    {
        StrategyAdvisor.NumericMappingUnresolvedCode,
        StrategyAdvisor.MlogSequenceColumnMissingCode,
        StrategyAdvisor.MlogSharedNotDedicatedCode,
        StrategyAdvisor.MlogCoverageUnobservableCode,
        StrategyAdvisor.MlogUnclosedSequenceGapsCode,
        StrategyAdvisor.SourcePermissionDeniedCode,
        StrategyAdvisor.SourceReadOnlyCode,
        StrategyAdvisor.SourceTimeInFutureCode,
        StrategyAdvisor.SourceBoundaryUnavailableCode,
        StrategyAdvisor.UpdateTimeColumnMissingCode,
        StrategyAdvisor.UpdateTimeColumnNotFoundCode,
        StrategyAdvisor.StrategyDeleteCaptureUnsupportedCode
    };

    /// <summary>
    /// Complete read-only preflight report for any <see cref="PreflightOperation"/>. Read-only
    /// inspection and recovery verification operations never receive a blocking recovery/target/source
    /// item, while all independent findings stay visible.
    /// </summary>
    public static async Task<PreflightReport> EvaluateAsync(
        SyncExecutionGateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await EvaluateCoreAsync(request, runtimeCompatibility: false, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Execution-point gate for a real <c>SyncFull</c>/<c>SyncIncremental</c> run. It must be called
    /// while the execution lease is held, after the read-only schema/compression/MLOG admission checks
    /// and strictly before the first business source read, PUT, watermark initialization or refresh.
    /// The caller aborts immediately when <see cref="PreflightReport.IsBlocked"/> is true.
    /// </summary>
    public static async Task<PreflightReport> EvaluateBeforeSyncAsync(
        SyncExecutionGateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Operation is not (PreflightOperation.SyncFull or PreflightOperation.SyncIncremental))
        {
            throw new ArgumentOutOfRangeException(
                nameof(request), "runtime preflight is only valid for SyncFull or SyncIncremental");
        }

        return await EvaluateCoreAsync(request, runtimeCompatibility: true, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Shared execution-point gate for any defined <see cref="PreflightOperation"/> that is called
    /// while the caller holds the relevant execution lease. It never acquires a lock, opens a SQLite
    /// write transaction or swallows an independent recovery/target check. Runtime source compatibility
    /// applies to <see cref="PreflightOperation.SyncFull"/>,
    /// <see cref="PreflightOperation.SyncIncremental"/> and <see cref="PreflightOperation.ScheduledSync"/>.
    /// </summary>
    public static async Task<PreflightReport> EvaluateBeforeOperationAsync(
        SyncExecutionGateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Operation))
        {
            throw new ArgumentOutOfRangeException(
                nameof(request), request.Operation, "preflight operation is not defined");
        }

        var runtimeCompatibility = request.Operation is PreflightOperation.SyncFull or
            PreflightOperation.SyncIncremental or
            PreflightOperation.ScheduledSync;
        return await EvaluateCoreAsync(request, runtimeCompatibility, ct).ConfigureAwait(false);
    }

    private static async Task<PreflightReport> EvaluateCoreAsync(
        SyncExecutionGateRequest request, bool runtimeCompatibility, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var checks = new List<PreflightCheckItem>();

        // (a) Recovery operation gate: the trusted snapshot binding and the current binding hash are
        // both authoritative. SyncWrite allows a verified main-table resume batch and blocks UNKNOWN,
        // visible count mismatch, binding conflicts and other mappings' unfinished work on the same target.
        var recoveryKind = request.RecoveryOperationOverride ?? RecoveryKindFor(request.Operation);
        var recovery = await RecoveryOperationGate.EvaluateAsync(
            request.Journal,
            new RecoveryOperationGateRequest
            {
                Identity = request.TrustedBinding.Plan.Identity,
                TrustedBinding = request.TrustedBinding,
                Operation = recoveryKind,
                ActiveTemporaryPartition = request.ActiveTemporaryPartition,
                ActiveOperationId = request.ActiveOperationId,
                TargetPartitionDay = request.TargetPartitionDay
            },
            request.PlanBinding,
            ct).ConfigureAwait(false);

        if (recovery.BlockerCode is not null || !recovery.Allowed)
        {
            var code = recovery.BlockerCode ?? RecoveryOperationGateCodes.UnresolvedBatches;
            checks.Add(new PreflightCheckItem
            {
                Code = code,
                Category = "recovery",
                Status = PreflightCheckStatus.Unsatisfied,
                BlocksOperation = !recovery.Allowed,
                EvidenceSource = "sqlite_recovery_ledger",
                NextStepCode = PreflightEvaluator.NextStepKeyPrefix + code,
                Detail = "reason=" + code
            });
        }

        // (b) Target readiness: probe the final projected output table with the final output schema.
        // Old plugins and in-memory doubles without the optional probe stay NotChecked (legacy-safe);
        // every explicit probe failure maps through the 01 evaluator without swallowing any finding.
        var targetSupportsProbe = request.Provider is BuiltInTarget builtIn &&
                                  builtIn.Adapter is ITargetReadinessProbe;
        TargetReadinessFacts? targetFacts = null;
        if (targetSupportsProbe)
        {
            targetFacts = await IBatchTarget.ProbeReadinessAsync(
                request.Config,
                request.Output,
                request.OutputSchema,
                request.Provider,
                ct).ConfigureAwait(false);
        }

        checks.AddRange(PreflightEvaluator.FromTargetReadiness(
            request.Operation, targetFacts, targetSupportsProbe));

        // (c) Source strategy and exact numeric mapping advice. The complete advisor output is kept;
        // runtime execution only narrows the blocking bit of unproven/legacy diagnostics. Callers
        // whose operation has no source-side work may skip this independent advisor explicitly.
        if (!request.SkipSourceStrategy)
        {
            IReadOnlyList<PreflightCheckItem> strategyChecks = StrategyAdvisor.Evaluate(
                request.Input,
                request.SourceSchema,
                request.SourceCapabilityFacts,
                request.Operation);
            if (runtimeCompatibility)
            {
                strategyChecks = ApplyRuntimeCompatibility(request, strategyChecks);
            }

            checks.AddRange(strategyChecks);
            if (!runtimeCompatibility && request.Input.IncrementalStrategy == IncrementalStrategy.UpdateTime &&
                request.Operation is PreflightOperation.SyncIncremental or PreflightOperation.ScheduledSync &&
                request.SourceSchema?.Columns.FirstOrDefault(c => c.Name.Equals(request.Input.UpdateTimeColumn,
                    StringComparison.OrdinalIgnoreCase)) is { Nullable: true } timestamp)
            {
                checks.Add(new PreflightCheckItem
                {
                    Code = "nullable_update_time", Category = "strategy", Status = PreflightCheckStatus.NotChecked,
                    EvidenceSource = "source_schema_and_strategy_config", AffectedColumns = [timestamp.Name],
                    BlocksOperation = false, NextStepCode = "compare_all_rows"
                });
            }
        }

        var context = new PreflightEvaluationContext
        {
            Operation = request.Operation,
            ProjectName = request.TrustedBinding.Plan.Identity.ProjectName,
            TableName = request.Input.Name,
            TargetTable = request.Output.TargetTable,
            PipelineId = request.TrustedBinding.Plan.Identity.PipelineId,
            MappingHash = request.TrustedBinding.Plan.MappingHash,
            SourceProviderId = PlanCompiler.SourceId(request.Config, request.Input),
            TargetProviderId = PlanCompiler.TargetId(request.Config, request.Output),
            ConfigVersion = request.ConfigVersion
        };

        return PreflightEvaluator.Evaluate(context, checks);
    }

    private static RecoveryOperationKind RecoveryKindFor(PreflightOperation operation) => operation switch
    {
        PreflightOperation.SyncFull or
        PreflightOperation.SyncIncremental or
        PreflightOperation.ScheduledSync => RecoveryOperationKind.SyncWrite,
        PreflightOperation.InspectReadOnly => RecoveryOperationKind.InspectReadOnly,
        PreflightOperation.RecoveryVerify => RecoveryOperationKind.RecoveryVerify,
        PreflightOperation.InspectAutoHeal or
        PreflightOperation.RebuildPartition or
        PreflightOperation.CreateTarget => RecoveryOperationKind.PartitionRebuild,
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };

    private static IReadOnlyList<PreflightCheckItem> ApplyRuntimeCompatibility(
        SyncExecutionGateRequest request, IReadOnlyList<PreflightCheckItem> checks)
    {
        if (checks.Count == 0)
        {
            return checks;
        }

        var strategy = request.Input.StrategyId ?? request.Input.IncrementalStrategy.ToString();
        var isUpdateTimeStrategy = string.Equals(strategy, "UpdateTime", StringComparison.OrdinalIgnoreCase);
        var unobservedMlog = request.Input.IncrementalStrategy == IncrementalStrategy.OracleMlog &&
            (request.Operation is PreflightOperation.SyncIncremental or PreflightOperation.ScheduledSync) &&
            request.SourceCapabilityFacts is { } facts && StrategyAdvisor.IsUnobserved(facts);
        var adjusted = new List<PreflightCheckItem>(checks.Count);
        foreach (var check in checks)
        {
            var confirmed = !request.SourceIsExternal && IsConfirmedRuntimeDefect(check, isUpdateTimeStrategy);
            var keepBlock = check.BlocksOperation && (confirmed ||
                unobservedMlog && check.Code == StrategyAdvisor.SourceCapabilityUnobservedCode);
            adjusted.Add(keepBlock == check.BlocksOperation ? check : check with { BlocksOperation = keepBlock });
        }

        return adjusted.ToArray();
    }

    private static bool IsConfirmedRuntimeDefect(PreflightCheckItem check, bool isUpdateTimeStrategy)
    {
        if (check.Category is not ("source" or "mapping" or "strategy"))
        {
            return false;
        }

        if (!s_confirmedRuntimeSourceBlockers.Contains(check.Code))
        {
            return false;
        }

        if (check.Code is StrategyAdvisor.UpdateTimeColumnMissingCode or
            StrategyAdvisor.UpdateTimeColumnNotFoundCode)
        {
            return isUpdateTimeStrategy;
        }

        return true;
    }
}
