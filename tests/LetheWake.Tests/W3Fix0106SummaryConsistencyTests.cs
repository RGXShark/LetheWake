using System.Security.Cryptography;
using System.Text;
using LetheWake.Contracts;
using LetheWake.Core.Localization;
using LetheWake.Core.Recovery;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// Fix01-06: the browser counts must come from the same evidence classification as the recovery
/// ledger. These offline tests exercise the pure projector with synthetic batches only; they
/// never connect to a source/target and never touch the real state database.
/// </summary>
public sealed class W3Fix0106SummaryConsistencyTests
{
    private const string Project = "w3fix0106-project";
    private const string MappingHash = "mapping-hash-06";
    private const string TargetKey = "target-key-06";
    private const string ConfigVersion = "cfg-06";
    private const long Expected = 50_000;

    [Fact]
    public void ThirteenBatches_BeforeAndAfterFourthVerification_AgreeWithTheRecoveryLedgerCounts()
    {
        var config = Config("orders");
        var batches = new List<RecoveryReviewBatch>();
        for (var i = 0; i < 3; i++)
        {
            batches.Add(Batch("orders", $"w3e2e__verified_{i:00}", RecoveryBatchOutcome.Verified, "verified",
                BatchStage.Dispatched));
        }

        const string fourth = "w3e2e__pending_visible_missing";
        batches.Add(Batch("orders", fourth, RecoveryBatchOutcome.VisibleCountsMissing, "pending", BatchStage.Dispatched));
        for (var i = 0; i < 9; i++)
        {
            batches.Add(Batch("orders", $"w3e2e__unknown_{i:00}", RecoveryBatchOutcome.Unknown, "unknown",
                BatchStage.Dispatched));
        }

        Assert.Equal(13, batches.Count);
        var before = ProjectSummaries(config, batches, EmptyPending)["orders"];
        Assert.Equal(Project, before.ProjectName);
        Assert.Equal("orders", before.TableName);
        Assert.Equal("pipe-orders", before.PipelineId);
        Assert.Equal(13, before.TotalBatches);
        Assert.Equal(3, before.VerifiedCount);
        Assert.Equal(0, before.ArchivedCount);
        Assert.Equal(150_000, before.VerifiedRows);
        Assert.Equal(150_000, before.VerifiedRowsKnown);
        Assert.Equal(0, before.VerifiedRowsUnknownCount);
        Assert.Equal(650_000, before.ExpectedRows);
        Assert.Equal(10, before.PendingReviewCount);
        Assert.Equal(9, before.UnknownCount);
        Assert.Equal(0, before.ConflictCount);
        Assert.Equal(0, before.FailedCount);
        Assert.Equal(0, before.PendingOperationCount);
        Assert.Equal(10, before.UnresolvedBatchCount);
        Assert.Equal(before.TotalBatches, before.VerifiedCount + before.UnresolvedBatchCount);
        Assert.Matches("^[0-9a-f]{64}$", before.EvidenceStateVersion);

        // The explicit recheck only appends evidence: the local ledger stage is still Dispatched.
        var afterBatches = batches
            .Select(item => item.Label == fourth
                ? item with { Outcome = RecoveryBatchOutcome.Verified, Status = "verified", ConfirmedRows = Expected }
                : item)
            .ToArray();
        var after = ProjectSummaries(config, afterBatches, EmptyPending)["orders"];
        Assert.Equal(13, after.TotalBatches);
        Assert.Equal(4, after.VerifiedCount);
        Assert.Equal(0, after.ArchivedCount);
        Assert.Equal(200_000, after.VerifiedRows);
        Assert.Equal(200_000, after.VerifiedRowsKnown);
        Assert.Equal(0, after.VerifiedRowsUnknownCount);
        Assert.Equal(650_000, after.ExpectedRows);
        Assert.Equal(9, after.PendingReviewCount);
        Assert.Equal(9, after.UnknownCount);
        Assert.Equal(0, after.ConflictCount);
        Assert.Equal(0, after.FailedCount);
        Assert.Equal(9, after.UnresolvedBatchCount);
        Assert.Equal(after.TotalBatches, after.VerifiedCount + after.UnresolvedBatchCount);
        Assert.Equal(BatchStage.Dispatched,
            afterBatches.Single(item => item.Label == fourth).LocalStage);
        Assert.NotEqual(before.EvidenceStateVersion, after.EvidenceStateVersion);
    }

