using System.Text;
using LetheWake.Core.Planning;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Pipeline;
using LetheWake.Core.Reconciliation;
using LetheWake.Core.Recovery;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Plugins;
using LetheWake.Core.Transforms;
using LetheWake.Core.Translation;

namespace LetheWake.Core;

public sealed partial class SyncEngineService : ISyncEngineService
{
    private readonly IConnectorRegistry _registry;
    private IDorisSink _dorisSink => (_registry.Resolve("sink", BuiltInIds.Doris) as BuiltInTarget)?.Adapter
        ?? throw new InvalidOperationException("plugin_capability_unsupported: doris");
    private readonly IStateStore _stateStore;
    private readonly IAlertNotifier? _alertNotifier;
    private readonly IProgressSink? _progress;
    private readonly IDiagnosticLog? _diagnosticLog;
    private IRunDiagnosticsCollector? _runDiagnostics;

    public SyncEngineService(IEnumerable<ISourceAdapter> sources, IDorisSink dorisSink, IStateStore stateStore,
        IAlertNotifier? alertNotifier = null, IDiagnosticLog? diagnosticLog = null, IProgressSink? progress = null)
        : this(ConnectorRegistry.Create(sources, dorisSink), stateStore, alertNotifier, diagnosticLog, progress,
            runDiagnostics: null)
    {
    }

    public SyncEngineService(IConnectorRegistry registry, IStateStore stateStore,
        IAlertNotifier? alertNotifier = null, IDiagnosticLog? diagnosticLog = null, IProgressSink? progress = null)
        : this(registry, stateStore, alertNotifier, diagnosticLog, progress, runDiagnostics: null)
    {
    }

    public SyncEngineService(IEnumerable<ISourceAdapter> sources, IDorisSink dorisSink, IStateStore stateStore,
        IAlertNotifier? alertNotifier, IDiagnosticLog? diagnosticLog, IProgressSink? progress,
        IRunDiagnosticsCollector? runDiagnostics)
        : this(ConnectorRegistry.Create(sources, dorisSink), stateStore, alertNotifier, diagnosticLog, progress,
            runDiagnostics)
    {
    }

    public SyncEngineService(IConnectorRegistry registry, IStateStore stateStore,
        IAlertNotifier? alertNotifier, IDiagnosticLog? diagnosticLog, IProgressSink? progress,
        IRunDiagnosticsCollector? runDiagnostics)
    {
        _registry = registry;
        _stateStore = stateStore;
        _alertNotifier = alertNotifier;
        _diagnosticLog = diagnosticLog;
        _progress = progress;
        _runDiagnostics = runDiagnostics;
    }

    /// <summary>The optional W3 run diagnostics collector currently attached (read-only).</summary>
    public IRunDiagnosticsCollector? RunDiagnostics => _runDiagnostics;

    /// <summary>
    /// Attaches the optional W3 diagnostics collector when none is attached yet. Passing null is a
    /// no-op, so an existing explicitly injected collector is never cleared by host registration.
    /// </summary>
    public void AttachRunDiagnostics(IRunDiagnosticsCollector? collector)
    {
        if (collector is not null && _runDiagnostics is null)
        {
            _runDiagnostics = collector;
        }
    }

    public async Task<TableSchema> DescribeTableAsync(LetheWakeConfig config, TableSyncConfig table, CancellationToken ct)
    {
        try
        {
            if (config.DocumentV2 is not null) PlanCompiler.Require(config, table, _registry, "describe");
            await using var source = new SourceReader(config, table, _registry);
            return await source.DescribeAsync(table, ct);
        }
        catch (Exception ex) when (config.DocumentV2 is not null && ex is not OperationCanceledException)
        {
            throw PluginFailure.ForReport(config, table, ex);
        }
    }

    public async Task<PreviewReport> PreviewTableAsync(LetheWakeConfig config, TableSyncConfig table,
        int limit, CancellationToken ct)
    {
        try
        {
            return await PreviewCoreAsync(config, table, limit, ct);
        }
        catch (Exception ex) when (config.DocumentV2 is not null && ex is not OperationCanceledException)
        {
            throw PluginFailure.ForReport(config, table, ex);
        }
    }

