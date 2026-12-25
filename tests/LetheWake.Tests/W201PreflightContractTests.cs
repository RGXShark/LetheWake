using LetheWake.Contracts;
using LetheWake.Core.Diagnostics;
using LetheWake.Core.Localization;
using LetheWake.Core.Planning;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W2-01 contract tests: frozen enum values, independent checks that are never collapsed,
/// operation-specific target-readiness policy, metadata-versus-write-privilege honesty, report
/// redaction, legacy probe compatibility, config round-trips and bilingual key coverage.
/// </summary>
public sealed class W201PreflightContractTests
{
    private static readonly DateTimeOffset s_checkedAt = new(2026, 12, 21, 7, 30, 0, TimeSpan.Zero);

    [Fact]
    public void FrozenEnumValues_MatchTheSharedContract()
    {
        Assert.Equal(1, (int)PreflightOperation.SyncFull);
        Assert.Equal(2, (int)PreflightOperation.SyncIncremental);
        Assert.Equal(3, (int)PreflightOperation.ScheduledSync);
        Assert.Equal(4, (int)PreflightOperation.InspectReadOnly);
        Assert.Equal(5, (int)PreflightOperation.InspectAutoHeal);
        Assert.Equal(6, (int)PreflightOperation.RebuildPartition);
        Assert.Equal(7, (int)PreflightOperation.RecoveryVerify);
        Assert.Equal(8, (int)PreflightOperation.CreateTarget);

        Assert.Equal(1, (int)PreflightCheckStatus.Satisfied);
        Assert.Equal(2, (int)PreflightCheckStatus.Unsatisfied);
        Assert.Equal(3, (int)PreflightCheckStatus.Unknown);
        Assert.Equal(4, (int)PreflightCheckStatus.NotChecked);

        Assert.Equal(1, (int)PreflightVerdict.Ready);
        Assert.Equal(2, (int)PreflightVerdict.Blocked);
        Assert.Equal(3, (int)PreflightVerdict.NeedsVerification);
        Assert.Equal(4, (int)PreflightVerdict.AllowedWithWarnings);

        Assert.Equal(1, (int)TargetReadinessState.Ready);
        Assert.Equal(2, (int)TargetReadinessState.TableMissing);
        Assert.Equal(3, (int)TargetReadinessState.DatabaseMissing);
        Assert.Equal(4, (int)TargetReadinessState.PermissionDenied);
        Assert.Equal(5, (int)TargetReadinessState.AuthenticationFailed);
        Assert.Equal(6, (int)TargetReadinessState.ConnectionUnavailable);
        Assert.Equal(7, (int)TargetReadinessState.Timeout);
        Assert.Equal(8, (int)TargetReadinessState.SchemaMismatch);
        Assert.Equal(9, (int)TargetReadinessState.MetadataUnavailable);
        Assert.Equal(10, (int)TargetReadinessState.Unknown);

        var column = new TargetColumnFact("AMOUNT", "DECIMAL", false, null, 3, Precision: 18, Scale: 2);
        Assert.Equal(3, column.Ordinal);
        Assert.Null(column.Length);
        Assert.Equal(18, column.Precision);
        Assert.Equal(2, column.Scale);

        var mismatch = new TargetSchemaMismatchFact("AMOUNT", "target_column_capacity_insufficient");
        Assert.Null(mismatch.Expected);
        Assert.Null(mismatch.Actual);

        var facts = new TargetReadinessFacts { State = TargetReadinessState.TableMissing, Code = "target_table_missing" };
        Assert.Empty(facts.Columns);
        Assert.Empty(facts.MissingColumns);
        Assert.Empty(facts.SchemaMismatches);
        Assert.Equal("target_probe", facts.EvidenceSource);
        Assert.Equal(1, facts.FormatVersion);
    }

    [Fact]
    public void ThreeUnresolvedNumericColumnsAndTargetMissing_AreAllRetained()
    {
        var unresolvedColumns = new[] { "AMOUNT", "TAX_AMOUNT", "DISCOUNT_AMOUNT" };
        var checks = unresolvedColumns.Select(column => new PreflightCheckItem
        {
            Code = "source_numeric_mapping_unresolved",
            Category = "mapping",
            Status = PreflightCheckStatus.Unknown,
            BlocksOperation = true,
            EvidenceSource = "oracle_capability_probe",
            AffectedColumns = [column],
            NextStepCode = "confirm_explicit_column_mapping"
        }).ToList();
        checks.AddRange(PreflightEvaluator.FromTargetReadiness(
            PreflightOperation.SyncFull,
            Facts(TargetReadinessState.TableMissing, "target_table_missing"),
            targetSupportsProbe: true));

        var report = PreflightEvaluator.Evaluate(Context(PreflightOperation.SyncFull), checks);

        Assert.Equal(4, report.Checks.Count);
        Assert.Equal(3, report.Checks.Count(check => check.Code == "source_numeric_mapping_unresolved"));
        var reportedColumns = report.Checks
            .Where(check => check.Code == "source_numeric_mapping_unresolved")
            .SelectMany(check => check.AffectedColumns)
            .ToArray();
        Assert.Equal(unresolvedColumns, reportedColumns);
        Assert.Contains(report.Checks, check =>
            check.Code == "target_table_missing" &&
            check.Status == PreflightCheckStatus.Unsatisfied &&
            check.BlocksOperation);
        Assert.Equal(PreflightVerdict.Blocked, report.Verdict);
        Assert.True(report.IsBlocked);
        Assert.Equal("source_numeric_mapping_unresolved", report.PrimaryBlockerCode);
        Assert.Contains("sync_full", report.BlockedActions);
        Assert.DoesNotContain("sync_full", report.AllowedActions);
        Assert.Contains("inspect_readonly", report.AllowedActions);
        Assert.Contains("recovery_verify", report.AllowedActions);
        Assert.Equal(s_checkedAt, report.CheckedAtUtc);
        Assert.Equal(1, report.FormatVersion);
    }