    [Fact]
    public void VerifiedOutcomeAndArchivedLocalStage_AreSeparateCounters()
    {
        var config = Config("orders");
        var verifiedButNotArchived = Batch("orders", "m-verified", RecoveryBatchOutcome.Verified, "verified",
            BatchStage.Dispatched);
        var before = ProjectSummaries(config, [verifiedButNotArchived], EmptyPending)["orders"];
        Assert.Equal(1, before.VerifiedCount);
        Assert.Equal(0, before.ArchivedCount);
        Assert.Equal(BatchStage.Dispatched, verifiedButNotArchived.LocalStage);
        Assert.Equal(BatchStage.Dispatched, verifiedButNotArchived.Anchor.LocalStage);

        var archived = verifiedButNotArchived with
        {
            LocalStage = BatchStage.Verified,
            Anchor = verifiedButNotArchived.Anchor with { LocalStage = BatchStage.Verified }
        };
        var after = ProjectSummaries(config, [archived], EmptyPending)["orders"];
        Assert.Equal(1, after.VerifiedCount);
        Assert.Equal(1, after.ArchivedCount);

        // ArchivedCount is the local ledger stage, independent of evidence outcome: an archived
        // row whose evidence is still unknown is archived but not evidence-verified.
        var archivedUnknown = Batch("orders", "m-unknown", RecoveryBatchOutcome.Unknown, "unknown",
            BatchStage.Verified);
        var mixed = ProjectSummaries(config, [archived, archivedUnknown], EmptyPending)["orders"];
        Assert.Equal(1, mixed.VerifiedCount);
        Assert.Equal(2, mixed.ArchivedCount);
        Assert.Equal(1, mixed.UnknownCount);
    }

    [Fact]
    public void ConflictFailureUnknownAndPendingOperations_AreIndependentAndNeverDoubleCounted()
    {
        var config = Config("orders", "customers");
        var batches = new List<RecoveryReviewBatch>();
        for (var i = 0; i < 3; i++)
        {
            batches.Add(Batch("orders", $"o-verified-{i}", RecoveryBatchOutcome.Verified, "verified",
                BatchStage.Dispatched));
        }

        for (var i = 0; i < 2; i++)
        {
            batches.Add(Batch("orders", $"o-pending-missing-{i}", RecoveryBatchOutcome.VisibleCountsMissing,
                "pending", BatchStage.Dispatched));
        }

        for (var i = 0; i < 4; i++)
        {
            batches.Add(Batch("orders", $"o-unknown-{i}", RecoveryBatchOutcome.Unknown, "unknown",
                BatchStage.Dispatched));
        }

        for (var i = 0; i < 2; i++)
        {
            batches.Add(Batch("orders", $"o-conflict-{i}", RecoveryBatchOutcome.Conflict, "conflict",
                BatchStage.Dispatched));
        }

        for (var i = 0; i < 2; i++)
        {
            batches.Add(Batch("orders", $"o-failed-{i}", RecoveryBatchOutcome.Failed, "failed",
                BatchStage.Dispatched));
        }

        Assert.Equal(13, batches.Count);
        var operations = new Dictionary<string, IReadOnlyList<PendingOperation>>(StringComparer.OrdinalIgnoreCase)
        {
            ["orders"] =
            [
                new PendingOperation("op-refresh", OperationKind.Refresh, "dws_orders_wide"),
                new PendingOperation("op-script", OperationKind.Script, "manual_reconcile", OperationState.Manual)
            ],
            ["customers"] = [new PendingOperation("op-customers", OperationKind.Repair, "customer_repair")]
        };
        var projected = ProjectSummaries(config, batches, operations);
        var orders = projected["orders"];
        Assert.Equal(13, orders.TotalBatches);
        Assert.Equal(3, orders.VerifiedCount);
        Assert.Equal(0, orders.ArchivedCount);
        Assert.Equal(150_000, orders.VerifiedRows);
        Assert.Equal(650_000, orders.ExpectedRows);
        Assert.Equal(6, orders.PendingReviewCount);
        Assert.Equal(4, orders.UnknownCount);
        Assert.Equal(2, orders.ConflictCount);
        Assert.Equal(2, orders.FailedCount);
        Assert.Equal(2, orders.PendingOperationCount);
        Assert.Equal(10, orders.UnresolvedBatchCount);
        Assert.Equal(orders.TotalBatches, orders.VerifiedCount + orders.UnresolvedBatchCount);
        // Unknown is a strict subset of pending review, and pending operations are not batches.
        Assert.True(orders.UnknownCount < orders.PendingReviewCount);
        Assert.Equal(10, orders.PendingReviewCount + orders.ConflictCount + orders.FailedCount);
        Assert.Equal(6, orders.PendingReviewCount);
        Assert.Equal(2, orders.PendingOperationCount);

        var customers = projected["customers"];
        Assert.Equal(0, customers.TotalBatches);
        Assert.Equal(0, customers.PendingReviewCount);
        Assert.Equal(0, customers.UnknownCount);
        Assert.Equal(0, customers.ConflictCount);
        Assert.Equal(0, customers.FailedCount);
        Assert.Equal(1, customers.PendingOperationCount);
        Assert.Equal("pipe-customers", customers.PipelineId);
        Assert.Matches("^[0-9a-f]{64}$", customers.EvidenceStateVersion);

        // The other table's batches cannot leak into orders or change its evidence version.
        var isolated = ProjectSummaries(config, batches.Append(Batch("customers", "c-unknown", RecoveryBatchOutcome.Unknown,
            "unknown", BatchStage.Dispatched)).ToArray(), operations);
        Assert.Equal(orders.EvidenceStateVersion, isolated["orders"].EvidenceStateVersion);
        Assert.Equal(orders.TotalBatches, isolated["orders"].TotalBatches);
        Assert.Equal(1, isolated["customers"].TotalBatches);
        Assert.Equal(1, isolated["customers"].UnknownCount);
    }

