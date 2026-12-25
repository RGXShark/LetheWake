using LetheWake.Contracts;
using LetheWake.Core.Mapping;
using LetheWake.Core.Planning;
using LetheWake.Sources.MySql;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W2-06 source capability and strategy preflight tests. Every fixture is synthetic and
/// offline; no test calls a database, engine, state store, or any target adapter.
/// </summary>
public sealed class W206StrategyAdvisorTests
{
    private static readonly DateTimeOffset ObservedAt = new(2026, 12, 21, 4, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NumericUnresolved_ListsAllThreeColumns_WithoutSilentFallback()
    {
        var schema = ThreeUndecidedSchema();
        var table = ThreeUndecidedTable();

        var checks = Evaluate(table, schema, null, PreflightOperation.SyncIncremental);
        var item = Assert.Single(checks);

        Assert.Equal(StrategyAdvisor.NumericMappingUnresolvedCode, item.Code);
        Assert.Equal("mapping", item.Category);
        Assert.Equal(PreflightCheckStatus.Unsatisfied, item.Status);
        Assert.True(item.BlocksOperation);
        Assert.Equal(
            new[] { "LEAK_RATE", "CONFIRM_TRANS_RRN", "INV_CLEAN_VERSION" },
            item.AffectedColumns);
        Assert.Equal("confirm_explicit_column_mapping", item.NextStepCode);
        Assert.Equal("numeric_mapping_decision_resolver", item.EvidenceSource);

        // The W1 resolver still exposes advisory candidates. This test proves that the W1
        // policy itself marks them as NeedsConfirmation (not as a lossless default decision).
        var report = NumericMappingDecisionResolver.Default.Resolve(schema, null, CancellationToken.None);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation,
            report.Columns.Single(column => column.Column.Name == "LEAK_RATE").Status);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation,
            report.Columns.Single(column => column.Column.Name == "CONFIRM_TRANS_RRN").Status);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation,
            report.Columns.Single(column => column.Column.Name == "INV_CLEAN_VERSION").Status);
        Assert.All(report.Columns.Where(column => column.Column.Name is
            "LEAK_RATE" or "CONFIRM_TRANS_RRN" or "INV_CLEAN_VERSION"), column =>
        {
            Assert.Null(column.Decision);
            Assert.NotNull(column.Candidate);
        });
    }

    [Fact]
    public void NumericUnresolved_BlocksExactlyWriteDdlAndRepairOperations()
    {
        var schema = ThreeUndecidedSchema();
        var table = ThreeUndecidedTable();

        foreach (var operation in Enum.GetValues<PreflightOperation>())
        {
            var item = SingleCode(
                Evaluate(table, schema, null, operation),
                StrategyAdvisor.NumericMappingUnresolvedCode);
            var expectedBlock = operation is PreflightOperation.SyncFull
                or PreflightOperation.SyncIncremental
                or PreflightOperation.ScheduledSync
                or PreflightOperation.CreateTarget
                or PreflightOperation.RebuildPartition
                or PreflightOperation.InspectAutoHeal;

            Assert.Equal(expectedBlock, item.BlocksOperation);
            Assert.Equal(PreflightCheckStatus.Unsatisfied, item.Status);
        }
    }

    [Fact]
    public void NumericUnresolved_OnlyScansExplicitProjection()
    {
        var schema = ThreeUndecidedSchema();
        var table = ThreeUndecidedTable() with
        {
            Columns = ["ORDER_ID", "UPDATED_AT"]
        };

        var checks = Evaluate(table, schema, HealthyTimeFacts(), PreflightOperation.SyncIncremental);

        Assert.Empty(checks);
    }

    [Fact]
    public void ConfirmedMappings_AllThreeAllowAndPartialConfirmationStillListsRemaining()
    {
        var schema = ThreeUndecidedSchema();
        var table = ThreeUndecidedTable();
        var facts = HealthyTimeFacts();

        var allConfirmed = new ConfirmedMappingResolver(
            "LEAK_RATE", "CONFIRM_TRANS_RRN", "INV_CLEAN_VERSION");
        var allowed = Evaluate(table, schema, facts, PreflightOperation.SyncIncremental,
            mappingResolver: allConfirmed);
        Assert.Empty(allowed);

        var oneConfirmed = new ConfirmedMappingResolver("LEAK_RATE");
        var partial = SingleCode(
            Evaluate(table, schema, facts, PreflightOperation.SyncIncremental, oneConfirmed),
            StrategyAdvisor.NumericMappingUnresolvedCode);
        Assert.Equal(new[] { "CONFIRM_TRANS_RRN", "INV_CLEAN_VERSION" }, partial.AffectedColumns);
        Assert.True(partial.BlocksOperation);
    }

    [Fact]
    public void MlogWithoutSequenceColumn_IsUnsatisfiedForSync_WithSafeAlternatives()
    {
        var healthy = HealthyMlogFacts();
        var facts = healthy with
        {
            Mlog = healthy.Mlog with
            {
                HasSequenceColumn = false,
                DedicatedMlog = true,
                SafeNonZeroStartSequence = null,
                MinObservedSequence = null,
                MaxObservedSequence = null,
                ObservedRowCount = null,
                ObservedRangeUnavailable = false,
                SourceLogCleanupAllowed = false,
                BlockerCode = StrategyAdvisor.MlogSequenceColumnMissingCode
            }
        };
        var table = OracleMlogTable();
        var schema = OracleMlogSchema();

        foreach (var operation in new[]
                 {
                     PreflightOperation.SyncFull,
                     PreflightOperation.SyncIncremental,
                     PreflightOperation.ScheduledSync
                 })
        {
            var checks = Evaluate(table, schema, facts, operation);
            var item = SingleCode(checks, StrategyAdvisor.MlogSequenceColumnMissingCode);
            Assert.Equal("source", item.Category);
            Assert.Equal(PreflightCheckStatus.Unsatisfied, item.Status);
            Assert.True(item.BlocksOperation);
            Assert.Equal("use_full_snapshot_or_add_mlog_sequence", item.NextStepCode);
            Assert.Equal("oracle_capability_probe", item.EvidenceSource);
            Assert.Contains("MAX(SEQUENCE$$)", item.Detail);
            Assert.Equal(IncrementalStrategy.OracleMlog, table.IncrementalStrategy);
            Assert.True(table.DedicatedOracleMlog);
            Assert.Null(table.InitialSequence);
        }

        // Creating a target does not consume MLOG; the source capability item is reported
        // without blocking the DDL-only operation.
        var createTarget = SingleCode(
            Evaluate(table, schema, facts, PreflightOperation.CreateTarget),
            StrategyAdvisor.MlogSequenceColumnMissingCode);
        Assert.False(createTarget.BlocksOperation);
    }

    [Fact]
    public void SharedMlog_IsReportedIndependentlyFromMissingSequenceAndCoverage()
    {
        var healthy = HealthyMlogFacts(dedicated: false);
        var facts = healthy with
        {
            Mlog = healthy.Mlog with
            {
                HasSequenceColumn = false,
                DedicatedMlog = false,
                ObservedRangeUnavailable = true,
                SourceLogCleanupAllowed = false,
                BlockerCode = "mlog_shared_log"
            }
        };
        var schema = OracleMlogSchema();
        var table = OracleMlogTable(dedicated: false, purge: true);

        var checks = Evaluate(table, schema, facts, PreflightOperation.SyncIncremental);

        var missing = SingleCode(checks, StrategyAdvisor.MlogSequenceColumnMissingCode);
        var shared = SingleCode(checks, StrategyAdvisor.MlogSharedNotDedicatedCode);
        var coverage = SingleCode(checks, StrategyAdvisor.MlogCoverageUnobservableCode);
        Assert.Equal(PreflightCheckStatus.Unsatisfied, missing.Status);
        Assert.Equal(PreflightCheckStatus.Unsatisfied, shared.Status);
        Assert.Equal(PreflightCheckStatus.Unknown, coverage.Status);
        Assert.True(missing.BlocksOperation);
        Assert.True(shared.BlocksOperation);
        Assert.True(coverage.BlocksOperation);
        Assert.Equal("use_dedicated_mlog_or_full_snapshot", shared.NextStepCode);
        Assert.Equal("recheck_mlog_coverage", coverage.NextStepCode);
        Assert.Equal("source", shared.Category);
        Assert.Equal("source", coverage.Category);
        Assert.Equal(3, checks.Count(item => item.BlocksOperation));
        Assert.Equal(4, checks.Count);
        Assert.False(SingleCode(checks, "snapshot_alternative").BlocksOperation);
        Assert.Equal(IncrementalStrategy.OracleMlog, table.IncrementalStrategy);
        Assert.True(table.PurgeOracleMlogAfterSync);
    }

    [Fact]
    public void UnobservedCapabilityFacts_AreUnknown_NeverSatisfied()
    {
        var table = OracleMlogTable();
        var schema = OracleMlogSchema();
        foreach (var facts in new SourceCapabilityFacts?[] { null, SourceCapabilityFacts.Unknown })
        {
            var checks = Evaluate(table, schema, facts, PreflightOperation.SyncIncremental);
            var item = SingleCode(checks, StrategyAdvisor.SourceCapabilityUnobservedCode);
            Assert.Equal(PreflightCheckStatus.Unknown, item.Status);
            Assert.True(item.BlocksOperation);
            Assert.Equal("verify_source_capability", item.NextStepCode);
            Assert.DoesNotContain(checks, check => check.Status == PreflightCheckStatus.Satisfied);
            Assert.DoesNotContain(checks, check => check.Code == StrategyAdvisor.MlogSequenceColumnMissingCode);
        }
    }

    [Fact]
    public void PermissionDenied_IsUnsatisfiedForFlagAndForBlockerWithoutFlag()
    {
        var healthy = HealthyMlogFacts();
        var table = OracleMlogTable();
        var schema = OracleMlogSchema();

        var withFlag = healthy with
        {
            TimeBoundary = healthy.TimeBoundary with { PermissionDenied = true },
            BlockerCode = "permission_denied"
        };
        var flagged = SingleCode(
            Evaluate(table, schema, withFlag, PreflightOperation.SyncIncremental),
            StrategyAdvisor.SourcePermissionDeniedCode);
        Assert.Equal(PreflightCheckStatus.Unsatisfied, flagged.Status);
        Assert.True(flagged.BlocksOperation);
        Assert.Equal("verify_source_permissions", flagged.NextStepCode);
        Assert.Contains("PermissionDenied flag is set", flagged.Detail);

        // This is the fake/contradictory permission shape: the boolean says false while the
        // machine blocker still reports permission_denied. It must not be accepted as allowed.
        var blockerOnly = healthy with
        {
            TimeBoundary = healthy.TimeBoundary with
            {
                PermissionDenied = false,
                BlockerCode = "permission_denied"
            },
            BlockerCode = null
        };
        var unflagged = SingleCode(
            Evaluate(table, schema, blockerOnly, PreflightOperation.SyncIncremental),
            StrategyAdvisor.SourcePermissionDeniedCode);
        Assert.Equal(PreflightCheckStatus.Unsatisfied, unflagged.Status);
        Assert.True(unflagged.BlocksOperation);
        Assert.Contains("PermissionDenied flag is false", unflagged.Detail);
    }

    [Fact]
    public void PhysicalStandby_ReadOnlyAndLagUnknown_AreReportedAndPreserveFix03Evidence()
    {
        var healthy = HealthyMlogFacts();
        var facts = healthy with
        {
            TimeBoundary = new SourceTimeBoundaryFacts
            {
                DatabaseRole = SourceDatabaseRole.PhysicalStandby,
                IsReadOnly = true,
                ReplicationLagSeconds = null,
                VisibilityLagSeconds = null,
                SafeVisibleCommitBoundaryUtc = null,
                BlockerCode = StrategyAdvisor.ReplicationLagUnverifiedCode
            },
            Mlog = healthy.Mlog with
            {
                SourceLogCleanupAllowed = false,
                BlockerCode = StrategyAdvisor.SourceReadOnlyCode
            },
            BlockerCode = StrategyAdvisor.SourceReadOnlyCode
        };
        var schema = OracleMlogSchema();
        var table = OracleMlogTable(purge: false);

        var checks = Evaluate(table, schema, facts, PreflightOperation.SyncIncremental);
        var readOnly = SingleCode(checks, StrategyAdvisor.SourceReadOnlyCode);
        var lag = SingleCode(checks, StrategyAdvisor.ReplicationLagUnverifiedCode);

        Assert.Equal(PreflightCheckStatus.Unsatisfied, readOnly.Status);
        Assert.Equal(PreflightCheckStatus.Unknown, lag.Status);
        Assert.False(readOnly.BlocksOperation);
        Assert.True(lag.BlocksOperation);
        Assert.Contains("Fix03", readOnly.Detail, StringComparison.Ordinal);
        Assert.Contains("Fix03", lag.Detail, StringComparison.Ordinal);
        Assert.Contains("Do not assume zero lag", lag.Detail, StringComparison.Ordinal);
        Assert.True(healthy.Mlog.HasSequenceColumn);
        Assert.True(healthy.Mlog.DedicatedMlog);
        Assert.Equal(5000, healthy.Mlog.SafeNonZeroStartSequence);
        Assert.Equal(10, healthy.Mlog.ObservedRowCount);
        Assert.Equal(SourceDatabaseRole.PhysicalStandby, facts.TimeBoundary.DatabaseRole);
        Assert.False(facts.TimeBoundary.PermissionDenied);

        // Only observed read-only cleanup is blocked when purge was requested; no source
        // modification or synthetic checkpoint is introduced anywhere.
        var purgeTable = table with { PurgeOracleMlogAfterSync = true };
        var purgeReadOnly = SingleCode(
            Evaluate(purgeTable, schema, facts, PreflightOperation.SyncIncremental),
            StrategyAdvisor.SourceReadOnlyCode);
        Assert.True(purgeReadOnly.BlocksOperation);

        var unverifiedHealthy = HealthyMlogFacts();
        var unverifiedReadOnlyFacts = unverifiedHealthy with
        {
            TimeBoundary = unverifiedHealthy.TimeBoundary with
            {
                DatabaseRole = SourceDatabaseRole.PhysicalStandby,
                IsReadOnly = null
            },
            Mlog = unverifiedHealthy.Mlog with
            {
                SourceLogCleanupAllowed = false,
                BlockerCode = null
            }
        };
        var unverified = SingleCode(
            Evaluate(table, schema, unverifiedReadOnlyFacts, PreflightOperation.SyncIncremental),
            StrategyAdvisor.SourceReadOnlyCode);
        Assert.Equal(PreflightCheckStatus.Unknown, unverified.Status);
        Assert.True(unverified.BlocksOperation);
    }

    [Fact]
    public void UpdateTimeColumn_MissingAndNotFound_BlockOnlyIncrementalOrScheduled()
    {
        var schema = OracleTimeSchema();
        var healthy = HealthyTimeFacts();

        var missingTable = OracleTimeTable() with { UpdateTimeColumn = null };
        var missingIncremental = SingleCode(
            Evaluate(missingTable, schema, healthy, PreflightOperation.SyncIncremental),
            StrategyAdvisor.UpdateTimeColumnMissingCode);
        Assert.Equal(PreflightCheckStatus.Unsatisfied, missingIncremental.Status);
        Assert.Equal("strategy", missingIncremental.Category);
        Assert.True(missingIncremental.BlocksOperation);
        Assert.Equal("use_full_snapshot_or_configure_update_time_column",
            missingIncremental.NextStepCode);
        Assert.Equal(IncrementalStrategy.UpdateTime, missingTable.IncrementalStrategy);
        Assert.Null(missingTable.UpdateTimeColumn);
        Assert.Null(missingTable.InitialSequence);
        Assert.Contains("UPDATED_AT", missingTable.Columns);

        var missingScheduled = SingleCode(
            Evaluate(missingTable, schema, healthy, PreflightOperation.ScheduledSync),
            StrategyAdvisor.UpdateTimeColumnMissingCode);
        Assert.True(missingScheduled.BlocksOperation);

        var missingFull = SingleCode(
            Evaluate(missingTable, schema, healthy, PreflightOperation.SyncFull),
            StrategyAdvisor.UpdateTimeColumnMissingCode);
        Assert.False(missingFull.BlocksOperation);
        Assert.Equal(IncrementalStrategy.UpdateTime, missingTable.IncrementalStrategy);

        var notFoundTable = OracleTimeTable() with { UpdateTimeColumn = "LAST_MODIFIED_AT" };
        var notFound = SingleCode(
            Evaluate(notFoundTable, schema, healthy, PreflightOperation.SyncIncremental),
            StrategyAdvisor.UpdateTimeColumnNotFoundCode);
        Assert.Equal(PreflightCheckStatus.Unsatisfied, notFound.Status);
        Assert.True(notFound.BlocksOperation);
        Assert.Equal(new[] { "LAST_MODIFIED_AT" }, notFound.AffectedColumns);
        Assert.Equal("reselect_existing_update_time_column", notFound.NextStepCode);
        Assert.DoesNotContain(
            Evaluate(notFoundTable, schema, healthy, PreflightOperation.SyncIncremental),
            check => check.Code == StrategyAdvisor.SourceTimeColumnSemanticsUnknownCode);
    }

    [Fact]
    public void MultipleTimeColumns_AreUnknownAndNeverSwitchTheConfiguredColumnOrStrategy()
    {
        var schema = Schema(
            Number("ORDER_ID", 15, 0, primaryKey: true),
            Temporal("CREATED_AT"),
            Temporal("UPDATED_AT"),
            new ColumnSchema("NOTE", CanonicalType.String, "VARCHAR2", true, MaxLength: 64));
        var table = OracleTimeTable() with
        {
            Columns = ["ORDER_ID", "CREATED_AT", "UPDATED_AT", "NOTE"],
            UpdateTimeColumn = "UPDATED_AT"
        };
        var facts = HealthyTimeFacts();
        var columnsBefore = table.Columns.ToArray();

        var checks = Evaluate(table, schema, facts, PreflightOperation.SyncIncremental);
        var multiple = SingleCode(checks, StrategyAdvisor.MultipleTimeColumnsDetectedCode);
        var semantics = SingleCode(checks, StrategyAdvisor.SourceTimeColumnSemanticsUnknownCode);

        Assert.Equal(PreflightCheckStatus.Unknown, multiple.Status);
        Assert.Equal(PreflightCheckStatus.Unknown, semantics.Status);
        Assert.True(multiple.BlocksOperation);
        Assert.True(semantics.BlocksOperation);
        Assert.Equal(new[] { "CREATED_AT", "UPDATED_AT" }, multiple.AffectedColumns);
        Assert.Equal(new[] { "UPDATED_AT" }, semantics.AffectedColumns);
        Assert.Equal("confirm_explicit_time_column_semantics", multiple.NextStepCode);
        Assert.Equal("confirm_explicit_time_column_semantics", semantics.NextStepCode);
        Assert.Equal("UPDATED_AT", table.UpdateTimeColumn);
        Assert.Equal(IncrementalStrategy.UpdateTime, table.IncrementalStrategy);
        Assert.Equal(columnsBefore, table.Columns);

        var full = Evaluate(table, schema, facts, PreflightOperation.SyncFull);
        Assert.All(full, check => Assert.False(check.BlocksOperation));
        Assert.Contains(full, check => check.Code == StrategyAdvisor.MultipleTimeColumnsDetectedCode);
    }

    [Fact]
    public void MissingPrimaryKey_IsReportedAndSchemaDeclaredKeyIsAccepted()
    {
        var schema = Schema(
            Number("ORDER_ID", 15, 0),
            Temporal("UPDATED_AT"));
        var table = OracleTimeTable() with { PrimaryKeys = [] };
        var facts = HealthyTimeFacts();

        var checks = Evaluate(table, schema, facts, PreflightOperation.SyncIncremental);
        var item = SingleCode(checks, StrategyAdvisor.SourcePrimaryKeyMissingCode);
        Assert.Equal("source", item.Category);
        Assert.Equal(PreflightCheckStatus.Unsatisfied, item.Status);
        Assert.True(item.BlocksOperation);
        Assert.Equal("define_explicit_primary_key", item.NextStepCode);
        Assert.Equal("source_schema_primary_key", item.EvidenceSource);
        Assert.Contains("no primary key is invented", item.Detail, StringComparison.Ordinal);

        foreach (var operation in new[]
                 {
                     PreflightOperation.InspectReadOnly,
                     PreflightOperation.RecoveryVerify
                 })
        {
            var readOnlyCheck = SingleCode(
                Evaluate(table, schema, facts, operation),
                StrategyAdvisor.SourcePrimaryKeyMissingCode);
            Assert.False(readOnlyCheck.BlocksOperation);
        }

        var schemaKeySchema = Schema(
            Number("ORDER_ID", 15, 0, primaryKey: true),
            Temporal("UPDATED_AT"));
        Assert.Empty(Evaluate(table, schemaKeySchema, facts, PreflightOperation.SyncIncremental));
    }

    [Fact]
    public void DeleteRequirement_IsUnsupportedWithoutSequencedDedicatedMlog_AndKeepsReconciliationAlternative()
    {
        var timeSchema = OracleTimeSchema();
        var timeTable = OracleTimeTable();
        var timeFacts = HealthyTimeFacts();

        var checks = Evaluate(timeTable, timeSchema, timeFacts,
            PreflightOperation.SyncIncremental, requiresDeletes: true);
        var item = SingleCode(checks, StrategyAdvisor.StrategyDeleteCaptureUnsupportedCode);
        Assert.Equal("strategy", item.Category);
        Assert.Equal(PreflightCheckStatus.Unsatisfied, item.Status);
        Assert.True(item.BlocksOperation);
        Assert.Equal("use_sequenced_dedicated_mlog_or_periodic_partition_reconciliation",
            item.NextStepCode);
        Assert.Contains("physical deletes", item.Detail, StringComparison.Ordinal);
        Assert.Contains("periodic partition reconciliation", item.Detail, StringComparison.Ordinal);
        Assert.Equal(IncrementalStrategy.UpdateTime, timeTable.IncrementalStrategy);

        foreach (var operation in new[]
                 {
                     PreflightOperation.InspectReadOnly,
                     PreflightOperation.RecoveryVerify
                 })
        {
            var readOnlyCheck = SingleCode(
                Evaluate(timeTable, timeSchema, timeFacts, operation, requiresDeletes: true),
                StrategyAdvisor.StrategyDeleteCaptureUnsupportedCode);
            Assert.False(readOnlyCheck.BlocksOperation);
        }

        // A partition rebuild is the periodic-reconciliation alternative. The delete-capture
        // gap remains visible as a warning, but this operation is not blocked by a silent switch.
        var rebuild = SingleCode(
            Evaluate(timeTable, timeSchema, timeFacts, PreflightOperation.RebuildPartition,
                requiresDeletes: true),
            StrategyAdvisor.StrategyDeleteCaptureUnsupportedCode);
        Assert.False(rebuild.BlocksOperation);

        var mlogTable = OracleMlogTable();
        var mlogFacts = HealthyMlogFacts();
        var mlogSchema = OracleMlogSchema();
        Assert.Empty(Evaluate(mlogTable, mlogSchema, mlogFacts,
            PreflightOperation.SyncIncremental, requiresDeletes: true));

        var missingSequence = mlogFacts with
        {
            Mlog = mlogFacts.Mlog with
            {
                HasSequenceColumn = false,
                BlockerCode = StrategyAdvisor.MlogSequenceColumnMissingCode
            }
        };
        var missingChecks = Evaluate(mlogTable, mlogSchema, missingSequence,
            PreflightOperation.SyncIncremental, requiresDeletes: true);
        Assert.Contains(missingChecks, check =>
            check.Code == StrategyAdvisor.MlogSequenceColumnMissingCode && check.BlocksOperation);
        Assert.Contains(missingChecks, check =>
            check.Code == StrategyAdvisor.StrategyDeleteCaptureUnsupportedCode && check.BlocksOperation);
    }

    [Fact]
    public async Task OldMySqlTimestampPath_RemainsUsableAndUnknownMarkerIsNotClaimedSatisfied()
    {
        var schema = new TableSchema("wms", "INVENTORY",
        [
            new ColumnSchema("ID", CanonicalType.Int64, "bigint", false, IsPrimaryKey: true),
            new ColumnSchema("AMOUNT", CanonicalType.Decimal, "decimal", true, Precision: 18, Scale: 2),
            new ColumnSchema("UPDATED_AT", CanonicalType.DateTime, "datetime", true)
        ], "w206-mysql-schema-v1");
        var table = new TableSyncConfig
        {
            Name = "inventory",
            SourceName = "wms_mysql",
            SourceSchema = "wms",
            SourceTable = "INVENTORY",
            TargetTable = "ods_wms_inventory",
            Columns = ["ID", "AMOUNT", "UPDATED_AT"],
            PrimaryKeys = ["ID"],
            UpdateTimeColumn = "UPDATED_AT",
            IncrementalStrategy = IncrementalStrategy.UpdateTime
        };
        var adapter = new MySqlSourceAdapter();
        var mysqlMarker = await adapter.ProbeCapabilityFactsAsync(
            new SourceConnectionConfig { Kind = SourceKind.MySql }, table, CancellationToken.None);
        Assert.Equal(StrategyAdvisor.MySqlCapabilityFactsUnavailableCode, mysqlMarker.BlockerCode);
        Assert.Equal(SourceDatabaseRole.Unknown, mysqlMarker.TimeBoundary.DatabaseRole);
        Assert.False(mysqlMarker.Mlog.HasSequenceColumn);
        Assert.False(mysqlMarker.Mlog.SourceLogCleanupAllowed);

        var withoutProbe = Evaluate(table, schema, null, PreflightOperation.SyncIncremental);
        Assert.Empty(withoutProbe);

        var withMarker = Evaluate(table, schema, mysqlMarker, PreflightOperation.SyncIncremental);
        var notChecked = Assert.Single(withMarker);
        Assert.Equal(StrategyAdvisor.MySqlCapabilityFactsUnavailableCode, notChecked.Code);
        Assert.Equal(PreflightCheckStatus.NotChecked, notChecked.Status);
        Assert.Equal("source", notChecked.Category);
        Assert.Equal("mysql_capability_probe", notChecked.EvidenceSource);
        Assert.False(notChecked.BlocksOperation);
        Assert.DoesNotContain(withMarker, check => check.Status == PreflightCheckStatus.Satisfied);
        Assert.DoesNotContain(withMarker, check =>
            check.Code == StrategyAdvisor.SourcePermissionDeniedCode ||
            check.Code == StrategyAdvisor.ReplicationLagUnverifiedCode ||
            check.Code == StrategyAdvisor.MlogSequenceColumnMissingCode);

        var report = PreflightEvaluator.Evaluate(new PreflightEvaluationContext
        {
            Operation = PreflightOperation.SyncIncremental,
            TableName = table.Name,
            TargetTable = table.TargetTable
        }, withMarker);
        Assert.Equal(PreflightVerdict.Ready, report.Verdict);
        Assert.Contains("sync_incremental", report.AllowedActions);

        var misconfiguredMlog = table with
        {
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_INVENTORY"
        };
        var mlogMarker = SingleCode(
            Evaluate(misconfiguredMlog, schema, mysqlMarker, PreflightOperation.SyncIncremental),
            StrategyAdvisor.MySqlCapabilityFactsUnavailableCode);
        Assert.Equal(PreflightCheckStatus.Unknown, mlogMarker.Status);
        Assert.True(mlogMarker.BlocksOperation);
        Assert.Equal("mysql_capability_probe", mlogMarker.EvidenceSource);
        Assert.Equal("verify_source_provider_supports_oracle_mlog", mlogMarker.NextStepCode);
    }

    [Fact]
    public void UpdateTimeTimeBoundary_FutureAndPermission_ReportButDoNotBlockFullSnapshot()
    {
        var schema = OracleTimeSchema();
        var table = OracleTimeTable();
        var healthy = HealthyTimeFacts();

        var futureFacts = healthy with
        {
            TimeBoundary = healthy.TimeBoundary with { FutureTimestampObserved = true }
        };
        var futureIncremental = SingleCode(
            Evaluate(table, schema, futureFacts, PreflightOperation.SyncIncremental),
            StrategyAdvisor.SourceTimeInFutureCode);
        Assert.Equal(PreflightCheckStatus.Unsatisfied, futureIncremental.Status);
        Assert.True(futureIncremental.BlocksOperation);
        Assert.Equal("verify_source_clock", futureIncremental.NextStepCode);
        var futureFull = SingleCode(
            Evaluate(table, schema, futureFacts, PreflightOperation.SyncFull),
            StrategyAdvisor.SourceTimeInFutureCode);
        Assert.False(futureFull.BlocksOperation);

        var deniedFacts = healthy with
        {
            TimeBoundary = healthy.TimeBoundary with { PermissionDenied = false, BlockerCode = "permission_denied" },
            BlockerCode = "permission_denied"
        };
        var deniedIncremental = SingleCode(
            Evaluate(table, schema, deniedFacts, PreflightOperation.SyncIncremental),
            StrategyAdvisor.SourcePermissionDeniedCode);
        Assert.Equal(PreflightCheckStatus.Unsatisfied, deniedIncremental.Status);
        Assert.True(deniedIncremental.BlocksOperation);
        var deniedFull = SingleCode(
            Evaluate(table, schema, deniedFacts, PreflightOperation.SyncFull),
            StrategyAdvisor.SourcePermissionDeniedCode);
        Assert.False(deniedFull.BlocksOperation);
    }

    [Fact]
    public void UpdateTimeBoundary_MissingLagAndSafeBoundary_IsUnknown_NotGuessedAsZero()
    {
        var schema = OracleTimeSchema();
        var table = OracleTimeTable();
        var facts = HealthyTimeFacts() with
        {
            TimeBoundary = new SourceTimeBoundaryFacts
            {
                DatabaseRole = SourceDatabaseRole.Primary,
                IsReadOnly = false,
                ReplicationLagSeconds = null,
                VisibilityLagSeconds = null,
                SafeVisibleCommitBoundaryUtc = null,
                BlockerCode = null
            }
        };

        var incremental = SingleCode(
            Evaluate(table, schema, facts, PreflightOperation.SyncIncremental),
            StrategyAdvisor.ReplicationLagUnverifiedCode);
        Assert.Equal(PreflightCheckStatus.Unknown, incremental.Status);
        Assert.True(incremental.BlocksOperation);
        Assert.Equal("verify_replication_lag_and_visibility_boundary", incremental.NextStepCode);
        Assert.Contains("No zero lag", incremental.Detail, StringComparison.Ordinal);
        Assert.Equal(SourceDatabaseRole.Primary, facts.TimeBoundary.DatabaseRole);
        Assert.Null(facts.TimeBoundary.SafeVisibleCommitBoundaryUtc);
    }

    [Fact]
    public void AllIndependentUpdateTimeFindings_AreReturnedTogether_WithoutSwallowing()
    {
        var schema = Schema(
            Number("ORDER_ID", 15, 0),
            Number("LEAK_RATE", null, 20),
            Number("CONFIRM_TRANS_RRN", null, null),
            Number("INV_CLEAN_VERSION", null, null),
            Temporal("CREATED_AT"),
            Temporal("UPDATED_AT"),
            new ColumnSchema("NOTE", CanonicalType.String, "VARCHAR2", true, MaxLength: 64));
        var table = OracleTimeTable() with
        {
            Name = "independent_findings",
            Columns = ["ORDER_ID", "LEAK_RATE", "CONFIRM_TRANS_RRN", "INV_CLEAN_VERSION",
                "CREATED_AT", "UPDATED_AT", "NOTE"],
            PrimaryKeys = [],
            UpdateTimeColumn = null
        };

        var checks = Evaluate(table, schema, null, PreflightOperation.SyncIncremental,
            requiresDeletes: true);

        var numeric = SingleCode(checks, StrategyAdvisor.NumericMappingUnresolvedCode);
        Assert.Equal(
            new[] { "LEAK_RATE", "CONFIRM_TRANS_RRN", "INV_CLEAN_VERSION" },
            numeric.AffectedColumns);
        Assert.Equal(PreflightCheckStatus.Unsatisfied, numeric.Status);
        Assert.True(numeric.BlocksOperation);

        Assert.Equal(PreflightCheckStatus.Unsatisfied,
            SingleCode(checks, StrategyAdvisor.UpdateTimeColumnMissingCode).Status);
        Assert.Equal(PreflightCheckStatus.Unknown,
            SingleCode(checks, StrategyAdvisor.MultipleTimeColumnsDetectedCode).Status);
        Assert.Equal(PreflightCheckStatus.Unknown,
            SingleCode(checks, StrategyAdvisor.SourceTimeColumnSemanticsUnknownCode).Status);
        Assert.Equal(PreflightCheckStatus.Unsatisfied,
            SingleCode(checks, StrategyAdvisor.SourcePrimaryKeyMissingCode).Status);
        Assert.Equal(PreflightCheckStatus.Unsatisfied,
            SingleCode(checks, StrategyAdvisor.StrategyDeleteCaptureUnsupportedCode).Status);

        Assert.All(checks, check => Assert.True(check.BlocksOperation));
        Assert.Equal(6, checks.Count);
        Assert.Equal(6, checks.Select(check => check.Code).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(IncrementalStrategy.UpdateTime, table.IncrementalStrategy);
        Assert.Null(table.UpdateTimeColumn);
        Assert.Null(table.InitialSequence);
    }

    [Fact]
    public void InspectReadOnlyAndRecoveryVerify_AreNeverBlocked_AndStillExposeAllFindings()
    {
        var schema = Schema(
            Number("ORDER_ID", 15, 0),
            Number("LEAK_RATE", null, 20),
            Number("CONFIRM_TRANS_RRN", null, null),
            Number("INV_CLEAN_VERSION", null, null),
            Temporal("UPDATED_AT"));
        var table = OracleMlogTable(dedicated: false, purge: true) with
        {
            Columns = ["ORDER_ID", "LEAK_RATE", "CONFIRM_TRANS_RRN", "INV_CLEAN_VERSION", "UPDATED_AT"],
            PrimaryKeys = []
        };
        var healthy = HealthyMlogFacts(dedicated: false);
        var facts = healthy with
        {
            TimeBoundary = new SourceTimeBoundaryFacts
            {
                DatabaseRole = SourceDatabaseRole.PhysicalStandby,
                IsReadOnly = null,
                ReplicationLagSeconds = null,
                VisibilityLagSeconds = null,
                SafeVisibleCommitBoundaryUtc = null,
                PermissionDenied = false,
                BlockerCode = "permission_denied"
            },
            Mlog = healthy.Mlog with
            {
                HasSequenceColumn = false,
                DedicatedMlog = false,
                ObservedRangeUnavailable = true,
                SourceLogCleanupAllowed = false,
                BlockerCode = null
            },
            BlockerCode = null
        };

        foreach (var operation in new[]
                 {
                     PreflightOperation.InspectReadOnly,
                     PreflightOperation.RecoveryVerify
                 })
        {
            var checks = Evaluate(table, schema, facts, operation, requiresDeletes: true);
            Assert.NotEmpty(checks);
            Assert.All(checks, check => Assert.False(check.BlocksOperation));

            var numeric = SingleCode(checks, StrategyAdvisor.NumericMappingUnresolvedCode);
            Assert.Equal(PreflightCheckStatus.Unsatisfied, numeric.Status);
            Assert.False(numeric.BlocksOperation);
            Assert.Equal(
                new[] { "LEAK_RATE", "CONFIRM_TRANS_RRN", "INV_CLEAN_VERSION" },
                numeric.AffectedColumns);
            Assert.Contains(checks, check => check.Code == StrategyAdvisor.SourcePrimaryKeyMissingCode);
            Assert.Contains(checks, check => check.Code == StrategyAdvisor.StrategyDeleteCaptureUnsupportedCode);
            Assert.Contains(checks, check => check.Code == StrategyAdvisor.MlogSharedNotDedicatedCode);
            Assert.Contains(checks, check => check.Code == StrategyAdvisor.SourcePermissionDeniedCode);
            Assert.Contains(checks, check => check.Code == StrategyAdvisor.SourceReadOnlyCode);
            Assert.Contains(checks, check => check.Code == StrategyAdvisor.ReplicationLagUnverifiedCode);

            var report = PreflightEvaluator.Evaluate(new PreflightEvaluationContext
            {
                Operation = operation,
                TableName = table.Name,
                TargetTable = table.TargetTable
            }, checks);
            Assert.False(report.IsBlocked);
            Assert.Contains(
                operation == PreflightOperation.InspectReadOnly
                    ? PreflightEvaluator.InspectReadOnlyAction
                    : PreflightEvaluator.RecoveryVerifyAction,
                report.AllowedActions);
        }
    }

    [Fact]
    public void Evaluate_IsPure_AndDoesNotMutateConfigOrCreateWatermarkState()
    {
        var healthy = HealthyMlogFacts();
        var facts = healthy with
        {
            Mlog = healthy.Mlog with
            {
                HasSequenceColumn = false,
                BlockerCode = StrategyAdvisor.MlogSequenceColumnMissingCode
            }
        };
        var schema = OracleMlogSchema();
        var table = OracleMlogTable(dedicated: true, purge: false);
        var columnsBefore = table.Columns.ToArray();
        var keysBefore = table.PrimaryKeys.ToArray();
        var schemaColumnsBefore = schema.Columns.ToArray();
        var factsBefore = facts;

        var first = Evaluate(table, schema, facts, PreflightOperation.ScheduledSync, requiresDeletes: true);
        var second = Evaluate(table, schema, facts, PreflightOperation.ScheduledSync, requiresDeletes: true);

        Assert.NotEmpty(first);
        Assert.NotEmpty(second);
        Assert.Equal(first.Select(check => check.Code), second.Select(check => check.Code));
        Assert.Equal(columnsBefore, table.Columns);
        Assert.Equal(keysBefore, table.PrimaryKeys);
        Assert.Equal(schemaColumnsBefore, schema.Columns);
        Assert.Equal(factsBefore, facts);
        Assert.Equal("UPDATED_AT", table.UpdateTimeColumn);
        Assert.Equal(IncrementalStrategy.OracleMlog, table.IncrementalStrategy);
        Assert.Equal("MLOG$_ORDERS", table.OracleMlogTable);
        Assert.True(table.DedicatedOracleMlog);
        Assert.False(table.PurgeOracleMlogAfterSync);
        Assert.Null(table.InitialSequence);
        Assert.Null(table.InitialTime);
        Assert.All(first, check => Assert.IsType<PreflightCheckItem>(check));
    }

    private static TableSchema ThreeUndecidedSchema() => Schema(
        Number("ORDER_ID", 15, 0, primaryKey: true),
        Number("LEAK_RATE", null, 20),
        Number("CONFIRM_TRANS_RRN", null, null),
        Number("INV_CLEAN_VERSION", null, null),
        Number("QTY", 18, 4),
        Temporal("UPDATED_AT"));

    private static TableSyncConfig ThreeUndecidedTable() => OracleTimeTable() with
    {
        Name = "measurements",
        SourceTable = "MEASUREMENTS",
        TargetTable = "ods_mes_measurements",
        Columns =
        [
            "ORDER_ID", "LEAK_RATE", "CONFIRM_TRANS_RRN", "INV_CLEAN_VERSION", "QTY", "UPDATED_AT"
        ]
    };

    private static TableSchema OracleTimeSchema() => Schema(
        Number("ORDER_ID", 15, 0, primaryKey: true),
        Temporal("UPDATED_AT"));

    private static TableSchema OracleMlogSchema() => OracleTimeSchema();

    private static TableSyncConfig OracleTimeTable() => new()
    {
        Name = "orders",
        SourceName = "mes_oracle",
        SourceSchema = "MES",
        SourceTable = "ORDERS",
        TargetTable = "ods_orders",
        Columns = ["ORDER_ID", "UPDATED_AT"],
        PrimaryKeys = ["ORDER_ID"],
        UpdateTimeColumn = "UPDATED_AT",
        IncrementalStrategy = IncrementalStrategy.UpdateTime
    };

    private static TableSyncConfig OracleMlogTable(bool dedicated = true, bool purge = false) =>
        OracleTimeTable() with
        {
            IncrementalStrategy = IncrementalStrategy.OracleMlog,
            OracleMlogTable = "MLOG$_ORDERS",
            DedicatedOracleMlog = dedicated,
            PurgeOracleMlogAfterSync = purge
        };

    private static SourceCapabilityFacts HealthyTimeFacts() => new()
    {
        TimeBoundary = new SourceTimeBoundaryFacts
        {
            DatabaseRole = SourceDatabaseRole.Primary,
            IsReadOnly = false,
            ReplicationLagSeconds = 0,
            VisibilityLagSeconds = 0,
            SafeVisibleCommitBoundaryUtc = ObservedAt.AddMinutes(-1)
        },
        Mlog = new SourceMlogSequenceFacts
        {
            HasSequenceColumn = true,
            DedicatedMlog = true,
            SourceLogCleanupAllowed = true
        },
        BlockerCode = null
    };

    private static SourceCapabilityFacts HealthyMlogFacts(bool dedicated = true) => new()
    {
        TimeBoundary = new SourceTimeBoundaryFacts
        {
            DatabaseRole = SourceDatabaseRole.Primary,
            IsReadOnly = false,
            ReplicationLagSeconds = 0,
            VisibilityLagSeconds = 0,
            SafeVisibleCommitBoundaryUtc = ObservedAt.AddMinutes(5)
        },
        Mlog = new SourceMlogSequenceFacts
        {
            HasSequenceColumn = true,
            DedicatedMlog = dedicated,
            SafeNonZeroStartSequence = 5000,
            MinObservedSequence = 5001,
            MaxObservedSequence = 5010,
            ObservedRowCount = 10,
            ObservedRangeUnavailable = false,
            SourceLogCleanupAllowed = dedicated
        },
        BlockerCode = dedicated ? null : "mlog_shared_log"
    };

    private static ColumnSchema Number(
        string name,
        int? precision,
        int? scale,
        bool primaryKey = false) => new(
        name,
        CanonicalType.Decimal,
        "NUMBER",
        Nullable: !primaryKey,
        Precision: precision,
        Scale: scale,
        IsPrimaryKey: primaryKey);

    private static ColumnSchema Temporal(
        string name,
        string native = "DATE") => new(
        name,
        CanonicalType.DateTime,
        native,
        true);

    private static TableSchema Schema(params ColumnSchema[] columns) =>
        new("MES", "ORDERS", columns, "w206-schema-v1");

    private static IReadOnlyList<PreflightCheckItem> Evaluate(
        TableSyncConfig table,
        TableSchema? schema,
        SourceCapabilityFacts? facts,
        PreflightOperation operation,
        IMappingDecisionResolver? mappingResolver = null,
        bool requiresDeletes = false) =>
        StrategyAdvisor.Evaluate(table, schema, facts, operation, mappingResolver, requiresDeletes);

    private static PreflightCheckItem SingleCode(
        IReadOnlyList<PreflightCheckItem> checks,
        string code) =>
        Assert.Single(checks, check => string.Equals(check.Code, code, StringComparison.Ordinal));

    private sealed class ConfirmedMappingResolver : IMappingDecisionResolver
    {
        private readonly HashSet<string> _confirmed;

        public ConfirmedMappingResolver(params string[] confirmed)
        {
            _confirmed = new HashSet<string>(confirmed, StringComparer.Ordinal);
        }

        public MappingResolutionReport Resolve(
            TableSchema schema,
            IReadOnlyList<MappingOverride>? overrides,
            CancellationToken ct)
        {
            var baseline = NumericMappingDecisionResolver.Default.Resolve(schema, overrides, ct);
            var columns = new List<MappingResolution>(baseline.Columns.Count);
            foreach (var resolution in baseline.Columns)
            {
                ct.ThrowIfCancellationRequested();
                if (!_confirmed.Contains(resolution.Column.Name))
                {
                    columns.Add(resolution);
                    continue;
                }

                var column = resolution.Column;
                var target = column.Name switch
                {
                    "LEAK_RATE" => "DECIMAL(38,20)",
                    "CONFIRM_TRANS_RRN" => "STRING",
                    "INV_CLEAN_VERSION" => "DECIMAL(38,0)",
                    _ => throw new InvalidOperationException("w206_unexpected_confirmed_column")
                };
                columns.Add(new MappingResolution
                {
                    Column = column,
                    Status = MappingResolutionStatus.Decided,
                    Decision = new MappingDecision
                    {
                        SourceColumn = column.Name,
                        NativeType = column.NativeType,
                        Precision = column.Precision,
                        Scale = column.Scale,
                        TargetType = target,
                        RuleSource = MappingRuleSource.Confirmed,
                        IsLossy = true,
                        ConfirmationReason = "w2-06 synthetic explicit operator confirmation",
                        Fingerprint = "w206-confirmed:" + column.Name,
                        TargetCanonicalType = target == "STRING"
                            ? CanonicalType.String
                            : CanonicalType.Decimal
                    }
                });
            }

            return baseline with { Columns = columns };
        }
    }
}