    [Fact]
    public void CanonicalSingleNumericMappingItemWithThreeColumnsAndTargetMissing_AreBothRetained()
    {
        var checks = new List<PreflightCheckItem>
        {
            new()
            {
                Code = "source_numeric_mapping_unresolved",
                Category = "mapping",
                Status = PreflightCheckStatus.Unknown,
                BlocksOperation = true,
                EvidenceSource = "oracle_capability_probe",
                AffectedColumns = ["AMOUNT", "TAX_AMOUNT", "DISCOUNT_AMOUNT"],
                NextStepCode = "confirm_explicit_column_mapping"
            }
        };
        checks.AddRange(PreflightEvaluator.FromTargetReadiness(
            PreflightOperation.SyncFull,
            Facts(TargetReadinessState.TableMissing, "target_table_missing"),
            targetSupportsProbe: true));

        var report = PreflightEvaluator.Evaluate(Context(PreflightOperation.SyncFull), checks);

        Assert.Equal(2, report.Checks.Count);
        var mapping = report.Checks.Single(check => check.Code == "source_numeric_mapping_unresolved");
        Assert.Equal(["AMOUNT", "TAX_AMOUNT", "DISCOUNT_AMOUNT"], mapping.AffectedColumns);
        Assert.Equal(PreflightCheckStatus.Unknown, mapping.Status);
        Assert.True(mapping.BlocksOperation);
        Assert.Contains(report.Checks, check =>
            check.Code == "target_table_missing" &&
            check.Status == PreflightCheckStatus.Unsatisfied &&
            check.BlocksOperation);
        Assert.Equal(PreflightVerdict.Blocked, report.Verdict);
        Assert.Equal("source_numeric_mapping_unresolved", report.PrimaryBlockerCode);
        Assert.Contains("sync_full", report.BlockedActions);
        Assert.DoesNotContain("sync_full", report.AllowedActions);
    }

    [Fact]
    public void MutatingOperations_AllBlockOnMissingTarget()
    {
        var operations = new[]
        {
            PreflightOperation.SyncFull,
            PreflightOperation.SyncIncremental,
            PreflightOperation.ScheduledSync,
            PreflightOperation.InspectAutoHeal,
            PreflightOperation.RebuildPartition
        };

        foreach (var operation in operations)
        {
            var checks = PreflightEvaluator.FromTargetReadiness(
                operation,
                Facts(TargetReadinessState.TableMissing, "target_table_missing"),
                targetSupportsProbe: true);
            var check = Assert.Single(checks);
            Assert.Equal("target_table_missing", check.Code);
            Assert.Equal("target", check.Category);
            Assert.Equal(PreflightCheckStatus.Unsatisfied, check.Status);
            Assert.True(check.BlocksOperation);
            Assert.Equal("create_missing_target_table", check.NextStepCode);

            var report = PreflightEvaluator.Evaluate(Context(operation), checks);
            Assert.Equal(PreflightVerdict.Blocked, report.Verdict);
            Assert.True(report.IsBlocked);
            Assert.NotEmpty(report.BlockedActions);
            Assert.Contains("inspect_readonly", report.AllowedActions);
            Assert.Contains("recovery_verify", report.AllowedActions);
        }
    }

    [Fact]
    public void ReadOnlyInspectionAndRecoveryVerification_AreNotBlockedByTargetWriteChecks()
    {
        var operations = new[]
        {
            PreflightOperation.InspectReadOnly,
            PreflightOperation.RecoveryVerify
        };

        foreach (var operation in operations)
        {
            var missingChecks = PreflightEvaluator.FromTargetReadiness(
                operation,
                Facts(TargetReadinessState.TableMissing, "target_table_missing"),
                targetSupportsProbe: true);
            var missing = Assert.Single(missingChecks);
            Assert.False(missing.BlocksOperation);
            Assert.Equal(PreflightCheckStatus.Unsatisfied, missing.Status);
            var missingReport = PreflightEvaluator.Evaluate(Context(operation), missingChecks);
            Assert.Equal(PreflightVerdict.AllowedWithWarnings, missingReport.Verdict);
            Assert.False(missingReport.IsBlocked);
            Assert.Empty(missingReport.BlockedActions);
            Assert.Contains(operation == PreflightOperation.InspectReadOnly ? "inspect_readonly" : "recovery_verify",
                missingReport.AllowedActions);

            var readyChecks = PreflightEvaluator.FromTargetReadiness(
                operation,
                Facts(TargetReadinessState.Ready, "target_ready", writePrivilegeVerified: null),
                targetSupportsProbe: true);
            Assert.Equal(2, readyChecks.Count);
            Assert.All(readyChecks, check => Assert.False(check.BlocksOperation));
            Assert.Contains(readyChecks, check =>
                check.Code == "target_write_privilege_unknown" &&
                check.Status == PreflightCheckStatus.Unknown &&
                !check.BlocksOperation);
            var readyReport = PreflightEvaluator.Evaluate(Context(operation), readyChecks);
            Assert.False(readyReport.IsBlocked);
            Assert.Empty(readyReport.BlockedActions);
            Assert.Contains(operation == PreflightOperation.InspectReadOnly ? "inspect_readonly" : "recovery_verify",
                readyReport.AllowedActions);
        }
    }