    [Fact]
    public void MissingVerifiedRowCount_YieldsNullTotalAndKnownLowerBound_NeverZero()
    {
        var config = Config("orders");
        var batches = new[]
        {
            Batch("orders", "r-1", RecoveryBatchOutcome.Verified, "verified", BatchStage.Dispatched),
            Batch("orders", "r-2", RecoveryBatchOutcome.Verified, "verified", BatchStage.Dispatched),
            // A verified outcome whose row count was not established (default zero on the
            // non-nullable RecoveryReviewBatch.ConfirmedRows). It still counts as verified.
            Batch("orders", "r-missing", RecoveryBatchOutcome.Verified, "verified", BatchStage.Dispatched,
                confirmedRows: 0)
        };
        var summary = ProjectSummaries(config, batches, EmptyPending)["orders"];
        Assert.Equal(3, summary.VerifiedCount);
        Assert.Equal(0, summary.ArchivedCount);
        Assert.Equal(1, summary.VerifiedRowsUnknownCount);
        Assert.Equal(100_000, summary.VerifiedRowsKnown);
        Assert.Null(summary.VerifiedRows);
        Assert.NotEqual(0, summary.VerifiedRows);
        Assert.Equal(150_000, summary.ExpectedRows);
        Assert.Equal(summary.TotalBatches, summary.VerifiedCount + summary.UnresolvedBatchCount);

        var established = batches
            .Select(item => item.Label == "r-missing" ? item with { ConfirmedRows = 60_000 } : item)
            .ToArray();
        var known = ProjectSummaries(config, established, EmptyPending)["orders"];
        Assert.Equal(0, known.VerifiedRowsUnknownCount);
        Assert.Equal(160_000, known.VerifiedRows);
        Assert.Equal(160_000, known.VerifiedRowsKnown);
    }