    /// <summary>
    /// W2-05: read-only unified preflight for CLI, Web and scheduler callers. The configuration and
    /// table are frozen exactly like a real run; source metadata, the optional source capability
    /// facts, the target readiness probe and the recovery ledger are then read without creating or
    /// modifying a target table, sending a Stream Load PUT or initializing/advancing a watermark.
    /// The returned <see cref="PreflightReport"/> is produced by the same gate used by the runtime
    /// execution path; this method never performs the blocked operation.
    /// </summary>
    public async Task<PreflightReport> PreflightAsync(LetheWakeConfig config, TableSyncConfig table,
        PreflightOperation operation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(table);
        if (!Enum.IsDefined(operation)) throw new ArgumentOutOfRangeException(nameof(operation));
        ct.ThrowIfCancellationRequested();

        var context = ExecutionBindingFactory.CreateContext(config, table);
        var frozenConfig = context.GetFrozenConfig();
        var frozenTable = context.GetFrozenTable();
        var trusted = context.Binding;

        // Local SQLite schema bootstrap only (idempotent). No checkpoint, watermark or history row is
        // initialized or advanced, and nothing is written to the source or target database.
        await _stateStore.InitializeAsync(ct);

        await using var source = new SourceReader(frozenConfig, frozenTable, _registry);
        source.ValidateCapabilities();
        var (input, sourceSchema) = await ResolveAndVerifySchemaAsync(source, frozenTable, null, ct,
            forceDescribe: true);
        var provider = _registry.Resolve("sink", PlanCompiler.TargetId(frozenConfig, frozenTable));
        using var transforms = PlanCompiler.CompileChain(input, sourceSchema, _registry, source.Provider, provider);
        var output = transforms?.OutputTable ?? input;
        var outputSchema = transforms?.OutputSchema ?? sourceSchema;
        var binding = PlanCompiler.Binding(frozenConfig, input, _registry, transforms?.OutputSchema.Fingerprint);

        SourceCapabilityFacts? capabilityFacts = null;
        if (source.HasCapabilityProbe)
        {
            capabilityFacts = await source.ProbeCapabilityFactsAsync(input, ct);
        }

        return await SyncExecutionGate.EvaluateAsync(new SyncExecutionGateRequest
        {
            Config = frozenConfig,
            Input = input,
            Output = output,
            SourceSchema = sourceSchema,
            OutputSchema = outputSchema,
            TrustedBinding = trusted,
            PlanBinding = binding,
            Provider = provider,
            SourceCapabilityFacts = capabilityFacts,
            Journal = Journal,
            Operation = operation,
            SourceIsExternal = source.External
        }, ct);
    }

    private async Task<PreviewReport> PreviewCoreAsync(LetheWakeConfig config, TableSyncConfig table,
        int limit, CancellationToken ct)
    {
        var count = Math.Clamp(limit, 1, 200);
        PlanCompiler.Require(config, table, _registry, "preview");
        await using var source = new SourceReader(config, table, _registry);
        var (input, schema) = await ResolveAndVerifySchemaAsync(source, table, null, ct);
        var provider = _registry.Resolve("sink", PlanCompiler.TargetId(config, table));
        using var transforms = PlanCompiler.CompileChain(input, schema, _registry, source.Provider, provider);
        var output = transforms?.OutputTable ?? input;
        await using var target = provider.Descriptor.Has("write") && provider.Descriptor.Has("verify")
            ? IBatchTarget.Open(config, output, provider) : null;
        using var encoder = target?.Encoder();
        await source.SetRangeAsync(input, null, ct);
        var rows = new List<PreviewRow>(count);
        var split = new PreviewLimitSplit("preview", count);
        await foreach (var row in source.Full(input, split, ct).WithCancellation(ct))
        {
            var result = transforms is null ? row : transforms.Apply(row, snapshot: true);
            if (result is null) continue;
            encoder?.AppendRow(result);
            using var bytes = encoder?.Detach();
            rows.Add(new PreviewRow(rows.Count + 1, result.Values,
                bytes is null ? string.Empty : Encoding.UTF8.GetString(bytes.Memory.Span)));
            if (rows.Count == count) break;
        }
        return new PreviewReport(output.Name, transforms?.OutputSchema.Fingerprint ?? schema?.Fingerprint ?? string.Empty,
            output.Columns, rows);
    }

    public FullAudit Audit => new(_registry);

    public async Task<SourceCapabilityFacts> ProbeOracleAsync(LetheWakeConfig config, TableSyncConfig table, CancellationToken ct)
    {
        var context = ExecutionBindingFactory.CreateContext(config, table);
        var frozen = context.GetFrozenConfig();
        var input = context.GetFrozenTable();
        if (PlanCompiler.SourceId(frozen,input) != BuiltInIds.Oracle)
            throw new InvalidOperationException("oracle_required");
        await using var reader = new SourceReader(frozen,input,_registry);
        if (reader.External || !reader.HasCapabilityProbe) throw new InvalidOperationException("oracle_required");
        return await reader.ProbeCapabilityFactsAsync(input,ct);
    }

    private IRecoveryStore Journal => _stateStore as IRecoveryStore
        ?? throw new InvalidOperationException("durable_state_required");