    [Fact]
    public void DescribeReady_NeverClaimsWritePrivilegeWasVerified()
    {
        var unknownChecks = PreflightEvaluator.FromTargetReadiness(
            PreflightOperation.SyncFull,
            Facts(TargetReadinessState.Ready, "target_ready", writePrivilegeVerified: null),
            targetSupportsProbe: true);

        Assert.Equal(["target_ready", "target_write_privilege_unknown"], unknownChecks.Select(check => check.Code).ToArray());
        Assert.Equal(PreflightCheckStatus.Satisfied, unknownChecks[0].Status);
        Assert.False(unknownChecks[0].BlocksOperation);
        Assert.Equal(PreflightCheckStatus.Unknown, unknownChecks[1].Status);
        Assert.False(unknownChecks[1].BlocksOperation);

        var unknownReport = PreflightEvaluator.Evaluate(Context(PreflightOperation.SyncFull), unknownChecks);
        Assert.Equal(PreflightVerdict.NeedsVerification, unknownReport.Verdict);
        Assert.False(unknownReport.IsBlocked);
        Assert.Null(unknownReport.PrimaryBlockerCode);
        Assert.DoesNotContain("sync_full", unknownReport.AllowedActions);
        Assert.Contains("sync_full", unknownReport.BlockedActions);
        Assert.Contains("inspect_readonly", unknownReport.AllowedActions);

        var verifiedChecks = PreflightEvaluator.FromTargetReadiness(
            PreflightOperation.SyncFull,
            Facts(TargetReadinessState.Ready, "target_ready", writePrivilegeVerified: true),
            targetSupportsProbe: true);
        var verified = Assert.Single(verifiedChecks);
        Assert.Equal("target_ready", verified.Code);
        var verifiedReport = PreflightEvaluator.Evaluate(Context(PreflightOperation.SyncFull), verifiedChecks);
        Assert.Equal(PreflightVerdict.Ready, verifiedReport.Verdict);
        Assert.Contains("sync_full", verifiedReport.AllowedActions);
        Assert.Empty(verifiedReport.BlockedActions);

        var deniedChecks = PreflightEvaluator.FromTargetReadiness(
            PreflightOperation.SyncFull,
            Facts(TargetReadinessState.Ready, "target_ready", writePrivilegeVerified: false),
            targetSupportsProbe: true);
        Assert.Equal(["target_ready", "target_permission_denied"], deniedChecks.Select(check => check.Code).ToArray());
        Assert.True(deniedChecks[1].BlocksOperation);
        var deniedReport = PreflightEvaluator.Evaluate(Context(PreflightOperation.SyncFull), deniedChecks);
        Assert.Equal(PreflightVerdict.Blocked, deniedReport.Verdict);
        Assert.Contains("sync_full", deniedReport.BlockedActions);
    }

    [Fact]
    public void CreateTarget_OnlyAllowsMissingTable_AndNeverModifiesExistingTables()
    {
        var missingChecks = PreflightEvaluator.FromTargetReadiness(
            PreflightOperation.CreateTarget,
            Facts(TargetReadinessState.TableMissing, "target_table_missing"),
            targetSupportsProbe: true);
        var missing = Assert.Single(missingChecks);
        Assert.Equal("target_table_missing_creatable", missing.Code);
        Assert.Equal(PreflightCheckStatus.Satisfied, missing.Status);
        Assert.False(missing.BlocksOperation);
        var missingReport = PreflightEvaluator.Evaluate(Context(PreflightOperation.CreateTarget), missingChecks);
        Assert.Equal(PreflightVerdict.Ready, missingReport.Verdict);
        Assert.Contains("create_target", missingReport.AllowedActions);
        Assert.Empty(missingReport.BlockedActions);

        var existingStates = new[] { TargetReadinessState.Ready, TargetReadinessState.SchemaMismatch };
        foreach (var state in existingStates)
        {
            var existingChecks = PreflightEvaluator.FromTargetReadiness(
                PreflightOperation.CreateTarget,
                Facts(
                    state,
                    state == TargetReadinessState.Ready ? "target_ready" : "target_columns_missing",
                    missingColumns: ["AMOUNT"],
                    mismatches: [new TargetSchemaMismatchFact("AMOUNT", "target_column_capacity_insufficient")]),
                targetSupportsProbe: true);
            var existing = Assert.Single(existingChecks);
            Assert.Equal("target_table_already_exists", existing.Code);
            Assert.Equal(PreflightCheckStatus.Unsatisfied, existing.Status);
            Assert.True(existing.BlocksOperation);
            Assert.DoesNotContain(existingChecks, check => check.Code.StartsWith("target_column", StringComparison.Ordinal));

            var existingReport = PreflightEvaluator.Evaluate(Context(PreflightOperation.CreateTarget), existingChecks);
            Assert.Equal(PreflightVerdict.Blocked, existingReport.Verdict);
            Assert.DoesNotContain("create_target", existingReport.AllowedActions);
            Assert.Contains("create_target", existingReport.BlockedActions);
            Assert.Contains("inspect_readonly", existingReport.AllowedActions);
        }

        var failedChecks = PreflightEvaluator.FromTargetReadiness(
            PreflightOperation.CreateTarget,
            Facts(TargetReadinessState.DatabaseMissing, "target_database_missing"),
            targetSupportsProbe: true);
        var failed = Assert.Single(failedChecks);
        Assert.Equal("target_database_missing", failed.Code);
        Assert.True(failed.BlocksOperation);
        Assert.Equal(PreflightVerdict.Blocked, PreflightEvaluator.Evaluate(Context(PreflightOperation.CreateTarget), failedChecks).Verdict);
    }