    [Fact]
    public void EvidenceStateVersion_IsDeterministicByLabel_AndSensitiveToEvidenceAndPendingOperations()
    {
        var config = Config("orders");
        var batches = new[]
        {
            Batch("orders", "z-last", RecoveryBatchOutcome.Verified, "verified", BatchStage.Dispatched),
            Batch("orders", "a-first", RecoveryBatchOutcome.Unknown, "unknown", BatchStage.Dispatched),
            Batch("orders", "m-middle", RecoveryBatchOutcome.Conflict, "conflict", BatchStage.Verified)
        };
        var pending = new[]
        {
            new PendingOperation("op-b", OperationKind.Refresh, "view-b"),
            new PendingOperation("op-a", OperationKind.Script, "script-a", OperationState.Manual)
        };
        var baseline = ProjectSummaries(config, batches, new Dictionary<string, IReadOnlyList<PendingOperation>>
        {
            ["orders"] = pending
        })["orders"].EvidenceStateVersion;
        Assert.Matches("^[0-9a-f]{64}$", baseline);

        var shuffledBatches = new[] { batches[1], batches[2], batches[0] };
        var shuffledPending = new[] { pending[1], pending[0] };
        var repeated = ProjectSummaries(config, shuffledBatches, new Dictionary<string, IReadOnlyList<PendingOperation>>
        {
            ["ORDERS"] = shuffledPending
        })["orders"].EvidenceStateVersion;
        Assert.Equal(baseline, repeated);

        // Every frozen tuple member is part of the version: a changed label, stage, evidence
        // version, outcome or confirmed row count must produce another hash.
        Assert.NotEqual(baseline, VersionOf(batches, pending, batch => batch with { Label = "z-renamed" }));
        Assert.NotEqual(baseline, VersionOf(batches, pending, batch => batch with { LocalStage = BatchStage.Prepared }));
        Assert.NotEqual(baseline, VersionOf(batches, pending, batch => batch with { EvidenceVersion = Sha("changed") }));
        Assert.NotEqual(baseline, VersionOf(batches, pending, batch => batch with { Outcome = RecoveryBatchOutcome.Failed }));
        Assert.NotEqual(baseline, VersionOf(batches, pending, batch => batch with { ConfirmedRows = 1 }));

        var changedPending = new Dictionary<string, IReadOnlyList<PendingOperation>>
        {
            ["orders"] = [pending[0], pending[1] with { State = OperationState.Submitted }]
        };
        var pendingVersion = ProjectSummaries(config, batches, changedPending)["orders"].EvidenceStateVersion;
        Assert.NotEqual(baseline, pendingVersion);

        string VersionOf(
            IReadOnlyList<RecoveryReviewBatch> source,
            IReadOnlyList<PendingOperation> operations,
            Func<RecoveryReviewBatch, RecoveryReviewBatch> change) =>
            ProjectSummaries(config, source.Select((batch, index) => index == 0 ? change(batch) : batch).ToArray(),
                new Dictionary<string, IReadOnlyList<PendingOperation>> { ["orders"] = operations })["orders"]
                .EvidenceStateVersion;
    }