    private async Task<SyncWatermark?> CurrentAsync(TablePlan plan, TableSyncConfig table, CancellationToken ct,
        bool import = true)
    {
        if (await Journal.HasIncompatibleWorkAsync(plan.Identity, ct))
            throw new InvalidOperationException("mapping_has_unfinished_work");

        var current = await Journal.GetCheckpointAsync(plan.Identity, ct);
        if (import && current is null && !string.IsNullOrWhiteSpace(table.LegacyMappingHash))
        {
            if (!string.Equals(plan.MappingHash, table.LegacyMappingHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("legacy_mapping_mismatch");
            current = await Journal.GetLegacyCheckpointAsync(plan.Identity.ProjectName, table.Name, ct)
                ?? throw new InvalidOperationException("legacy_checkpoint_missing");
            await Journal.InitializeCheckpointAsync(plan.Identity, current, true, ct);
        }
        return current;
    }

    private static async Task<SyncWatermark> StartAsync(TableSyncConfig table, SourceReader source,
        CancellationToken ct) => table.Initialization switch
    {
        InitializationMode.FromTime => new SyncWatermark(table.InitialTime, null, DateTimeOffset.UtcNow),
        InitializationMode.FromSequence => new SyncWatermark(null, table.InitialSequence, DateTimeOffset.UtcNow),
        InitializationMode.FromNow when source.HasBoundary => await source.CaptureAsync(table, ct),
        _ => throw new InvalidOperationException("initialization_required")
    };

    private async Task CheckBindingsAsync(PipelineIdentity identity, string? binding, string sinkId, CancellationToken ct)
    {
        var pending = await Journal.GetPendingAsync(identity, ct);
        var batches = await Journal.GetOpenBatchesAsync(identity, ct);
        PipelineMetrics.Recovery(sinkId, batches.Count, pending);
        foreach (var op in pending)
        {
            if (op.FormatVersion != 1 || !Enum.IsDefined(op.Kind) || !Enum.IsDefined(op.State))
                throw new InvalidOperationException("recovery_format_unsupported");
            if (op.Binding != binding) throw new InvalidOperationException("recovery_binding_mismatch");
        }
        foreach (var batch in batches)
        {
            if (batch.FormatVersion != 1 || !Enum.IsDefined(batch.Stage) || batch.Evidence is { FormatVersion: not 1 })
                throw new InvalidOperationException("recovery_format_unsupported");
            if (batch.Binding != binding) throw new InvalidOperationException("recovery_binding_mismatch");
        }
    }

    public async Task<SyncRunReport> RunTableSyncAsync(
        LetheWakeConfig config, TableSyncConfig table, SyncMode mode, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        using var runDiagnostics = BeginRunDiagnostics(config, table, mode, started);
        var stats = new TransferStatistics();
        var committed = false;
        string sourceId = "unresolved", sinkId = "unresolved";

        // W1-01 P0-1: freeze the caller's config and table — including every nested list, dictionary
        // and JSON element — synchronously, before the first await (even before state initialization).
        // The single trusted binding is derived from this same snapshot, and every later stage
        // (validation, lease, reader, transforms, target, downstream work, repair, recovery, report)
        // consumes only the frozen copies, never the caller's mutable graph.
        Exception? freezeFailure = null;
        LetheWakeConfig frozenConfig = config;
        TableSyncConfig frozenTable = table;
        ExecutionPlanBinding? trustedBinding = null;
        try
        {
            // W1-01/P0-2: the single trusted context is the only source of the frozen table. A caller
            // table conflicting with the frozen config is rejected here, before any await or side effect.
            var context = ExecutionBindingFactory.CreateContext(config, table);
            frozenConfig = context.GetFrozenConfig();
            frozenTable = context.GetFrozenTable();
            trustedBinding = context.Binding;
        }
        catch (Exception ex)
        {
            freezeFailure = ex;
        }

        await _stateStore.InitializeAsync(ct);
        try
        {
            if (freezeFailure is not null) throw freezeFailure;
            var trusted = trustedBinding!;
            var plan = trusted.Plan;
            FullAudit.RequireHistoryClear(frozenConfig, frozenTable);
            if (mode is not (SyncMode.Full or SyncMode.Incremental)) throw new ArgumentOutOfRangeException(nameof(mode));
            PlanCompiler.Validate(frozenConfig, frozenTable, _registry);
            sourceId = PlanCompiler.SourceId(frozenConfig, frozenTable);
            sinkId = PlanCompiler.TargetId(frozenConfig, frozenTable);
            PlanCompiler.Require(frozenConfig, frozenTable, _registry, mode == SyncMode.Full ? "sync-full" : "sync-inc");
            await using var lease = await ExecutionLease.AcquireAsync(_stateStore, frozenConfig, frozenTable, plan, mode == SyncMode.Full, ct);
            await EnsureNoStaleWorkAsync(trusted, ct);
            var filtering = frozenTable.Transforms.Any(t => _registry.Resolve("transform", t.ProviderId).Descriptor.Has("filter"));
            if (filtering)
            {
                if (Journal is not ITargetHistory history) throw new InvalidOperationException("target_history_required");
                if (await history.HasOtherMappingAsync(plan.Identity, ct) || !string.IsNullOrEmpty(frozenTable.LegacyMappingHash))
                    throw new InvalidOperationException("filter_target_requires_rebuild");
            }
            // W2-S1 follow-up (Neon review #2): importing a legacy watermark is a durable state write
            // and must not happen before the source capability facts are observed and the unified gate
            // admits the run. Read the legacy row into a local only; every pre-gate decision uses the
            // read-only effective view (current ?? pendingLegacyImport), and the actual import is
            // deferred until the gate has passed (just before the Full/Incremental branch executes).
            var current = await CurrentAsync(plan, frozenTable, ct, import: false);
            SyncWatermark? pendingLegacyImport = null;
            if (current is null && !string.IsNullOrWhiteSpace(frozenTable.LegacyMappingHash))
            {
                if (!string.Equals(plan.MappingHash, frozenTable.LegacyMappingHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("legacy_mapping_mismatch");
                pendingLegacyImport = await Journal.GetLegacyCheckpointAsync(plan.Identity.ProjectName, frozenTable.Name, ct)
                    ?? throw new InvalidOperationException("legacy_checkpoint_missing");
            }
            var effectiveCurrent = current ?? pendingLegacyImport;
            await using var source = new SourceReader(frozenConfig, frozenTable, _registry);
            source.ValidateCapabilities();
            // W2-05: always enrich the gate with read-only source metadata when the legacy
            // optimization would otherwise return a null schema. Type/capacity checks and the
            // numeric strategy advisor need the projected ColumnSchema; Describe is metadata only
            // and is counted separately from business reads. A legacy adapter whose Describe returns
            // no columns (and whose explicit projection previously skipped Describe) falls back to
            // the old schema-null path instead of breaking.
            var (input, schema) = await ResolveAndVerifySchemaAsync(source, frozenTable, effectiveCurrent?.SchemaFingerprint, ct,
                forceDescribe: true, tolerateEmptySchema: true);
            var provider = _registry.Resolve("sink", PlanCompiler.TargetId(frozenConfig, frozenTable));
            using var transforms = PlanCompiler.CompileChain(input, schema, _registry, source.Provider, provider);
            var output = transforms?.OutputTable ?? input;
            var outputSignature = transforms?.OutputSchema.Fingerprint;
            var fingerprint = schema is null ? null : SchemaFingerprint.ComputeProjection(schema, input);
            if (effectiveCurrent?.OutputFingerprint is { } prior && prior != outputSignature)
                throw new InvalidOperationException("transform_schema_changed");
            var binding = PlanCompiler.Binding(frozenConfig, input, _registry, outputSignature);
            await CheckBindingsAsync(plan.Identity, binding, sinkId, ct);

            var mlog = input.IncrementalStrategy == IncrementalStrategy.OracleMlog;
            SourceCapabilityFacts? admittedFacts = null;
            // An explicitly unobserved MLOG must also block historical recovery and pending
            // acknowledgement/refresh work. Reuse these facts in the unified execution gate.
            if (mode == SyncMode.Incremental && mlog && source.HasCapabilityProbe)
            {
                admittedFacts = await source.ProbeCapabilityFactsAsync(input, ct);
                if (StrategyAdvisor.IsUnobserved(admittedFacts))
                {
                    throw new InvalidOperationException(StrategyAdvisor.SourceCapabilityUnobservedCode);
                }
            }

            // W1-04: resolve the run-level effective compression exactly once, before the target
            // (encoder + HTTP path) opens; the same result drives encoding, headers and rechecks.
            var negotiatedCompression = await RunCompressionResolver.ResolveAsync(frozenConfig, output, provider, ct);
            await using var target = IBatchTarget.Open(frozenConfig, output, provider, negotiatedCompression);
            if (provider.Descriptor.Has("inspect") && target.Inspector is null ||
                provider.Descriptor.Has("repair") && target.Inspector is not IAtomicPartitionRepair)
                throw new InvalidOperationException("plugin_manifest_mismatch");
            // W1-01/05-C2 wiring: the trusted binding + the sole recovery adjudicator (when the store
            // has the atomic evidence capability) travel with every pipeline run via TransferRunOptions.
            // Ambient Trace/DrainBudget/custom coordinator set with TransferRunOptions.Use are kept.
            var runOptions = RecoveryRunOptionsBuilder.Build(trusted, Journal, target);
            var downstream = provider is BuiltInTarget builtIn ? new DorisDownstream(builtIn.Adapter, frozenConfig.Doris) : null;
            var work = new DownstreamWork(_stateStore, Journal, downstream, downstream, plan.Identity, frozenConfig, input, source,
                _progress, _diagnosticLog, binding);
            var repairs = new PartitionRepair(Journal, target, plan.Identity, input, source,
                work, _progress, _diagnosticLog, transforms, binding, trusted,
                new RepairExecutionGate(frozenConfig, input, output, schema, transforms?.OutputSchema ?? schema,
                    trusted, binding, provider, Journal, PreflightOperation.RebuildPartition));
            await repairs.RecoverAsync(ct);
            await work.DrainAsync(ct);

            // W1 fix03 / B-01: the persisted boundary of an interrupted full run carries the
            // observation the run was admitted on. Prefer a batch with a non-null boundary
            // (and, within that, one carrying the MLOG observation fields) and use a stable
            // label order so the resume anchor never depends on database row order.
            var resume = SelectResumeBatch(await Journal.GetOpenBatchesAsync(plan.Identity, ct), mode);
            MlogBoundaryRequest? mlogBoundaryRequest = null;
            MlogBoundaryDecision? mlogBoundary = null;
            if (mode == SyncMode.Full && mlog)
            {
                // W1 E → C2 (P0-4): prove the ordered-MLOG continuation boundary before the first
                // full source read. A missing proof never degrades to a guessed zero; a Blocked
                // verdict throws here, so no split is read, PUT or committed.
                var hasProbe = source.HasCapabilityProbe;
                var facts = hasProbe ? await source.ProbeCapabilityFactsAsync(input, ct) : null;
                admittedFacts = facts;
                mlogBoundaryRequest = new MlogBoundaryRequest
                {
                    Table = input,
                    CurrentCheckpoint = effectiveCurrent,
                    ResumeBoundary = resume?.Boundary,
                    Facts = facts,
                    HasCapabilityProbe = hasProbe,
                    AllowFullOnlyIncrementalUnready = false,
                    CapturedAtUtc = started,
                    ProbeGeneration = 1
                };
                mlogBoundary = MlogBoundaryAdjudicator.EvaluateBeforeFull(mlogBoundaryRequest);
                if (mlogBoundary.IsBlocked) throw new InvalidOperationException(mlogBoundary.BlockerCode);
            }
            else if (!mlog && source.HasCapabilityProbe && (mode == SyncMode.Incremental ||
                     (source.HasBoundary && frozenConfig.Sources[input.SourceName].Kind == SourceKind.Oracle &&
                      !string.IsNullOrWhiteSpace(input.UpdateTimeColumn))))
            {
                // Full snapshots with a timestamp checkpoint must also detect role changes.
                admittedFacts = await source.ProbeCapabilityFactsAsync(input, ct);
            }

            // W2-05: the single pre-sync gate holds the execution lease and runs after read-only schema
            // and compression admission (and the MLOG full admission above), but strictly before any
            // source business read, PUT, watermark initialization or downstream refresh. All independent
            // checks (recovery ledger, final projected target readiness, source strategy) are collected
            // into one PreflightReport; a definite blocker stops the run with its machine code.
            var reconcileExisting = mode == SyncMode.Full && filtering && effectiveCurrent is not null &&
                !source.Provider.Descriptor.Has("appendOnly");
            var preflightRequest = new SyncExecutionGateRequest
            {
                Config = frozenConfig,
                Input = input,
                Output = output,
                SourceSchema = schema,
                OutputSchema = transforms?.OutputSchema ?? schema,
                TrustedBinding = trusted,
                PlanBinding = binding,
                Provider = provider,
                SourceCapabilityFacts = admittedFacts,
                Journal = Journal,
                Operation = mode == SyncMode.Full ? PreflightOperation.SyncFull : PreflightOperation.SyncIncremental,
                SourceIsExternal = source.External
            };
            var preflight = await SyncExecutionGate.EvaluateBeforeSyncAsync(preflightRequest, ct);
            if (preflight.IsBlocked)
            {
                // A locally Dispatched/Committed (including visible-without-counts) batch can be
                // completed by the existing recovery coordinator's read-only target label query —
                // the exact reconciliation the pipeline would perform before any split read. Give
                // that recovery path its chance only when the gate's sole blocker is one of those
                // two potentially recheckable recovery codes; a binding/mapping conflict, foreign
                // work, pending-operation conflict, target defect or strategy blocker is never
                // waived. No Stream Load PUT is issued by the coordinator, and the gate is evaluated
                // again afterwards so an unproven batch stays blocked with its precise gate code.
                var recoverableGateCode = RecoverableRecoveryCode(preflight);
                if (recoverableGateCode is not null && runOptions.RecoveryCoordinator is { } coordinator)
                {
                    var coordination = await coordinator.BeginRunAsync(new RecoveryCoordinationRequest
                    {
                        Identity = plan.Identity,
                        ExpectedTarget = trusted.ExpectedTarget,
                        Mode = mode,
                        RunId = "preflight-" + Guid.NewGuid().ToString("N"),
                        Binding = binding,
                        LayoutHash = TablePlan.LayoutHashFor(input, output, reconcileExisting),
                        Through = null,
                        TemporaryPartition = null,
                        Boundary = null
                    }, ct);
                    ValidateCoordinationResultForPreflight(coordination);
                    if (coordination.Action != RecoveryNextAction.None)
                    {
                        // Visible-without-counts that the read-only recheck could not prove keeps
                        // the exact new gate machine code for F3. The other unresolved case keeps
                        // the established recovery_required/manual_review_required shape expected
                        // by existing restart tests.
                        if (string.Equals(recoverableGateCode, RecoveryOperationGateCodes.VisibleRowMismatch,
                                StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException(recoverableGateCode);
                        }

                        throw CoordinationStoppedForPreflight(coordination);
                    }

                    // The coordinator promoted only recheck-verified batches to Verified. Re-evaluate
                    // the same gate so a still-unresolved batch, a newly proved mismatch or any
                    // independent target/strategy blocker is still enforced before the first read.
                    preflight = await SyncExecutionGate.EvaluateBeforeSyncAsync(preflightRequest, ct);
                }

                if (preflight.IsBlocked) throw new InvalidOperationException(preflight.PrimaryBlockerCode!);
            }

            // W2-S1 follow-up (Neon review #2): only after the source capability probe and the unified
            // gate admitted this operation may the legacy watermark be imported into the new identity.
            // A blocked run writes no successful starting watermark for the new pipeline.
            if (pendingLegacyImport is not null)
            {
                await Journal.InitializeCheckpointAsync(plan.Identity, pendingLegacyImport, true, ct);
                current = pendingLegacyImport;
            }

            SyncWatermark next;
            if (mode == SyncMode.Full)
            {
                // Capture before any shard is read. A later shard's maximum is not a snapshot.
                var boundary = resume?.Boundary ?? (mlog
                    // W1 fix03 / B-01: attach the admitted MLOG range observation to the
                    // boundary sent through TransferPipeline, so every open TransferBatch
                    // persists (ObservedMinSequence, ObservedMaxSequence, ObservedRowCount) in
                    // its existing SQLite boundary JSON and a restart keeps the evidence.
                    ? MlogBoundaryAdjudicator.AttachAdmittedObservation(
                        new SyncWatermark(null, mlogBoundary!.WatermarkSequence, started),
                        mlogBoundary!)
                    : source.HasBoundary && (source.External || !string.IsNullOrWhiteSpace(input.UpdateTimeColumn))
                        ? await source.CaptureAsync(input, ct) : null);
                await source.SetRangeAsync(input, boundary?.Position, ct);
                var splits = await source.PlanFullAsync(input, ct);
                // Re-running the same full scan after a row leaves the predicate must erase
                // the old target row. A first load or a temporary partition starts empty.
                var pipeline = new TransferPipeline(target, Journal, plan.Identity, input, output, _progress,
                    transforms, binding, source.Through, reconcileExisting, runOptions);
                await pipeline.RunAsync(mode, splits, (split, token) => source.Full(input, split, token),
                    boundary, null, stats, ct);
                next = boundary ?? stats.Observed ?? new SyncWatermark(null, null, started);
            }
            else
            {
                if (current is null)
                {
                    current = await StartAsync(input, source, ct);
                    current = current with { InitialFloor = current.LastUpdateTime };
                    await Journal.InitializeCheckpointAsync(plan.Identity, current, false, ct);
                }
                if (source.External && string.IsNullOrWhiteSpace(current.Position))
                    throw new InvalidOperationException("source_boundary_required");
                await source.SetRangeAsync(input, resume?.Through, ct);
                var reader = (provider as BuiltInTarget)?.Adapter as IVerificationReader ?? provider as IVerificationReader;
                var verification = await ChangedKeyVerifier.StartAsync(_stateStore as IVerificationStore, reader,
                    plan.Identity, frozenConfig.Doris, output with { ResolvedSchema = transforms?.OutputSchema ?? schema },
                    binding ?? plan.MappingHash, input.Verification ?? new VerificationPolicy(), ct);
                var pipeline = new TransferPipeline(target, Journal, plan.Identity, input, output, _progress,
                    transforms, binding, source.Through, options: runOptions, verifier: verification);
                await pipeline.RunAsync(mode, [new FullScanSplit("incremental")],
                    (_, token) => source.Incremental(input, current, token), current, null, stats, ct);
                if (verification != null)
                    stats.Verification = await verification.VerifyAsync(Journal, ct);
                next = source.External
                    ? current with { Position = stats.RowsRead == 0 ? current.Position : source.Through }
                    : MergeWatermark(current, stats.Observed)!;
            }

            // E → C2: a probed source's DG time boundary / ordered-MLOG facts gate the watermark
            // before it is committed. Sources without the optional probe keep the legacy behaviour.
            // A full-mode MLOG run was already adjudicated before its first read; its admitted
            // boundary is revalidated immediately before commit instead.
            var sourceCleanupAllowed = true;
            if (source.HasCapabilityProbe && mlogBoundary is null)
            {
                var sourceFacts = await source.ProbeCapabilityFactsAsync(input, ct);
                CheckSourceContinuity(admittedFacts, sourceFacts, current, next, mlog);
                (next, sourceCleanupAllowed) = ApplySourceCapabilityFacts(sourceFacts, input, current, next, mode, mlog);
            }

            if (mlogBoundary is not null)
            {
                // W1 fix02 / P0-4 (B): the pre-scan adjudication only proves the boundary as of its
                // own capture time. A probed MLOG source is therefore observed again after every
                // write receipt was verified, before the recovery ledger gate and BEFORE any
                // SQLite write transaction/short write gate is taken (the run lease stays held).
                // The recheck is anchored on the ORIGINAL admitted boundary: a freshly observed
                // larger sequence must never rewrite this run's watermark.
                var recheckRequest = mlogBoundaryRequest!;
                if (source.HasCapabilityProbe)
                {
                    var recheckCapturedAtUtc = DateTimeOffset.UtcNow;
                    SourceCapabilityFacts? recheckedFacts = null;
                    string? probeFailureCode = null;
                    try
                    {
                        recheckedFacts = await source.ProbeCapabilityFactsAsync(input, ct);
                        recheckCapturedAtUtc = DateTimeOffset.UtcNow;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // A failed re-probe must never reuse the pre-scan facts. Only a sanitized,
                        // machine-readable code travels to the adjudicator; exception detail stays
                        // in the diagnostic log and never in the report.
                        probeFailureCode = MlogRevalidationProbeFailureCode(ex);
                    }

                    if (recheckedFacts is null)
                    {
                        probeFailureCode ??= "mlog_revalidation_probe_failed";
                    }

                    recheckRequest = mlogBoundaryRequest! with
                    {
                        Facts = recheckedFacts,
                        CapturedAtUtc = recheckCapturedAtUtc,
                        ProbeFailureCode = probeFailureCode,
                        ProbeGeneration = 2
                    };
                }

                var rechecked = MlogBoundaryAdjudicator.RevalidateBeforeCommit(
                    mlogBoundary, recheckRequest, next.LastSequence);
                if (rechecked.IsBlocked) throw new InvalidOperationException(rechecked.BlockerCode);
                if (recheckRequest.Facts is { } fresh)
                    CheckSourceContinuity(admittedFacts, fresh, current, next, true);
                next = next with { LastSequence = rechecked.WatermarkSequence };
            }

            // W1 fix03 / B-01: the admitted observation is evidence for the still-open batches
            // only. A committed checkpoint keeps the historical SyncWatermark shape: strip the
            // run-scoped observation fields before the recovery ledger gate and the commit.
            next = MlogBoundaryAdjudicator.StripRunObservation(next);

            next = next with
            {
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                SchemaFingerprint = fingerprint ?? next.SchemaFingerprint,
                OutputFingerprint = outputSignature,
                AcknowledgeAfterSequence = null,
                PreviousPosition = null
            };
            var changed = stats.RowsLoaded > 0 || stats.HasPriorWrites;
            // Input consumption and output mutation are independent when a transform filters rows.
            var consumed = stats.RowsRead > 0 && (!mlog || next.LastSequence > current?.LastSequence);
            var acknowledge = consumed && source.CanAcknowledge && sourceCleanupAllowed && mode == SyncMode.Incremental
                ? next with { AcknowledgeAfterSequence = current?.LastSequence, PreviousPosition = current?.Position } : null;
            stats.Verification ??= new(VerificationState.ReceiptOnly, 0,
                mode == SyncMode.Full ? "full_upsert_only" : "receipt_only", DateTimeOffset.UtcNow);
            var report = stats.Report(frozenTable.Name, mode, started);
            await EnsureRecoveryLedgerClearAsync(trusted, ct);
            await Journal.CommitAsync(plan.Identity, new RunCommit(report, next, work.Plan(changed, acknowledge)), ct);
            committed = true;
            _progress?.Report(frozenTable.Name, "committed", stats.RowsLoaded);
            await work.DrainAsync(ct);
            PipelineMetrics.Observe(sourceId, sinkId, report);
            runDiagnostics.Complete(CompleteSyncDiagnostics(runDiagnostics, report));
            return report;
        }
        catch (Exception ex)
        {
            if (ex.Message.StartsWith("verification_", StringComparison.Ordinal))
                stats.Verification = new(ex.Message == "verification_mismatch" ? VerificationState.Mismatch :
                    VerificationState.Unavailable, 0, ex.Message, DateTimeOffset.UtcNow);
            var failure = PluginFailure.ForReport(frozenConfig, frozenTable, ex);
            var report = stats.Report(frozenTable.Name, mode, started, failure);
            runDiagnostics.Complete(CompleteSyncDiagnostics(runDiagnostics, report));
            PipelineMetrics.Observe(sourceId, sinkId, report);
            _diagnosticLog?.Error($"sync_failed: {frozenTable.Name}, {mode}, committed={committed}", failure);
            if (!committed) await _stateStore.SaveSyncReportAsync(report, CancellationToken.None);
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            await TryNotifySyncFailureAsync(frozenConfig, report, ct);
            return report;
        }
    }

    /// <summary>
    /// W1 fix03 / B-01: choose the open batch that anchors a resumed run deterministically.
    /// A boundary that already carries the admitted MLOG observation is preferred over an empty
    /// or old-format one; label ordinal is the stable final tie-break (never database row order).
    /// </summary>
    private static TransferBatch? SelectResumeBatch(IReadOnlyList<TransferBatch> batches, SyncMode mode)
    {
        ArgumentNullException.ThrowIfNull(batches);
        return batches
            .Where(b => b.TemporaryPartition is null && b.Mode == mode && b.Stage != BatchStage.Prepared)
            .OrderByDescending(b => b.Boundary is not null)
            .ThenByDescending(b => b.Boundary?.ObservedMinSequence is not null ||
                                   b.Boundary?.ObservedRowCount is not null)
            .ThenByDescending(b => b.Boundary?.ObservedMaxSequence is not null)
            .ThenBy(b => b.Label, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static async Task<(TableSyncConfig Resolved, TableSchema? Schema)> ResolveAndVerifySchemaAsync(
        SourceReader source, TableSyncConfig table, string? previousFingerprint, CancellationToken ct,
        bool forceDescribe = false, bool tolerateEmptySchema = false)
    {
        if (!forceDescribe && !source.HasBoundary && table.Columns.Count != 0 && table.Transforms.Count == 0 &&
            string.IsNullOrWhiteSpace(table.ExpectedSchemaFingerprint) && string.IsNullOrWhiteSpace(previousFingerprint))
        {
            return (table, null);
        }

        var schema = await source.DescribeAsync(table, ct);
        if (schema.Columns.Count == 0)
        {
            if (tolerateEmptySchema) return (table, null);
            throw new InvalidOperationException("source_schema_empty");
        }
        foreach (var pinned in new[] { table.ExpectedSchemaFingerprint, previousFingerprint })
        {
            if (!string.IsNullOrWhiteSpace(pinned) && !SchemaFingerprint.Matches(pinned, schema, table))
                throw new InvalidOperationException($"source_schema_changed: {table.Name}");
        }

        var projected = SchemaFingerprint.Project(schema, table);
        var resolved = table with
        {
            Columns = projected.Select(c => c.Name).ToList(),
            PrimaryKeys = table.PrimaryKeys.Count == 0
                ? schema.Columns.Where(c => c.IsPrimaryKey).Select(c => c.Name).ToList() : table.PrimaryKeys,
            ResolvedSchema = schema
        };
        if (!source.External && resolved.UpdateTimeColumn is { Length: > 0 } column &&
            resolved.IncrementalStrategy == IncrementalStrategy.UpdateTime &&
            !resolved.Columns.Contains(column, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("update_column_missing");
        return (resolved, schema);
    }

    private static SyncWatermark? MergeWatermark(SyncWatermark? previous, SyncWatermark? observed)
    {
        if (observed is null)
        {
            return previous;
        }

        var maxTime = (previous?.LastUpdateTime, observed.LastUpdateTime) switch
        {
            (DateTimeOffset a, DateTimeOffset b) => a >= b ? a : b,
            (DateTimeOffset a, null) => a,
            (null, DateTimeOffset b) => b,
            _ => (DateTimeOffset?)null
        };

        var maxSeq = (previous?.LastSequence, observed.LastSequence) switch
        {
            (long a, long b) => Math.Max(a, b),
            (long a, null) => a,
            (null, long b) => b,
            _ => (long?)null
        };

        return new SyncWatermark(maxTime, maxSeq, DateTimeOffset.UtcNow, observed.SchemaFingerprint ?? previous?.SchemaFingerprint,
            InitialFloor: previous?.InitialFloor);
    }

    /// <summary>
    /// W2-05: the only pre-sync recovery blockers that the existing read-only recheck coordinator may
    /// resolve are an unresolved batch (for example a Publish Timeout/unknown local stage) or a
    /// VISIBLE batch whose row counts are not yet proven. Both are rechecked through the real target
    /// label query without a PUT; if the recheck cannot prove them, the gate evaluation that follows
    /// still blocks. All other blockers stay hard and never reach this compatibility bridge.
    /// </summary>
    private static string? RecoverableRecoveryCode(PreflightReport report)
    {
        var blocking = report.Checks.Where(check => check.BlocksOperation).ToArray();
        if (blocking.Length == 0 || blocking.Any(check =>
                !string.Equals(check.Category, "recovery", StringComparison.Ordinal) ||
                check.Code is not (RecoveryOperationGateCodes.UnresolvedBatches or
                    RecoveryOperationGateCodes.VisibleRowMismatch)))
        {
            return null;
        }

        var code = blocking[0].Code;
        return blocking.All(check => string.Equals(check.Code, code, StringComparison.Ordinal)) ? code : null;
    }

    private static void ValidateCoordinationResultForPreflight(RecoveryCoordinationResult result)
    {
        if (result.FormatVersion != 1 || !Enum.IsDefined(result.Action) || string.IsNullOrWhiteSpace(result.ReasonCode))
            throw new InvalidOperationException("recovery_coordination_result_invalid");
    }

    /// <summary>Same externally visible failure shape as TransferPipeline's coordinator stop.</summary>
    private static InvalidOperationException CoordinationStoppedForPreflight(RecoveryCoordinationResult result)
    {
        var code = result.Action == RecoveryNextAction.ManualReview || result.ManualReviewRequired
            ? "manual_review_required"
            : "recovery_required";
        var detail = result.ManualReviewCode ?? result.ReasonCode;
        return new InvalidOperationException($"{code}: {result.Action}, {detail}");
    }

    /// <summary>
    /// W1 fix02 / P0-4 (B): sanitized revalidation-probe failure code. A timeout or an internal
    /// (non-caller) cancellation is reported as a timeout; everything else stays a generic code so
    /// exception text (credentials, hosts, SQL) never leaks into the report.
    /// </summary>
    private static string MlogRevalidationProbeFailureCode(Exception exception) =>
        exception is TimeoutException or OperationCanceledException
            ? "mlog_revalidation_probe_timeout"
            : "mlog_revalidation_probe_failed";

    /// <summary>
    /// Starts the optional W3 run diagnostics scope for a sync/inspection/rebuild operation. When no
    /// collector is attached the scope still carries the RunId and correlation fields and every
    /// recording call is a no-op.
    /// </summary>
    private RunDiagnosticsScope.RunDiagnosticsLease BeginRunDiagnostics(LetheWakeConfig config,
        TableSyncConfig table, SyncMode? mode, DateTimeOffset startedAtUtc)
    {
        var tableName = table?.Name;
        var pipelineId = table is null
            ? null
            : string.IsNullOrWhiteSpace(table.PipelineId) ? table.Name : table.PipelineId.Trim();
        return RunDiagnosticsScope.Begin(_runDiagnostics, new RunDiagnosticSummary
        {
            RunId = RunDiagnosticsScope.NewRunId(),
            ProjectName = config?.ProjectName,
            TableName = tableName,
            PipelineId = pipelineId,
            Mode = mode,
            StartedAtUtc = startedAtUtc
        });
    }

    private static RunDiagnosticSummary CompleteSyncDiagnostics(
        RunDiagnosticsScope.RunDiagnosticsLease lease, SyncRunReport report) =>
        lease.Initial with
        {
            FinishedAtUtc = report.FinishedAtUtc,
            Succeeded = report.Succeeded,
            FirstErrorCode = report.Succeeded ? null : DiagnosticFailureCode(report.ErrorMessage),
            FirstErrorSummary = report.Succeeded ? null : report.ErrorMessage,
            FirstErrorAtUtc = report.Succeeded ? null : report.FinishedAtUtc,
            RowsRead = report.RowsRead,
            RowsLoaded = report.RowsLoaded,
            CompressedBytes = report.BytesSent,
            BatchesAttempted = report.BatchesSent,
            BatchesVerified = report.Succeeded ? report.BatchesSent : 0
        };

    private static RunDiagnosticSummary CompleteInspectionDiagnostics(
        RunDiagnosticsScope.RunDiagnosticsLease lease, InspectionReport report)
    {
        var succeeded = report.Succeeded && report.ColdReport?.Succeeded != false;
        var error = !report.Succeeded ? report.ErrorMessage : report.ColdReport?.ErrorMessage;
        var finishedAtUtc = DateTimeOffset.UtcNow;
        return lease.Initial with
        {
            FinishedAtUtc = finishedAtUtc,
            Succeeded = succeeded,
            FirstErrorCode = succeeded ? null : DiagnosticFailureCode(error),
            FirstErrorSummary = succeeded ? null : error,
            FirstErrorAtUtc = succeeded ? null : finishedAtUtc
        };
    }

    /// <summary>Extracts the language-neutral machine code prefix of a sanitized failure message.</summary>
    private static string? DiagnosticFailureCode(string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(errorMessage))
        {
            return null;
        }

        var value = errorMessage.Trim();
        var colon = value.IndexOf(':');
        if (colon >= 0)
        {
            value = value[..colon].Trim();
        }

        if (value.Length is < 2 or > 96 || !char.IsAsciiLetter(value[0]))
        {
            return null;
        }

        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or '-'))
            {
                return null;
            }
        }

        return value;
    }
}
