using System.Reflection;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Localization;
using LetheWake.Core.Planning;
using LetheWake.Core.Plugins;
using LetheWake.Core.Recovery;
using LetheWake.Storage.Sqlite;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W2 Fix01-01: operation-scoped execution gates (own-repair ownership, target denial for rebuild
/// and auto-heal, guarded target creation with open work, explicit source-strategy omission) and
/// the exact target-key-evidence error/next-step/bilingual vocabulary. These tests are authored
/// statically for 08 to execute; no test contacts a real source/target database.
/// </summary>
public sealed class W2Fix01P01PreflightGateTests : IDisposable
{
    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const long ExpectedRows = 5;
    private const string Temp = "tp_20261221_owned";
    private const string BindingHash = "binding-w2f01";
    private static readonly DateOnly s_day = new(2026, 12, 21);
    private static readonly DateTimeOffset s_now = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lw-w2f01-");
    private readonly List<string> _databases = [];

    private string NewDb(string name)
    {
        var path = Path.Combine(_directory.FullName, name + "-" + Guid.NewGuid().ToString("N") + ".db");
        _databases.Add(path);
        return path;
    }

    public void Dispose()
    {
        foreach (var database in _databases)
        {
            TestDatabase.Release(database);
        }

        try
        {
            _directory.Delete(true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ---------------------------------------------------------------------------------------------
    // RebuildPartition: own temporary partition/operation/day never self-lock; another owner does.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task EvaluateBeforeOperationAsync_RebuildPartition_UsesOwnershipFieldsWithoutSelfLock()
    {
        var db = NewDb("rebuild-owned");
        var table = Table();
        var config = Config(db, table);
        var binding = ExecutionBindingFactory.Bind(config, table);
        var store = new SqliteStateStore(db);
        await store.InitializeAsync(default);

        const string label = "lw_w2f01_owned_verified";
        await store.SaveOperationAsync(binding.Identity, PendingRepair("op-owned", Temp), default);
        await CommitVerifiedBatchAsync(
            store, binding, Batch(label, BatchStage.Verified, Temp), "owned-verified");

        var sink = new ProbeSink { Facts = ReadyFacts() };
        using var registry = ConnectorRegistry.Create([], sink);
        var provider = registry.Resolve("sink", BuiltInIds.Doris);

        var withoutOwnership = await SyncExecutionGate.EvaluateBeforeOperationAsync(
            Request(config, table, binding, provider, store, PreflightOperation.RebuildPartition),
            default);

        Assert.True(withoutOwnership.IsBlocked);
        Assert.Equal(RecoveryOperationGateCodes.PendingOperationConflict, withoutOwnership.PrimaryBlockerCode);
        Assert.Contains("rebuild_partition", withoutOwnership.BlockedActions);
        Assert.DoesNotContain("rebuild_partition", withoutOwnership.AllowedActions);
        var blockedRecovery = Assert.Single(
            withoutOwnership.Checks,
            check => check.Code == RecoveryOperationGateCodes.PendingOperationConflict);
        Assert.True(blockedRecovery.BlocksOperation);
        Assert.Equal("recovery", blockedRecovery.Category);

        var withOwnership = await SyncExecutionGate.EvaluateBeforeOperationAsync(
            Request(
                config, table, binding, provider, store, PreflightOperation.RebuildPartition,
                configVersion: "cfg-42",
                activeTemporaryPartition: Temp,
                activeOperationId: "op-owned",
                targetPartitionDay: s_day),
            default);

        Assert.Equal(PreflightOperation.RebuildPartition, withOwnership.Operation);
        Assert.Equal("cfg-42", withOwnership.ConfigVersion);
        Assert.False(withOwnership.IsBlocked);
        Assert.Equal(PreflightVerdict.Ready, withOwnership.Verdict);
        Assert.Contains("rebuild_partition", withOwnership.AllowedActions);
        Assert.DoesNotContain("rebuild_partition", withOwnership.BlockedActions);
        Assert.Contains(withOwnership.Checks, check =>
            check.Code == "target_ready" &&
            check.Status == PreflightCheckStatus.Satisfied &&
            !check.BlocksOperation);
        Assert.DoesNotContain(withOwnership.Checks, check => check.Category == "recovery");

        var wrongDay = await SyncExecutionGate.EvaluateBeforeOperationAsync(
            Request(
                config, table, binding, provider, store, PreflightOperation.RebuildPartition,
                activeTemporaryPartition: Temp,
                activeOperationId: "op-owned",
                targetPartitionDay: s_day.AddDays(-1)),
            default);

        Assert.True(wrongDay.IsBlocked);
        Assert.Equal(RecoveryOperationGateCodes.PendingOperationConflict, wrongDay.PrimaryBlockerCode);
        Assert.Equal(3, sink.ProbeCalls);
    }

    // ---------------------------------------------------------------------------------------------
    // RebuildPartition: target denial blocks before the report can authorise the dangerous action.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task EvaluateBeforeOperationAsync_TargetDenial_BlocksRebuildPartition()
    {
        var db = NewDb("rebuild-target");
        var table = Table();
        var config = Config(db, table);
        var binding = ExecutionBindingFactory.Bind(config, table);
        var store = new SqliteStateStore(db);
        await store.InitializeAsync(default);

        var sink = new ProbeSink
        {
            Facts = Facts(TargetReadinessState.PermissionDenied, "target_permission_denied")
        };
        using var registry = ConnectorRegistry.Create([], sink);
        var provider = registry.Resolve("sink", BuiltInIds.Doris);

        var denied = await SyncExecutionGate.EvaluateBeforeOperationAsync(
            Request(config, table, binding, provider, store, PreflightOperation.RebuildPartition),
            default);

        Assert.Equal(PreflightOperation.RebuildPartition, denied.Operation);
        Assert.True(denied.IsBlocked);
        Assert.Equal(PreflightVerdict.Blocked, denied.Verdict);
        Assert.Equal("target_permission_denied", denied.PrimaryBlockerCode);
        var target = Assert.Single(denied.Checks, check => check.Code == "target_permission_denied");
        Assert.Equal("target", target.Category);
        Assert.Equal(PreflightCheckStatus.Unsatisfied, target.Status);
        Assert.True(target.BlocksOperation);
        Assert.Contains("rebuild_partition", denied.BlockedActions);
        Assert.DoesNotContain("rebuild_partition", denied.AllowedActions);
        Assert.DoesNotContain(denied.Checks, check => check.Category == "recovery");
        Assert.Equal(1, sink.ProbeCalls);

        sink.Facts = ReadyFacts();
        var allowed = await SyncExecutionGate.EvaluateBeforeOperationAsync(
            Request(config, table, binding, provider, store, PreflightOperation.RebuildPartition),
            default);

        Assert.False(allowed.IsBlocked);
        Assert.Equal(PreflightVerdict.Ready, allowed.Verdict);
        Assert.Contains("rebuild_partition", allowed.AllowedActions);
        Assert.Equal(2, sink.ProbeCalls);
    }

    // ---------------------------------------------------------------------------------------------
    // InspectAutoHeal: still a mutating target operation; target denial blocks its action.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task EvaluateBeforeOperationAsync_InspectAutoHeal_KeepsTargetBlockerAndAllowsOnlyReadyTarget()
    {
        var db = NewDb("auto-heal");
        var table = Table();
        var config = Config(db, table);
        var binding = ExecutionBindingFactory.Bind(config, table);
        var store = new SqliteStateStore(db);
        await store.InitializeAsync(default);

        var sink = new ProbeSink
        {
            Facts = Facts(TargetReadinessState.PermissionDenied, "target_permission_denied")
        };
        using var registry = ConnectorRegistry.Create([], sink);
        var provider = registry.Resolve("sink", BuiltInIds.Doris);

        var denied = await SyncExecutionGate.EvaluateBeforeOperationAsync(
            Request(config, table, binding, provider, store, PreflightOperation.InspectAutoHeal),
            default);

        Assert.Equal(PreflightOperation.InspectAutoHeal, denied.Operation);
        Assert.True(denied.IsBlocked);
        Assert.Equal("target_permission_denied", denied.PrimaryBlockerCode);
        Assert.Contains("inspect_auto_heal", denied.BlockedActions);
        Assert.DoesNotContain("inspect_auto_heal", denied.AllowedActions);
        Assert.Contains("inspect_readonly", denied.AllowedActions);
        Assert.Contains("recovery_verify", denied.AllowedActions);

        sink.Facts = ReadyFacts();
        var ready = await SyncExecutionGate.EvaluateBeforeOperationAsync(
            Request(config, table, binding, provider, store, PreflightOperation.InspectAutoHeal),
            default);

        Assert.False(ready.IsBlocked);
        Assert.Equal(PreflightVerdict.Ready, ready.Verdict);
        Assert.Contains("inspect_auto_heal", ready.AllowedActions);
        Assert.DoesNotContain("inspect_auto_heal", ready.BlockedActions);
        Assert.Contains(ready.Checks, check =>
            check.Code == "target_ready" &&
            check.Status == PreflightCheckStatus.Satisfied &&
            !check.BlocksOperation);
    }

    // ---------------------------------------------------------------------------------------------
    // CreateTarget: open work on the same target blocks create_target; a clean missing table allows it.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task EvaluateBeforeOperationAsync_CreateTarget_BlocksOnOpenBatch_AndAllowsCleanMissingTable()
    {
        var table = Table();
        var sink = new ProbeSink
        {
            Facts = Facts(TargetReadinessState.TableMissing, "target_table_missing", writePrivilegeVerified: true)
        };
        using var registry = ConnectorRegistry.Create([], sink);
        var provider = registry.Resolve("sink", BuiltInIds.Doris);

        var dirtyDb = NewDb("create-dirty");
        var dirtyConfig = Config(dirtyDb, table);
        var dirtyBinding = ExecutionBindingFactory.Bind(dirtyConfig, table);
        var dirtyStore = new SqliteStateStore(dirtyDb);
        await dirtyStore.InitializeAsync(default);
        await dirtyStore.RecordBatchAsync(
            dirtyBinding.Identity, Batch("lw_w2f01_open_batch", BatchStage.Dispatched), default);

        var blocked = await SyncExecutionGate.EvaluateBeforeOperationAsync(
            Request(
                dirtyConfig, table, dirtyBinding, provider, dirtyStore, PreflightOperation.CreateTarget,
                configVersion: "cfg-create"),
            default);

        Assert.Equal(PreflightOperation.CreateTarget, blocked.Operation);
        Assert.Equal("cfg-create", blocked.ConfigVersion);
        Assert.True(blocked.IsBlocked);
        Assert.Equal(PreflightVerdict.Blocked, blocked.Verdict);
        Assert.Equal(RecoveryOperationGateCodes.UnresolvedBatches, blocked.PrimaryBlockerCode);
        var recovery = Assert.Single(blocked.Checks, check => check.Category == "recovery");
        Assert.Equal(RecoveryOperationGateCodes.UnresolvedBatches, recovery.Code);
        Assert.True(recovery.BlocksOperation);
        Assert.Equal("sqlite_recovery_ledger", recovery.EvidenceSource);
        var creatable = Assert.Single(blocked.Checks, check => check.Code == "target_table_missing_creatable");
        Assert.Equal(PreflightCheckStatus.Satisfied, creatable.Status);
        Assert.False(creatable.BlocksOperation);
        Assert.DoesNotContain("create_target", blocked.AllowedActions);
        Assert.Contains("create_target", blocked.BlockedActions);

        var cleanDb = NewDb("create-clean");
        var cleanConfig = Config(cleanDb, table);
        var cleanBinding = ExecutionBindingFactory.Bind(cleanConfig, table);
        var cleanStore = new SqliteStateStore(cleanDb);
        await cleanStore.InitializeAsync(default);

        var allowed = await SyncExecutionGate.EvaluateBeforeOperationAsync(
            Request(
                cleanConfig, table, cleanBinding, provider, cleanStore, PreflightOperation.CreateTarget,
                configVersion: "cfg-create"),
            default);

        Assert.False(allowed.IsBlocked);
        Assert.Equal(PreflightVerdict.Ready, allowed.Verdict);
        Assert.Equal("cfg-create", allowed.ConfigVersion);
        Assert.Contains("create_target", allowed.AllowedActions);
        Assert.DoesNotContain("create_target", allowed.BlockedActions);
        Assert.Contains(allowed.Checks, check =>
            check.Code == "target_table_missing_creatable" &&
            check.Status == PreflightCheckStatus.Satisfied &&
            !check.BlocksOperation);
        Assert.DoesNotContain(allowed.Checks, check => check.Category == "recovery");
        Assert.Equal(2, sink.ProbeCalls);
    }

    // ---------------------------------------------------------------------------------------------
    // SkipSourceStrategy omits only the advisor; target readiness and recovery stay authoritative.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task EvaluateBeforeOperationAsync_SkipSourceStrategy_RemovesOnlyAdvisorFindings()
    {
        var db = NewDb("skip-strategy");
        var table = Table(withPrimaryKey: false);
        var config = Config(db, table);
        var binding = ExecutionBindingFactory.Bind(config, table);
        var store = new SqliteStateStore(db);
        await store.InitializeAsync(default);

        var sink = new ProbeSink { Facts = ReadyFacts() };
        using var registry = ConnectorRegistry.Create([], sink);
        var provider = registry.Resolve("sink", BuiltInIds.Doris);

        var withStrategy = await SyncExecutionGate.EvaluateBeforeOperationAsync(
            Request(
                config, table, binding, provider, store, PreflightOperation.RebuildPartition,
                skipSourceStrategy: false),
            default);

        Assert.True(withStrategy.IsBlocked);
        var strategy = Assert.Single(
            withStrategy.Checks, check => check.Code == StrategyAdvisor.SourcePrimaryKeyMissingCode);
        Assert.Equal("source", strategy.Category);
        Assert.True(strategy.BlocksOperation);
        Assert.DoesNotContain("rebuild_partition", withStrategy.AllowedActions);
        Assert.Contains(withStrategy.Checks, check => check.Code == "target_ready");

        var withoutStrategy = await SyncExecutionGate.EvaluateBeforeOperationAsync(
            Request(
                config, table, binding, provider, store, PreflightOperation.RebuildPartition,
                skipSourceStrategy: true),
            default);

        Assert.False(withoutStrategy.IsBlocked);
        Assert.Equal(PreflightVerdict.Ready, withoutStrategy.Verdict);
        Assert.DoesNotContain(withoutStrategy.Checks, check =>
            check.Code is "source_primary_key_missing" or
                "source_numeric_mapping_unresolved" or
                "source_capability_unobserved");
        Assert.Contains("rebuild_partition", withoutStrategy.AllowedActions);
        Assert.Contains(withoutStrategy.Checks, check =>
            check.Code == "target_ready" &&
            check.Status == PreflightCheckStatus.Satisfied &&
            !check.BlocksOperation);
        Assert.Equal(2, sink.ProbeCalls);
    }

    // ---------------------------------------------------------------------------------------------
    // RecoveryOperationOverride replaces only the default recovery kind; target checks still run.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task EvaluateBeforeOperationAsync_RecoveryOverride_SelectsTheRequestedRecoveryKind()
    {
        var db = NewDb("recovery-override");
        var table = Table();
        var config = Config(db, table);
        var binding = ExecutionBindingFactory.Bind(config, table);
        var store = new SqliteStateStore(db);
        await store.InitializeAsync(default);
        await CommitVerifiedBatchAsync(
            store, binding, Batch("lw_w2f01_formal_verified", BatchStage.Verified), "formal-verified");

        var sink = new ProbeSink { Facts = ReadyFacts() };
        using var registry = ConnectorRegistry.Create([], sink);
        var provider = registry.Resolve("sink", BuiltInIds.Doris);

        var defaultKind = await SyncExecutionGate.EvaluateBeforeOperationAsync(
            Request(config, table, binding, provider, store, PreflightOperation.RebuildPartition),
            default);

        Assert.True(defaultKind.IsBlocked);
        Assert.Equal(RecoveryOperationGateCodes.ResumeSyncBeforeRepair, defaultKind.PrimaryBlockerCode);
        Assert.DoesNotContain("rebuild_partition", defaultKind.AllowedActions);

        var overridden = await SyncExecutionGate.EvaluateBeforeOperationAsync(
            Request(
                config, table, binding, provider, store, PreflightOperation.RebuildPartition,
                recoveryOperationOverride: RecoveryOperationKind.SyncWrite),
            default);

        Assert.False(overridden.IsBlocked);
        Assert.Equal(PreflightOperation.RebuildPartition, overridden.Operation);
        Assert.Equal(PreflightVerdict.Ready, overridden.Verdict);
        Assert.Contains("rebuild_partition", overridden.AllowedActions);
        Assert.DoesNotContain(overridden.Checks, check => check.Category == "recovery");
        Assert.Equal(2, sink.ProbeCalls);
    }

    // ---------------------------------------------------------------------------------------------
    // target_key_evidence_unavailable: unchanged exact code, Unknown status and operation-scoped blocking.
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(PreflightOperation.SyncFull)]
    [InlineData(PreflightOperation.SyncIncremental)]
    [InlineData(PreflightOperation.ScheduledSync)]
    [InlineData(PreflightOperation.InspectAutoHeal)]
    [InlineData(PreflightOperation.RebuildPartition)]
    [InlineData(PreflightOperation.CreateTarget)]
    public void FromTargetReadiness_TargetKeyEvidenceUnavailable_BlocksWriteRepairAndCreate(
        PreflightOperation operation)
    {
        var checks = PreflightEvaluator.FromTargetReadiness(
            operation,
            Facts(TargetReadinessState.MetadataUnavailable, "target_key_evidence_unavailable"),
            targetSupportsProbe: true);

        var check = Assert.Single(checks);
        Assert.Equal("target_key_evidence_unavailable", check.Code);
        Assert.Equal("target", check.Category);
        Assert.Equal(PreflightCheckStatus.Unknown, check.Status);
        Assert.True(check.BlocksOperation);
        Assert.Equal("verify_target_keys", check.NextStepCode);
        Assert.Equal("target_probe", check.EvidenceSource);

        var report = PreflightEvaluator.Evaluate(Context(operation), checks);
        Assert.True(report.IsBlocked);
        Assert.Equal(PreflightVerdict.Blocked, report.Verdict);
        Assert.Equal("target_key_evidence_unavailable", report.PrimaryBlockerCode);

        var blockedAction = operation switch
        {
            PreflightOperation.SyncFull => "sync_full",
            PreflightOperation.SyncIncremental => "sync_incremental",
            PreflightOperation.ScheduledSync => "scheduled_sync",
            PreflightOperation.InspectAutoHeal => "inspect_auto_heal",
            PreflightOperation.RebuildPartition => "rebuild_partition",
            PreflightOperation.CreateTarget => "create_target",
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        Assert.Contains(blockedAction, report.BlockedActions);
        Assert.DoesNotContain(blockedAction, report.AllowedActions);
        Assert.Contains("inspect_readonly", report.AllowedActions);
        Assert.Contains("recovery_verify", report.AllowedActions);
    }

    [Theory]
    [InlineData(PreflightOperation.InspectReadOnly, "inspect_readonly")]
    [InlineData(PreflightOperation.RecoveryVerify, "recovery_verify")]
    public void FromTargetReadiness_TargetKeyEvidenceUnavailable_DoesNotBlockReadOnlyOperations(
        PreflightOperation operation, string expectedAction)
    {
        var checks = PreflightEvaluator.FromTargetReadiness(
            operation,
            Facts(TargetReadinessState.MetadataUnavailable, "target_key_evidence_unavailable"),
            targetSupportsProbe: true);

        var check = Assert.Single(checks);
        Assert.Equal("target_key_evidence_unavailable", check.Code);
        Assert.Equal("target", check.Category);
        Assert.Equal(PreflightCheckStatus.Unknown, check.Status);
        Assert.False(check.BlocksOperation);
        Assert.Equal("verify_target_keys", check.NextStepCode);

        var report = PreflightEvaluator.Evaluate(Context(operation), checks);
        Assert.False(report.IsBlocked);
        Assert.Equal(PreflightVerdict.NeedsVerification, report.Verdict);
        Assert.Empty(report.BlockedActions);
        Assert.Contains(expectedAction, report.AllowedActions);
        Assert.Contains("inspect_readonly", report.AllowedActions);
        Assert.Contains("recovery_verify", report.AllowedActions);
    }

    [Theory]
    [InlineData(PreflightOperation.SyncFull, true)]
    [InlineData(PreflightOperation.CreateTarget, true)]
    [InlineData(PreflightOperation.InspectReadOnly, false)]
    public void FromTargetReadiness_OtherMetadataUnavailable_KeepsLegacyGenericCode(
        PreflightOperation operation, bool expectedBlocksOperation)
    {
        var checks = PreflightEvaluator.FromTargetReadiness(
            operation,
            Facts(TargetReadinessState.MetadataUnavailable, "target_metadata_unavailable"),
            targetSupportsProbe: true);

        var check = Assert.Single(checks);
        Assert.Equal("target_metadata_unavailable", check.Code);
        Assert.Equal("target", check.Category);
        Assert.Equal(PreflightCheckStatus.Unknown, check.Status);
        Assert.Equal(expectedBlocksOperation, check.BlocksOperation);
        Assert.Equal("review_target_metadata_access", check.NextStepCode);
    }

    [Fact]
    public void FromTargetReadiness_MetadataUnavailable_RequiresTheExactSanitizedKeyEvidenceCode()
    {
        foreach (var code in new[]
                 {
                     "target_key_evidence_missing",
                     "TARGET_KEY_EVIDENCE_UNAVAILABLE",
                     "target key evidence unavailable"
                 })
        {
            var check = Assert.Single(PreflightEvaluator.FromTargetReadiness(
                PreflightOperation.SyncFull,
                Facts(TargetReadinessState.MetadataUnavailable, code),
                targetSupportsProbe: true));
            Assert.Equal("target_metadata_unavailable", check.Code);
            Assert.Equal(PreflightCheckStatus.Unknown, check.Status);
            Assert.True(check.BlocksOperation);
        }
    }

    [Fact]
    public void NextStepFor_CreationTokenAndMismatchCodes_RequireRefreshedDescribeAndReconfirmation()
    {
        var method = typeof(PreflightEvaluator).GetMethod(
            "NextStepFor", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        foreach (var code in new[]
                 {
                     "target_key_evidence_unavailable",
                     "creation_token_expired",
                     "creation_token_invalid",
                     "creation_token_replayed",
                     "creation_target_mismatch"
                 })
        {
            var next = Assert.IsType<string>(method!.Invoke(null, new object?[] { code }));
            Assert.Equal(
                code == "target_key_evidence_unavailable"
                    ? "verify_target_keys"
                    : "refresh_describe_and_reconfirm_create_target",
                next);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // New bilingual code/next-step keys: non-empty, language-distinct and pairwise distinct.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void NewPreflightBilingualKeys_AreNonEmptyAndDistinct()
    {
        var zh = Messages.GetCatalog(AppLanguage.ZhCn);
        var en = Messages.GetCatalog(AppLanguage.EnUs);
        var keys = new[]
        {
            "preflight.code.target_key_evidence_unavailable",
            "preflight.code.creation_token_expired",
            "preflight.code.creation_token_invalid",
            "preflight.code.creation_token_replayed",
            "preflight.code.creation_target_mismatch",
            "preflight.next.verify_target_keys",
            "preflight.next.refresh_describe_and_reconfirm_create_target"
        };

        var zhValues = new List<string>(keys.Length);
        var enValues = new List<string>(keys.Length);
        foreach (var key in keys)
        {
            Assert.True(zh.ContainsKey(key), $"Missing zh-CN key '{key}'.");
            Assert.True(en.ContainsKey(key), $"Missing en-US key '{key}'.");
            var zhValue = zh[key];
            var enValue = en[key];
            Assert.False(string.IsNullOrWhiteSpace(zhValue), $"Empty zh-CN value for '{key}'.");
            Assert.False(string.IsNullOrWhiteSpace(enValue), $"Empty en-US value for '{key}'.");
            Assert.NotEqual(zhValue, enValue);
            zhValues.Add(zhValue);
            enValues.Add(enValue);
        }

        Assert.Equal(keys.Length, zhValues.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(keys.Length, enValues.Distinct(StringComparer.Ordinal).Count());
    }

    // ----- fixture -------------------------------------------------------------------------------

    private static SyncExecutionGateRequest Request(
        LetheWakeConfig config,
        TableSyncConfig table,
        ExecutionPlanBinding binding,
        IProvider provider,
        IRecoveryStore journal,
        PreflightOperation operation,
        string? configVersion = null,
        string? activeTemporaryPartition = null,
        string? activeOperationId = null,
        DateOnly? targetPartitionDay = null,
        RecoveryOperationKind? recoveryOperationOverride = null,
        bool skipSourceStrategy = true) => new()
    {
        Config = config,
        Input = table,
        Output = table,
        TrustedBinding = binding,
        PlanBinding = BindingHash,
        Provider = provider,
        Journal = journal,
        Operation = operation,
        ConfigVersion = configVersion,
        ActiveTemporaryPartition = activeTemporaryPartition,
        ActiveOperationId = activeOperationId,
        TargetPartitionDay = targetPartitionDay,
        RecoveryOperationOverride = recoveryOperationOverride,
        SkipSourceStrategy = skipSourceStrategy
    };

    private static LetheWakeConfig Config(string db, TableSyncConfig table) => new()
    {
        ProjectName = "w2f01-project",
        StateDbPath = db,
        Sources = new Dictionary<string, SourceConnectionConfig>(StringComparer.OrdinalIgnoreCase)
        {
            ["mes_oracle"] = new SourceConnectionConfig
            {
                Kind = SourceKind.Oracle,
                InstanceId = "w2f01-oracle-01"
            }
        },
        Doris = new DorisSinkConfig
        {
            Database = "ods_mfg",
            QueryHost = "127.0.0.1",
            QueryPort = 9030,
            Compression = CompressionKind.None
        },
        Tables = [table]
    };

    private static TableSyncConfig Table(bool withPrimaryKey = true) => new()
    {
        Name = "mes_work_order",
        PipelineId = "mes_work_order",
        Initialization = InitializationMode.RequireFull,
        SourceName = "mes_oracle",
        SourceTable = "WORK_ORDER",
        TargetTable = "ods_mes_work_order",
        Columns = ["ORDER_ID", "QTY", "CREATE_TIME", "UPDATE_TIME"],
        PrimaryKeys = withPrimaryKey ? new List<string> { "ORDER_ID" } : new List<string>(),
        PartitionColumn = "CREATE_TIME",
        UpdateTimeColumn = "UPDATE_TIME",
        Parallelism = 1,
        WriteParallelism = 1,
        BatchRowCount = 5,
        MaxBatchBytes = 16 * 1024 * 1024,
        LookbackSeconds = 120
    };

    private static TargetReadinessFacts Facts(
        TargetReadinessState state, string code, bool? writePrivilegeVerified = true) => new()
    {
        State = state,
        Code = code,
        WritePrivilegeVerified = writePrivilegeVerified,
        EvidenceSource = "target_probe",
        FormatVersion = 1
    };

    private static TargetReadinessFacts ReadyFacts() =>
        Facts(TargetReadinessState.Ready, "target_ready", writePrivilegeVerified: true);

    private static PreflightEvaluationContext Context(PreflightOperation operation) => new()
    {
        Operation = operation,
        ProjectName = "w2f01-project",
        TableName = "mes_work_order",
        TargetTable = "ods_mes_work_order",
        PipelineId = "mes_work_order",
        ConfigVersion = "cfg-w2f01",
        CheckedAtUtc = s_now
    };

    private static TransferBatch Batch(
        string label, BatchStage stage = BatchStage.Dispatched, string? temporaryPartition = null) =>
        new(label, "run-w2f01", SyncMode.Full, "split-1", 0, Digest, ExpectedRows, temporaryPartition, null, stage)
        {
            Binding = BindingHash,
            LayoutHash = "layout-v1",
            SourceRowEnd = 200_000
        };

    private static PendingOperation PendingRepair(string id, string temporary) =>
        new(id, OperationKind.Repair, temporary, OperationState.Replacing, Day: s_day)
        {
            Binding = BindingHash
        };

    private static async Task CommitVerifiedBatchAsync(
        SqliteStateStore store,
        ExecutionPlanBinding binding,
        TransferBatch batch,
        string observationId)
    {
        var verified = batch with { Stage = BatchStage.Verified };
        var anchor = RecoveryBatchAnchor.FromBatch(binding.Identity, binding.ExpectedTarget, verified);
        var commit = new BatchEvidenceCommit
        {
            Identity = binding.Identity,
            Batch = verified,
            Evidence = new BatchEvidence
            {
                ProjectName = anchor.Identity.ProjectName,
                PipelineId = anchor.Identity.PipelineId,
                MappingHash = anchor.Identity.MappingHash,
                TargetKey = anchor.Identity.TargetKey,
                TargetInstance = anchor.Target.TargetInstance,
                TargetDatabase = anchor.Target.TargetDatabase,
                TargetTable = anchor.Target.TargetTable,
                Label = anchor.Label,
                Digest = anchor.Digest,
                Range = anchor.Range,
                Attempt = 1,
                Stage = BatchEvidenceStage.Observed,
                Source = BatchEvidenceSource.LoadStateQuery,
                ObservedAtUtc = s_now,
                RemoteState = "VISIBLE",
                TransactionId = "w2f01-txn",
                Rows = new BatchRowCounts
                {
                    LoadedRows = ExpectedRows,
                    FilteredRows = 0,
                    TotalRows = ExpectedRows,
                    UnselectedRows = 0
                }
            },
            ExpectedTarget = binding.ExpectedTarget,
            ExpectedVersion = 0,
            IdempotencyKey = BatchEvidenceCommitRules.CreateObservationIdempotencyKey(
                anchor.Label, 1, observationId)
        };
        var result = await store.CommitAsync(commit, default);
        Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
        Assert.Equal(1, result.Version);
    }

    private sealed class ProbeSink : SyncEngineServiceTests.FakeDorisSink, ITargetReadinessProbe
    {
        public TargetReadinessFacts Facts { get; set; } = new()
        {
            State = TargetReadinessState.Ready,
            Code = "target_ready",
            WritePrivilegeVerified = true
        };

        public int ProbeCalls { get; private set; }

        public Task<TargetReadinessFacts> ProbeTargetReadinessAsync(
            DorisSinkConfig sink,
            TableSyncConfig table,
            TableSchema? expectedSchema,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            ProbeCalls++;
            return Task.FromResult(Facts);
        }
    }
}