    [Fact]
    public void W3Fix0106Messages_AreBilingual_AndRegisterEveryNewSummaryKey()
    {
        var zh = Messages.GetCatalog(AppLanguage.ZhCn);
        var en = Messages.GetCatalog(AppLanguage.EnUs);
        Assert.Equal(zh.Count, en.Count);
        Assert.Equal(zh.Keys.OrderBy(k => k, StringComparer.Ordinal), en.Keys.OrderBy(k => k, StringComparer.Ordinal));
        var newKeys = new[]
        {
            "web.recovery.summary.archived",
            "web.recovery.summary.archivedNote",
            "web.recovery.summary.archivedBadge",
            "web.recovery.summary.operations",
            "web.recovery.summary.operationsNote",
            "web.recovery.summary.operationsBadge",
            "web.recovery.summary.pendingOnlyBadge",
            "web.recovery.summary.pendingVerifiedBadge",
            "web.recovery.summary.pendingVerifiedRowsBadge",
            "web.recovery.summary.verifiedRowsBadge",
            "web.recovery.summary.verifiedRowsBadgeAtLeast",
            "web.recovery.summary.verifiedRowsBadgeUnknown",
            "web.recovery.summary.pendingWithUnknown",
            "web.recovery.summary.unknownCount",
            "web.recovery.summary.conflictCount",
            "web.recovery.summary.failedCount",
            "web.recovery.legacy.archived",
            "web.recovery.legacy.operations",
            "web.recovery.legacy.pendingWithUnknown"
        };
        foreach (var key in newKeys)
        {
            Assert.True(zh.ContainsKey(key), $"Missing zh-CN key '{key}'.");
            Assert.True(en.ContainsKey(key), $"Missing en-US key '{key}'.");
            Assert.False(string.IsNullOrWhiteSpace(zh[key]));
            Assert.False(string.IsNullOrWhiteSpace(en[key]));
        }

        Assert.Equal("待核查 {0}（已核验 {1}）", zh["web.recovery.summary.pendingVerifiedBadge"]);
        Assert.Equal("待核查 {0}（已核验 {1}，{2} 行）", zh["web.recovery.summary.pendingVerifiedRowsBadge"]);
        Assert.Equal("{0} pending review (verified {1})", en["web.recovery.summary.pendingVerifiedBadge"]);
        Assert.Equal("{0} pending review (verified {1}, {2} rows)", en["web.recovery.summary.pendingVerifiedRowsBadge"]);
        Assert.Contains("独立于批次待核查", zh["web.recovery.summary.operationsNote"]);
        Assert.Contains("never added", en["web.recovery.summary.operationsNote"]);
    }

    private static LetheWakeConfig Config(params string[] tableNames) => new()
    {
        ProjectName = Project,
        StateDbPath = "not-used-by-the-projector.db",
        Tables = tableNames.Select(name => new TableSyncConfig
        {
            Name = name,
            PipelineId = "pipe-" + name,
            SourceName = "source",
            SourceTable = name.ToUpperInvariant(),
            TargetTable = "ods_" + name
        }).ToList()
    };

    private static IReadOnlyDictionary<string, IReadOnlyList<PendingOperation>> EmptyPending { get; } =
        new Dictionary<string, IReadOnlyList<PendingOperation>>(StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyDictionary<string, RecoveryTableSummary> ProjectSummaries(
        LetheWakeConfig config,
        IReadOnlyList<RecoveryReviewBatch> batches,
        IReadOnlyDictionary<string, IReadOnlyList<PendingOperation>> pendingByTable) =>
        RecoveryEvidenceSummaryProjector.ProjectByTable(config, batches, pendingByTable);

    private static RecoveryReviewBatch Batch(
        string table,
        string label,
        RecoveryBatchOutcome outcome,
        string status,
        BatchStage stage,
        long? confirmedRows = null)
    {
        var identity = new PipelineIdentity(Project, "pipe-" + table, MappingHash, TargetKey, table);
        var target = new BatchEvidenceTarget
        {
            TargetKey = TargetKey,
            TargetInstance = "instance",
            TargetDatabase = "database",
            TargetTable = "ods_" + table
        };
        var expected = Expected;
        var transfer = new TransferBatch(label, "run-06", SyncMode.Full, "split-06", 1, Digest, expected,
            null, null, stage);
        var anchor = RecoveryBatchAnchor.FromBatch(identity, target, transfer);
        return new RecoveryReviewBatch
        {
            Label = label,
            TableName = table,
            TrustedBinding = true,
            Anchor = anchor,
            LocalStage = stage,
            Outcome = outcome,
            Status = status,
            ReasonCode = "test_fixture",
            ConfirmedRows = confirmedRows ?? (outcome == RecoveryBatchOutcome.Verified ? expected : 0),
            ExpectedRows = expected,
            Decision = new RecoveryDecision
            {
                NextAction = RecoveryNextAction.None,
                ReasonCode = "test_fixture"
            },
            EvidenceVersion = Sha(label),
            ConfigVersion = ConfigVersion,
            Availability = new RecoveryReviewAvailability
            {
                CanRecheck = false,
                CanPreviewReplacement = true,
                CanExecuteSafeAction = false
            },
            Prohibitions = new RecoveryReviewProhibitions { Mask = 0, Names = [] }
        };
    }

    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static string Sha(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