    [Theory]
    [InlineData(TargetReadinessState.DatabaseMissing, "target_database_missing", PreflightCheckStatus.Unsatisfied)]
    [InlineData(TargetReadinessState.PermissionDenied, "target_permission_denied", PreflightCheckStatus.Unsatisfied)]
    [InlineData(TargetReadinessState.AuthenticationFailed, "target_authentication_failed", PreflightCheckStatus.Unsatisfied)]
    [InlineData(TargetReadinessState.ConnectionUnavailable, "target_connection_unavailable", PreflightCheckStatus.Unsatisfied)]
    [InlineData(TargetReadinessState.Timeout, "target_probe_timeout", PreflightCheckStatus.Unknown)]
    [InlineData(TargetReadinessState.MetadataUnavailable, "target_metadata_unavailable", PreflightCheckStatus.Unknown)]
    [InlineData(TargetReadinessState.Unknown, "target_probe_failed", PreflightCheckStatus.Unknown)]
    public void TargetFailureStates_BlockMutatingOperations(
        TargetReadinessState state,
        string expectedCode,
        PreflightCheckStatus expectedStatus)
    {
        var checks = PreflightEvaluator.FromTargetReadiness(
            PreflightOperation.SyncIncremental,
            Facts(state, expectedCode),
            targetSupportsProbe: true);
        var check = Assert.Single(checks);
        Assert.Equal(expectedCode, check.Code);
        Assert.Equal("target", check.Category);
        Assert.Equal(expectedStatus, check.Status);
        Assert.True(check.BlocksOperation);

        var report = PreflightEvaluator.Evaluate(Context(PreflightOperation.SyncIncremental), checks);
        Assert.Equal(PreflightVerdict.Blocked, report.Verdict);
        Assert.True(report.IsBlocked);

        var readOnlyChecks = PreflightEvaluator.FromTargetReadiness(
            PreflightOperation.InspectReadOnly,
            Facts(state, expectedCode),
            targetSupportsProbe: true);
        Assert.False(Assert.Single(readOnlyChecks).BlocksOperation);
        var readOnlyReport = PreflightEvaluator.Evaluate(Context(PreflightOperation.InspectReadOnly), readOnlyChecks);
        Assert.False(readOnlyReport.IsBlocked);
        Assert.Contains("inspect_readonly", readOnlyReport.AllowedActions);
        Assert.Empty(readOnlyReport.BlockedActions);
    }

    [Fact]
    public void SchemaMismatch_KeepsMissingColumnsAndEveryClassifiedMismatch()
    {
        var facts = Facts(
            TargetReadinessState.SchemaMismatch,
            "target_columns_missing",
            partitioningCompatible: false,
            missingColumns: ["AMOUNT", "QTY"],
            mismatches:
            [
                new TargetSchemaMismatchFact("AMOUNT", "target_column_capacity_insufficient", "DECIMAL(18,2)", "DECIMAL(10,2)"),
                new TargetSchemaMismatchFact("QTY", "target_column_type_incompatible", "DECIMAL(18,2)", "VARCHAR(64)"),
                new TargetSchemaMismatchFact("UPDATED_AT", "target_column_nullability_mismatch", "NOT NULL", "NULL"),
                new TargetSchemaMismatchFact("ID", "target_key_order_mismatch", "ID, SEQ", "SEQ, ID"),
                new TargetSchemaMismatchFact("PARTITION_DAY", "target_partition_mismatch", "RANGE(UPDATED_AT)", "RANGE(CREATED_AT)")
            ]);

        var checks = PreflightEvaluator.FromTargetReadiness(PreflightOperation.RebuildPartition, facts, targetSupportsProbe: true);

        Assert.Equal(
            [
                "target_columns_missing",
                "target_column_capacity_insufficient",
                "target_column_type_incompatible",
                "target_column_nullability_mismatch",
                "target_key_order_mismatch",
                "target_partition_mismatch"
            ],
            checks.Select(check => check.Code).ToArray());
        Assert.Equal(["AMOUNT", "QTY"], checks[0].AffectedColumns);
        Assert.All(checks, check =>
        {
            Assert.Equal("target", check.Category);
            Assert.Equal(PreflightCheckStatus.Unsatisfied, check.Status);
            Assert.True(check.BlocksOperation);
            Assert.Equal("target_probe", check.EvidenceSource);
        });
        Assert.Equal(["AMOUNT"], checks[1].AffectedColumns);
        Assert.Equal(["QTY"], checks[2].AffectedColumns);
        Assert.Equal(["UPDATED_AT"], checks[3].AffectedColumns);
        Assert.Equal(["ID"], checks[4].AffectedColumns);
        Assert.Equal(["PARTITION_DAY"], checks[5].AffectedColumns);

        var report = PreflightEvaluator.Evaluate(Context(PreflightOperation.RebuildPartition), checks);
        Assert.Equal(6, report.Checks.Count);
        Assert.Equal(PreflightVerdict.Blocked, report.Verdict);
        Assert.Equal("target_columns_missing", report.PrimaryBlockerCode);
    }

    [Fact]
    public void SchemaMismatch_WithOmittedDetails_StillBlocksConservatively()
    {
        var facts = Facts(
            TargetReadinessState.SchemaMismatch,
            "target_columns_missing",
            partitioningCompatible: false);

        var checks = PreflightEvaluator.FromTargetReadiness(PreflightOperation.SyncFull, facts, targetSupportsProbe: true);

        Assert.Equal(["target_partition_mismatch"], checks.Select(check => check.Code).ToArray());
        Assert.True(checks[0].BlocksOperation);

        var empty = Facts(TargetReadinessState.SchemaMismatch, "target_probe_failed");
        var fallback = Assert.Single(PreflightEvaluator.FromTargetReadiness(PreflightOperation.SyncFull, empty, targetSupportsProbe: true));
        Assert.Equal("target_schema_mismatch", fallback.Code);
        Assert.Equal(PreflightCheckStatus.Unsatisfied, fallback.Status);
        Assert.True(fallback.BlocksOperation);
    }

