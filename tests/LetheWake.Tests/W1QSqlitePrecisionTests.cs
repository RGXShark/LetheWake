using System.Globalization;
using LetheWake.Contracts;
using LetheWake.Core.Mapping;
using LetheWake.Core.Translation;
using LetheWake.Storage.Sqlite;
using Xunit;
using K = LetheWake.Tests.W1AEvidenceTestKit;

namespace LetheWake.Tests;

/// <summary>
/// 08-Q independent probes: real SQLite fault rollback (private fixture copies), historical five-batch
/// migration idempotency, and numeric precision / culture boundaries through the real 07-F resolver.
/// </summary>
public sealed class W1QSqlitePrecisionTests
{
    private static ColumnSchema Number(string name, int? precision, int? scale) =>
        new(name, CanonicalType.Decimal, "NUMBER", true, precision, scale);

    private static TableSchema Schema(params ColumnSchema[] columns) =>
        new("MES", "ORDERS", columns, SchemaFingerprint.Compute("MES", "ORDERS", columns));

    private static MappingResolutionReport Resolve(TableSchema schema) =>
        NumericMappingDecisionResolver.Default.Resolve(schema, null, default);

    [Fact]
    public async Task W1Q_SqliteFaultAfterWrites_RollsBackEverything_ThenSameKeyRetryApplies()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            Assert.Equal(1, (await store.CommitAsync(K.Commit(K.Identity, 0, "w1q-key-1"), default)).Version);
            var before = K.Snapshot(path);

            var next = K.Commit(K.Identity, 1, "w1q-key-2", attempt: 2, batchStage: BatchStage.Verified,
                evidenceStage: BatchEvidenceStage.Verified, transactionId: "w1q-txn-2");
            SqliteEvidenceFaults.Hook = point => point == SqliteEvidenceFaults.AfterApply
                ? new IOException("w1q_simulated_commit_interruption")
                : null;
            try { await Assert.ThrowsAsync<IOException>(() => store.CommitAsync(next, default)); }
            finally { SqliteEvidenceFaults.Hook = null; }

            Assert.Equal(before, K.Snapshot(path));
            Assert.Equal(1, (await store.ReadStateAsync(K.Stream(K.Identity), default))!.Version);
            Assert.Single(await store.QueryAsync(K.Query(K.Identity), default));
            Assert.Equal(1, K.TableCount(path, "batch_evidence"));
            Assert.Equal(1, K.TableCount(path, "batch_evidence_idempotency"));

            var retried = await store.CommitAsync(next, default);
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, retried.Outcome);
            Assert.Equal(2, retried.Version);
            Assert.Equal(BatchStage.Verified, (await store.ReadStateAsync(K.Stream(K.Identity), default))!.Batch.Stage);
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task W1Q_FiveBatchFixturePrivateCopy_MigrationIsIdempotent_AndPreservesLegacyRows()
    {
        var path = K.CopyFixture("five-batch.db");
        try
        {
            var beforeDump = K.LegacyRowDump(path);
            var beforeCounts = K.Counts(path);
            Assert.Equal(5, beforeCounts["transfer_batches"]);
            Assert.DoesNotContain("batch_evidence", K.ListTables(path));

            var store = new SqliteStateStore(path);
            await store.InitializeAsync(default);
            Assert.Equal(beforeDump, K.LegacyRowDump(path));
            Assert.Equal(5, K.TableCount(path, "transfer_batches"));
            Assert.Equal("ok", K.ScalarText(path, "PRAGMA integrity_check"));

            var afterFirst = K.Snapshot(path);
            await store.InitializeAsync(default);
            await new SqliteStateStore(path).InitializeAsync(default);
            Assert.Equal(afterFirst, K.Snapshot(path));
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public void W1Q_NumberStar20_AndNullScale_AreNeverQuietlyDecidedAsZero()
    {
        var star20 = Schema(Number("LEAK_RATE", null, 20));
        var starReport = Resolve(star20);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, Assert.Single(starReport.Columns).Status);
        Assert.False(MappingResolutionRules.IsDdlReady(star20, starReport));

        var nullScale = Schema(Number("N", 15, null));
        var nullReport = Resolve(nullScale);
        Assert.NotEqual(MappingResolutionStatus.Decided, Assert.Single(nullReport.Columns).Status);
        Assert.False(MappingResolutionRules.IsDdlReady(nullScale, nullReport));

        var zeroScale = Schema(Number("N", 15, 0));
        var zeroReport = Resolve(zeroScale);
        var zeroRow = Assert.Single(zeroReport.Columns);
        Assert.Equal(MappingResolutionStatus.Decided, zeroRow.Status);
        Assert.True(MappingResolutionRules.IsDdlReady(zeroScale, zeroReport));
    }

    [Fact]
    public void W1Q_NegativeScale_And_ThreeAnomalousColumns_AreAllListedOnce()
    {
        var columns = new[]
        {
            Number("ID", 15, 0),
            Number("LEAK_RATE", null, 20),
            Number("AMOUNT", 10, -2)
        };
        var schema = Schema(columns);
        var report = Resolve(schema);

        Assert.Equal(3, report.Columns.Count);
        Assert.Equal(columns.Select(c => c.Name), report.Columns.Select(r => r.Column.Name));
        Assert.Equal(MappingResolutionStatus.Decided, report.Columns[0].Status); // ID -> BIGINT
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, report.Columns[1].Status); // NUMBER(*,20)
        Assert.Equal(MappingResolutionStatus.Decided, report.Columns[2].Status); // negative scale
        Assert.Equal("DECIMAL(12, 0)", report.Columns[2].Decision!.TargetType);
        Assert.Equal(10, report.Columns[2].Decision!.Precision);
        Assert.Equal(-2, report.Columns[2].Decision!.Scale);
        Assert.False(report.Columns[2].Decision!.IsLossy);
        Assert.False(MappingResolutionRules.IsDdlReady(schema, report)); // not all columns are decided
    }

    [Fact]
    public void W1Q_ScientificNotation_CultureInvariant_And_38DigitBoundary()
    {
        var old = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.True(ExactDecimal.TryParse("1.23E+5", out var sci));
            Assert.Equal(123000m, sci);
            Assert.True(ExactDecimal.TryParse("1234.56", out var invariant));
            Assert.Equal(1234.56m, invariant);
            Assert.False(ExactDecimal.TryParse("1.234,56", out _)); // comma is never the decimal point
            Assert.Equal("1.23", ExactDecimal.Normalize("1.2300"));
        }
        finally
        {
            CultureInfo.CurrentCulture = old;
        }

        var digits38 = new string('9', 38);
        Assert.True(ExactDecimal.Fits(digits38, 38, 0));
        Assert.False(ExactDecimal.Fits(digits38 + "9", 38, 0));
        Assert.False(ExactDecimal.TryParse("1E+400", out _)); // overflow must not become Infinity
    }
}