    [Fact]
    public void MissingFacts_AreBlockingForWrites_ButOnlyWarningsForReadOnlyChecks()
    {
        var write = Assert.Single(PreflightEvaluator.FromTargetReadiness(PreflightOperation.SyncFull, null, targetSupportsProbe: true));
        Assert.Equal("target_probe_unavailable", write.Code);
        Assert.Equal(PreflightCheckStatus.Unknown, write.Status);
        Assert.True(write.BlocksOperation);
        var writeReport = PreflightEvaluator.Evaluate(Context(PreflightOperation.SyncFull), [write]);
        Assert.Equal(PreflightVerdict.Blocked, writeReport.Verdict);
        Assert.Contains("sync_full", writeReport.BlockedActions);

        foreach (var operation in new[] { PreflightOperation.InspectReadOnly, PreflightOperation.RecoveryVerify })
        {
            var readOnly = Assert.Single(PreflightEvaluator.FromTargetReadiness(operation, null, targetSupportsProbe: true));
            Assert.Equal("target_probe_unavailable", readOnly.Code);
            Assert.Equal(PreflightCheckStatus.Unknown, readOnly.Status);
            Assert.False(readOnly.BlocksOperation);
            var report = PreflightEvaluator.Evaluate(Context(operation), [readOnly]);
            Assert.Equal(PreflightVerdict.NeedsVerification, report.Verdict);
            Assert.False(report.IsBlocked);
            Assert.Empty(report.BlockedActions);
            Assert.Contains(operation == PreflightOperation.InspectReadOnly ? "inspect_readonly" : "recovery_verify",
                report.AllowedActions);
        }

        var create = Assert.Single(PreflightEvaluator.FromTargetReadiness(PreflightOperation.CreateTarget, null, targetSupportsProbe: true));
        Assert.True(create.BlocksOperation);
        var createReport = PreflightEvaluator.Evaluate(Context(PreflightOperation.CreateTarget), [create]);
        Assert.Equal(PreflightVerdict.Blocked, createReport.Verdict);
        Assert.Contains("create_target", createReport.BlockedActions);
        Assert.DoesNotContain("create_target", createReport.AllowedActions);
    }

    [Fact]
    public void LegacyPluginWithoutProbe_IsNotCheckedAndDoesNotAuthorizeCreateTarget()
    {
        var ready = Facts(TargetReadinessState.Ready, "target_ready", writePrivilegeVerified: true);
        var write = Assert.Single(PreflightEvaluator.FromTargetReadiness(PreflightOperation.SyncFull, ready, targetSupportsProbe: false));
        Assert.Equal("target_probe_not_supported", write.Code);
        Assert.Equal(PreflightCheckStatus.NotChecked, write.Status);
        Assert.False(write.BlocksOperation);
        var writeReport = PreflightEvaluator.Evaluate(Context(PreflightOperation.SyncFull), [write]);
        Assert.Equal(PreflightVerdict.Ready, writeReport.Verdict);
        Assert.False(writeReport.IsBlocked);
        Assert.Contains("sync_full", writeReport.AllowedActions);
        Assert.Empty(writeReport.BlockedActions);

        var create = Assert.Single(PreflightEvaluator.FromTargetReadiness(PreflightOperation.CreateTarget, ready, targetSupportsProbe: false));
        Assert.Equal("target_probe_not_supported", create.Code);
        Assert.False(create.BlocksOperation);
        var createReport = PreflightEvaluator.Evaluate(Context(PreflightOperation.CreateTarget), [create]);
        Assert.False(createReport.IsBlocked);
        Assert.Equal(PreflightVerdict.Ready, createReport.Verdict);
        Assert.DoesNotContain("create_target", createReport.AllowedActions);
        Assert.Contains("create_target", createReport.BlockedActions);
    }

    [Fact]
    public void Evaluate_PreservesAllNonBlockingUnknownsAndUnsatisfiedWarnings()
    {
        var warningChecks = new PreflightCheckItem[]
        {
            new()
            {
                Code = "compression_probe_unverified",
                Category = "compression",
                Status = PreflightCheckStatus.Unknown,
                BlocksOperation = false,
                EvidenceSource = "compression_probe"
            },
            new()
            {
                Code = "advisory_note",
                Category = "target",
                Status = PreflightCheckStatus.Unsatisfied,
                BlocksOperation = false,
                EvidenceSource = "manual_review"
            }
        };

        var report = PreflightEvaluator.Evaluate(Context(PreflightOperation.SyncFull), warningChecks);

        Assert.Equal(2, report.Checks.Count);
        Assert.Equal(PreflightVerdict.AllowedWithWarnings, report.Verdict);
        Assert.False(report.IsBlocked);
        Assert.Contains("sync_full", report.AllowedActions);
        Assert.Empty(report.BlockedActions);
        Assert.Null(report.PrimaryBlockerCode);
    }

    [Fact]
    public void Evaluate_CriticalNonBlockingUnknown_NeedsVerification_AndBlockingWins()
    {
        var sourceUnknown = new PreflightCheckItem
        {
            Code = "source_capability_unobserved",
            Category = "source",
            Status = PreflightCheckStatus.Unknown,
            BlocksOperation = false,
            EvidenceSource = "oracle_capability_probe"
        };

        var needsVerification = PreflightEvaluator.Evaluate(Context(PreflightOperation.SyncIncremental), [sourceUnknown]);
        Assert.Equal(PreflightVerdict.NeedsVerification, needsVerification.Verdict);
        Assert.False(needsVerification.IsBlocked);
        Assert.DoesNotContain("sync_incremental", needsVerification.AllowedActions);
        Assert.Contains("sync_incremental", needsVerification.BlockedActions);

        var blocking = sourceUnknown with { BlocksOperation = true, Status = PreflightCheckStatus.Unsatisfied };
        var blocked = PreflightEvaluator.Evaluate(Context(PreflightOperation.SyncIncremental), [sourceUnknown, blocking]);
        Assert.Equal(2, blocked.Checks.Count);
        Assert.Equal(PreflightVerdict.Blocked, blocked.Verdict);
        Assert.True(blocked.IsBlocked);
        Assert.Equal("source_capability_unobserved", blocked.PrimaryBlockerCode);
    }

    [Fact]
    public void Evaluate_SanitizesDetailAndKeepsSafeWhitelistedDetail()
    {
        const string sensitive =
            "Server=db.internal;Uid=writer;Pwd=SECRET_42;Connection String=mysql://user:linksecret@host/db;Authorization: Bearer TOKEN_42";
        var checks = new PreflightCheckItem[]
        {
            new()
            {
                Code = "target_table_missing",
                Category = "target",
                Status = PreflightCheckStatus.Unsatisfied,
                BlocksOperation = true,
                EvidenceSource = "doris_describe_table",
                AffectedColumns = ["ORDER_ID", "password=LEAK_42", "https://host/db?token=URLSECRET"],
                NextStepCode = "create_missing_target_table",
                Detail = sensitive
            },
            new()
            {
                Code = "target_ready",
                Category = "target",
                Status = PreflightCheckStatus.Satisfied,
                BlocksOperation = false,
                EvidenceSource = "doris_describe_table",
                Detail = "reason=target_table_missing"
            }
        };

        var report = PreflightEvaluator.Evaluate(Context(PreflightOperation.SyncFull), checks);

        Assert.Null(report.Checks[0].Detail);
        Assert.Equal("reason=target_table_missing", report.Checks[1].Detail);
        Assert.Equal(["ORDER_ID"], report.Checks[0].AffectedColumns);
        var serialized = System.Text.Json.JsonSerializer.Serialize(report);
        Assert.DoesNotContain("SECRET_42", serialized);
        Assert.DoesNotContain("TOKEN_42", serialized);
        Assert.DoesNotContain("linksecret", serialized);
        Assert.DoesNotContain("LEAK_42", serialized);
        Assert.DoesNotContain("URLSECRET", serialized);
        Assert.Equal("doris_describe_table", report.Checks[0].EvidenceSource);
    }

    [Fact]
    public void ReportConvenienceProperties_RecomputeFromChecks()
    {
        var blocker = new PreflightCheckItem
        {
            Code = "some_blocker",
            Category = "target",
            Status = PreflightCheckStatus.Unsatisfied,
            BlocksOperation = true
        };
        var readyVerdictWithBlocker = new PreflightReport
        {
            Operation = PreflightOperation.SyncFull,
            Verdict = PreflightVerdict.Ready,
            Checks = [blocker]
        };
        Assert.True(readyVerdictWithBlocker.IsBlocked);
        Assert.Equal("some_blocker", readyVerdictWithBlocker.PrimaryBlockerCode);

        var blockedVerdictWithoutBlocker = new PreflightReport
        {
            Operation = PreflightOperation.SyncFull,
            Verdict = PreflightVerdict.Blocked,
            Checks = []
        };
        Assert.True(blockedVerdictWithoutBlocker.IsBlocked);
        Assert.Null(blockedVerdictWithoutBlocker.PrimaryBlockerCode);
    }

    [Fact]
    public void PreflightBilingualKeys_CoverEveryReasonNextStepCompressionAndRecoveryState()
    {
        var zh = Messages.GetCatalog(AppLanguage.ZhCn);
        var en = Messages.GetCatalog(AppLanguage.EnUs);

        void Present(string key)
        {
            Assert.True(zh.ContainsKey(key), $"Missing zh-CN key '{key}'.");
            Assert.True(en.ContainsKey(key), $"Missing en-US key '{key}'.");
            Assert.False(string.IsNullOrWhiteSpace(zh[key]), $"Empty zh-CN value for '{key}'.");
            Assert.False(string.IsNullOrWhiteSpace(en[key]), $"Empty en-US value for '{key}'.");
        }

        foreach (var operation in Enum.GetValues<PreflightOperation>())
        {
            Present("preflight.operation." + operation);
        }

        foreach (var verdict in Enum.GetValues<PreflightVerdict>())
        {
            Present("preflight.verdict." + verdict);
        }

        foreach (var status in Enum.GetValues<PreflightCheckStatus>())
        {
            Present("preflight.status." + status);
        }

        foreach (var category in new[]
        {
            "binding", "recovery", "source", "mapping", "target", "compression", "strategy", "unknown"
        })
        {
            Present("preflight.category." + category);
        }

        var targetCodes = new[]
        {
            "target_ready", "target_table_missing", "target_table_missing_creatable",
            "target_table_already_exists", "target_database_missing", "target_permission_denied",
            "target_authentication_failed", "target_connection_unavailable", "target_probe_timeout",
            "target_metadata_unavailable", "target_probe_failed", "target_probe_not_supported",
            "target_probe_unavailable", "target_write_privilege_unknown", "target_columns_missing",
            "target_column_type_incompatible", "target_column_capacity_insufficient",
            "target_column_nullability_mismatch", "target_key_order_mismatch",
            "target_partition_mismatch", "target_schema_mismatch", "preflight_check_invalid"
        };
        var recoveryCodes = new[]
        {
            "recovery_trusted_binding_missing", "recovery_binding_mismatch", "recovery_format_unsupported",
            "recovery_visible_row_mismatch", "recovery_unresolved_batches",
            "recovery_pending_operation_conflict", "resume_sync_before_repair", "mapping_has_unfinished_work"
        };
        var sourceCodes = new[]
        {
            "source_numeric_mapping_unresolved", "source_capability_unobserved", "mlog_sequence_column_missing",
            "mlog_shared_not_dedicated", "mlog_coverage_unobservable", "mlog_unclosed_sequence_gaps",
            "source_permission_denied", "source_read_only", "replication_lag_unverified",
            "source_time_in_future", "source_role_unknown", "source_boundary_unavailable",
            "mysql_capability_facts_unavailable", "update_time_column_missing",
            "update_time_column_not_found", "multiple_time_columns_detected",
            "source_time_column_semantics_unknown", "source_primary_key_missing",
            "strategy_delete_capture_unsupported"
        };
        foreach (var code in targetCodes.Concat(recoveryCodes).Concat(sourceCodes))
        {
            Present("preflight.code." + code);
        }

        foreach (var code in recoveryCodes)
        {
            Present("preflight.next." + code);
        }

        var sourceActions = new[]
        {
            "confirm_explicit_column_mapping", "verify_source_capability",
            "use_full_snapshot_or_add_mlog_sequence", "use_dedicated_mlog_or_full_snapshot",
            "recheck_mlog_coverage", "resolve_mlog_sequence_gaps_or_use_full_snapshot",
            "verify_source_permissions", "verify_source_role_and_preserve_mlog",
            "verify_replication_lag_and_visibility_boundary", "verify_source_clock",
            "verify_source_role", "verify_source_boundary",
            "verify_source_provider_supports_oracle_mlog",
            "use_full_snapshot_or_configure_update_time_column",
            "reselect_existing_update_time_column", "confirm_explicit_time_column_semantics",
            "define_explicit_primary_key",
            "use_sequenced_dedicated_mlog_or_periodic_partition_reconciliation"
        };
        foreach (var action in sourceActions)
        {
            Present("preflight.next." + action);
        }

        var emittedChecks = CollectTargetChecks();
        foreach (var check in emittedChecks)
        {
            Present("preflight.code." + check.Code);
            Assert.NotNull(check.NextStepCode);
            Present(check.NextStepCode.StartsWith("preflight.next.", StringComparison.Ordinal)
                ? check.NextStepCode
                : "preflight.next." + check.NextStepCode);
        }

        foreach (var mode in new[] { "Auto", "Explicit", "Legacy" })
        {
            Present("compression.mode." + mode);
        }

        var compressionReasons = new[]
        {
            "compression_explicit", "compression_auto_verified", "compression_auto_unsupported",
            "compression_auto_unverified", "compression_auto_permission_denied",
            "compression_auto_mixed_capability", "compression_result_invalid",
            "compression_auto_fallback_none", "compression_explicit_unsupported"
        };
        foreach (var reason in compressionReasons)
        {
            Present("compression.reason." + reason);
        }

        foreach (var reason in new[]
        {
            "compression_auto_unsupported", "compression_auto_unverified",
            "compression_auto_permission_denied", "compression_auto_mixed_capability",
            "compression_result_invalid", "compression_auto_fallback_none",
            "compression_explicit_unsupported"
        })
        {
            Present("compression.fallback." + reason);
        }

        foreach (var state in new[]
        {
            "inspect_read_only", "verify_only", "owned_temporary_partition",
            "scan_complete_all_batches", "no_open_batches"
        })
        {
            Present("recovery.status." + state);
        }

        foreach (var state in new[]
        {
            "different", "not_checked", "pending_verification",
            "swapped_pending_verification", "repaired", "skipped", "failed", "matched"
        })
        {
            Present("inspection.state." + state);
        }

        foreach (var state in new[] { "verification_pending", "verified", "retained_original", "stop_unverified" })
        {
            Present("repair.state." + state);
        }

        Assert.Contains("自动", zh["compression.mode.Auto"]);
        Assert.Contains("Auto", en["compression.mode.Auto"]);
        Assert.NotEqual("preflight.next.confirm_explicit_column_mapping",
            Messages.Get(AppLanguage.EnUs, "preflight.next.confirm_explicit_column_mapping"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Auto")]
    [InlineData("Explicit")]
    public void ConfigV1_CompressionMode_ParsesAndRoundTripsWithoutLegacyDrift(string? mode)
    {
        var config = ConfigDocument.Parse(V1Config(mode), ConfigPath("v1-" + (mode ?? "legacy")));

        Assert.Equal(CompressionKind.Gzip, config.Doris.Compression);
        if (mode is null)
        {
            Assert.Null(config.Doris.CompressionMode);
        }
        else
        {
            Assert.Equal(Enum.Parse<CompressionSelectionMode>(mode), config.Doris.CompressionMode);
        }

        Assert.DoesNotContain("CompressionMode", string.Join(',', ConfigDocument.FindUnknownV1Fields(config)));
        var serialized = ConfigDocument.Serialize(config);
        if (mode is null)
        {
            Assert.DoesNotContain("\"CompressionMode\"", serialized);
        }
        else
        {
            Assert.Contains($"\"CompressionMode\": \"{mode}\"", serialized);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Auto")]
    [InlineData("Explicit")]
    public void ConfigV2_CompressionMode_ParsesAndRoundTripsWithoutLegacyDrift(string? mode)
    {
        var config = ConfigDocument.Parse(V2Config(mode), ConfigPath("v2-" + (mode ?? "legacy")));

        Assert.Equal(CompressionKind.Gzip, config.Doris.Compression);
        if (mode is null)
        {
            Assert.Null(config.Doris.CompressionMode);
        }
        else
        {
            Assert.Equal(Enum.Parse<CompressionSelectionMode>(mode), config.Doris.CompressionMode);
        }

        Assert.NotNull(config.DocumentV2);
        var serialized = ConfigDocument.Serialize(config);
        if (mode is null)
        {
            Assert.DoesNotContain("\"CompressionMode\"", serialized);
        }
        else
        {
            Assert.Contains($"\"CompressionMode\": \"{mode}\"", serialized);
        }
    }

    [Fact]
    public void ConfigModel_TypedSerialization_OmitsNullModeAndKeepsExplicitMode()
    {
        var baseConfig = new LetheWakeConfig
        {
            ProjectName = "w201",
            Doris = new DorisSinkConfig { Compression = CompressionKind.Gzip }
        };

        var legacyJson = ConfigDocument.Serialize(baseConfig);
        Assert.DoesNotContain("\"CompressionMode\"", legacyJson);
        Assert.Contains("\"Compression\": \"Gzip\"", legacyJson);

        var autoConfig = baseConfig with
        {
            Doris = baseConfig.Doris with { CompressionMode = CompressionSelectionMode.Auto }
        };
        Assert.Contains("\"CompressionMode\": \"Auto\"", ConfigDocument.Serialize(autoConfig));

        var explicitConfig = baseConfig with
        {
            Doris = baseConfig.Doris with { CompressionMode = CompressionSelectionMode.Explicit }
        };
        Assert.Contains("\"CompressionMode\": \"Explicit\"", ConfigDocument.Serialize(explicitConfig));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Auto", true)]
    [InlineData("Explicit", true)]
    public void ConfigMigration_DoesNotAddNullCompressionMode_AndRetainsValues(string? mode, bool hasMode)
    {
        var config = ConfigDocument.Parse(V1Config(mode), ConfigPath("migrate-" + (mode ?? "legacy")));

        var migrated = ConfigDocument.Migrate(config);
        var options = migrated["Connections"]!["doris"]!["Options"]!.AsObject();

        Assert.Equal(hasMode, options.ContainsKey("CompressionMode"));
        if (hasMode)
        {
            Assert.Equal(mode, options["CompressionMode"]!.ToString());
        }

        Assert.Equal("Gzip", options["Compression"]!.ToString());
        Assert.Equal("2", migrated["FormatVersion"]!.ToString());
    }

    [Fact]
    public void ConfigV1Merge_AddsAutoAndRemovesNullWithoutResurrectingLegacyKey()
    {
        var currentAuto = ConfigDocument.Parse(V1Config("Auto"), ConfigPath("merge-auto"));
        var legacyUpdate = currentAuto with
        {
            Doris = currentAuto.Doris with { CompressionMode = null }
        };
        var removed = ConfigDocument.MergeV1(currentAuto, legacyUpdate);
        Assert.DoesNotContain("\"CompressionMode\"", ConfigDocument.Serialize(removed));

        var currentLegacy = ConfigDocument.Parse(V1Config(null), ConfigPath("merge-legacy"));
        var autoUpdate = currentLegacy with
        {
            Doris = currentLegacy.Doris with { CompressionMode = CompressionSelectionMode.Auto }
        };
        var added = ConfigDocument.MergeV1(currentLegacy, autoUpdate);
        Assert.Contains("\"CompressionMode\": \"Auto\"", ConfigDocument.Serialize(added));
    }

    private static IReadOnlyList<PreflightCheckItem> CollectTargetChecks()
    {
        var collected = new List<PreflightCheckItem>();
        var operations = new[]
        {
            PreflightOperation.SyncFull,
            PreflightOperation.InspectReadOnly,
            PreflightOperation.RecoveryVerify,
            PreflightOperation.CreateTarget
        };
        var states = Enum.GetValues<TargetReadinessState>();
        foreach (var operation in operations)
        {
            collected.AddRange(PreflightEvaluator.FromTargetReadiness(operation, null, targetSupportsProbe: true));
            collected.AddRange(PreflightEvaluator.FromTargetReadiness(operation, null, targetSupportsProbe: false));
            foreach (var state in states)
            {
                collected.AddRange(PreflightEvaluator.FromTargetReadiness(
                    operation,
                    Facts(state, "target_probe_failed"),
                    targetSupportsProbe: true));
                collected.AddRange(PreflightEvaluator.FromTargetReadiness(
                    operation,
                    Facts(state, "target_probe_failed", writePrivilegeVerified: false),
                    targetSupportsProbe: true));
            }

            collected.AddRange(PreflightEvaluator.FromTargetReadiness(
                operation,
                Facts(
                    TargetReadinessState.SchemaMismatch,
                    "target_columns_missing",
                    partitioningCompatible: false,
                    missingColumns: ["AMOUNT"],
                    mismatches:
                    [
                        new TargetSchemaMismatchFact("AMOUNT", "target_column_capacity_insufficient"),
                        new TargetSchemaMismatchFact("QTY", "target_column_type_incompatible"),
                        new TargetSchemaMismatchFact("UPDATED_AT", "target_column_nullability_mismatch"),
                        new TargetSchemaMismatchFact("ID", "target_key_order_mismatch"),
                        new TargetSchemaMismatchFact("PARTITION_DAY", "target_partition_mismatch")
                    ]),
                targetSupportsProbe: true));
            collected.AddRange(PreflightEvaluator.FromTargetReadiness(
                operation,
                Facts(TargetReadinessState.SchemaMismatch, "target_probe_failed"),
                targetSupportsProbe: true));
        }

        return collected;
    }

    private static PreflightEvaluationContext Context(PreflightOperation operation) => new()
    {
        Operation = operation,
        ProjectName = "lethewake",
        TableName = "orders",
        TargetTable = "ods_orders",
        PipelineId = "pipe-orders",
        ConfigVersion = "cfg-v1",
        MappingHash = "0123456789abcdef",
        SourceProviderId = "lethewake.oracle",
        TargetProviderId = "lethewake.doris",
        CheckedAtUtc = s_checkedAt
    };

    private static TargetReadinessFacts Facts(
        TargetReadinessState state,
        string code,
        bool? writePrivilegeVerified = null,
        bool? partitioningCompatible = null,
        IReadOnlyList<string>? missingColumns = null,
        IReadOnlyList<TargetSchemaMismatchFact>? mismatches = null) => new()
    {
        State = state,
        Code = code,
        WritePrivilegeVerified = writePrivilegeVerified,
        PartitioningCompatible = partitioningCompatible,
        MissingColumns = missingColumns ?? [],
        SchemaMismatches = mismatches ?? [],
        EvidenceSource = "target_probe",
        FormatVersion = 1
    };

    private static string ConfigPath(string name) =>
        Path.Combine(Path.GetTempPath(), "w201-preflight", name + ".json");

    private static string V1Config(string? mode)
    {
        const string json = """
        {
          "FormatVersion": 1,
          "ProjectName": "w201",
          "StateDbPath": "state.db",
          "Doris": {
            "Database": "ods",
            "Compression": "Gzip"__MODE__
          },
          "Tables": [],
          "Sources": {}
        }
        """;
        return json.Replace("__MODE__", mode is null ? string.Empty : ", \"CompressionMode\": \"" + mode + "\"");
    }

    private static string V2Config(string? mode)
    {
        const string json = """
        {
          "FormatVersion": 2,
          "ProjectName": "w201",
          "StateDbPath": "state.db",
          "Connections": {
            "doris": {
              "Role": "sink",
              "ProviderId": "lethewake.doris",
              "InstanceId": "w201-cluster",
              "Options": {
                "Database": "ods",
                "QueryHost": "127.0.0.1",
                "QueryPort": 9030,
                "FeHttpEndpoints": "http://127.0.0.1:8030",
                "Username": "writer",
                "Compression": "Gzip"__MODE__
              }
            }
          },
          "Pipelines": []
        }
        """;
        return json.Replace("__MODE__", mode is null ? string.Empty : ", \"CompressionMode\": \"" + mode + "\"");
    }
}
