using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Translation;
using Xunit;

namespace LetheWake.Tests;

public sealed class FidelityTests
{
    private static readonly TableSyncConfig s_table = new()
    {
        Name = "orders",
        SourceSchema = "MES",
        SourceTable = "ORDERS",
        TargetTable = "ods_orders",
        Columns = ["ID", "CREATED", "QTY", "NOTE"],
        PrimaryKeys = ["ID"],
        PartitionColumn = "CREATED",
        ChecksumColumns = ["ID", "CREATED", "QTY", "NOTE"]
    };

    private static readonly ColumnSchema[] s_columns =
    [
        new("ID", CanonicalType.Int64, "NUMBER", false, 18, 0, IsPrimaryKey: true),
        new("CREATED", CanonicalType.DateTime, "DATE", false),
        new("QTY", CanonicalType.Decimal, "NUMBER", true, 18, 2),
        new("NOTE", CanonicalType.String, "VARCHAR2", true, MaxLength: 50)
    ];

    private static TableSchema Schema(ColumnSchema[] columns) =>
        new("MES", "ORDERS", columns, SchemaFingerprint.Compute("MES", "ORDERS", columns));

    [Fact]
    public void PrecisionScaleAndLengthArePartOfTheSchemaIdentity()
    {
        var original = Schema(s_columns);
        foreach (var change in new[] { s_columns[2] with { Scale = 4 }, s_columns[2] with { Precision = 28 }, s_columns[3] with { MaxLength = 500 } })
        {
            Assert.NotEqual(original.Fingerprint, Schema(s_columns.Select(c => c.Name == change.Name ? change : c).ToArray()).Fingerprint);
        }
    }

    [Theory]
    [InlineData("\\N")]
    [InlineData("line\u0001break")]
    [InlineData("line\u0002break")]
    public void UnrepresentableFieldIsNotSilentlyReplaced(string value)
    {
        using var encoder = new DorisRowEncoder();
        encoder.AppendRow(new RowRecord([1, null]));
        var before = encoder.WrittenBytes;
        Assert.Throws<InvalidDataException>(() => encoder.AppendRow(new RowRecord([2, value])));
        Assert.Equal(before, encoder.WrittenBytes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("CREATED")]
    public void DdlNeverGuessesAKey(string? partition)
    {
        var schema = Schema(s_columns.Select(c => c with { IsPrimaryKey = false }).ToArray());
        var table = s_table with { PrimaryKeys = [], PartitionColumn = partition };
        Assert.Throws<InvalidOperationException>(() => DorisSqlWriter.WriteCreateTableDdl("db", table, schema));
    }

    [Fact]
    public void MlogUsesTheOriginalPartitionKeyEvenAfterDeleteAndReinsert()
    {
        var split = new OracleMlogSinceSplit("log", "MLOG$_ORDERS", ["ID"], 97, 2);
        var query = OracleSqlWriter.WriteSelect(s_table, split).Sql;
        Assert.Contains("c.\"CREATED\"", query);
        Assert.Contains("PARTITION BY \"ID\", \"CREATED\"", query);
        Assert.Contains("b.\"CREATED\" = c.\"CREATED\"", query);
        Assert.Contains("LEAD(SEQUENCE$$)", query);
    }

    [Fact]
    public void ProjectionIsOrderedVersionedAndCanValidateAnOldPin()
    {
        var schema = Schema(s_columns);
        var projection = s_table with { Columns = ["ID", "CREATED", "QTY"] };
        var hash = SchemaFingerprint.ComputeProjection(schema, projection);
        Assert.StartsWith("v2:", hash);
        Assert.NotEqual(schema.Fingerprint, hash);
        Assert.NotEqual(hash, SchemaFingerprint.ComputeProjection(schema, projection with { Columns = ["CREATED", "ID", "QTY"] }));
        var unselectedChange = Schema([.. s_columns[..3], s_columns[3] with { MaxLength = 999 }]);
        Assert.True(SchemaFingerprint.Matches(hash, unselectedChange, projection));
        var old = SchemaFingerprint.ComputeLegacy("MES", "ORDERS", s_columns);
        Assert.True(SchemaFingerprint.Matches(old, schema, projection));
        Assert.False(SchemaFingerprint.Matches(new string('a', 64), schema, projection));
        Assert.Throws<InvalidOperationException>(() => SchemaFingerprint.Project(schema, s_table with { Columns = ["ID", "id"] }));
        Assert.Throws<InvalidOperationException>(() => SchemaFingerprint.Project(schema, s_table with { Columns = ["UNKNOWN"] }));
        Assert.DoesNotContain("NOTE", DorisSqlWriter.WriteCreateTableDdl("db", projection, schema));
    }

    [Fact]
    public void KeyValidationFollowsProjectionOrderAndRejectsNullKeys()
    {
        var table = s_table with { Columns = ["CREATED", "NOTE", "ID"] };
        var validate = TargetKey.CreateValidator(table);
        validate(new RowRecord([DateTime.UnixEpoch, null, 1], RowOperation.Delete));
        Assert.Throws<InvalidOperationException>(() => validate(new RowRecord([null, null, 1], RowOperation.Delete)));
        Assert.Throws<InvalidOperationException>(() => validate(new RowRecord([DateTime.UnixEpoch, null, DBNull.Value])));
        Assert.Throws<InvalidOperationException>(() => TargetKey.Resolve(table with { UpdateTimeColumn = "created" }));
        var missing = table with { Columns = ["ID", "NOTE"] };
        Assert.Throws<InvalidOperationException>(() => OracleSqlWriter.WriteSelect(missing, new OracleMlogSinceSplit("inc", "MLOG$_ORDERS", ["ID"], 0)));
    }

    [Fact]
    public void FingerprintsUseNullTaggedValuesFixedScaleAndMicroseconds()
    {
        var table = s_table with { ResolvedSchema = Schema(s_columns), ChecksumNumericColumn = "QTY" };
        var day = new DateOnly(2026, 12, 1);
        var oracle = OracleSqlWriter.WritePartitionFingerprintsQuery(table, day, day).Sql;
        var mysql = MySqlSqlWriter.WritePartitionFingerprintsQuery(table, day, day).Sql;
        var doris = DorisSqlWriter.WritePartitionFingerprintsQuery("db", table, day, day, "tp_orders").Sql;
        foreach (var query in new[] { oracle, mysql, doris })
        {
            Assert.Contains("IS NULL THEN 'N' ELSE CONCAT('V'", query);
            Assert.Contains("38,2", query);
        }

        Assert.Contains("AL32UTF8", oracle);
        Assert.Contains("NLS_NUMERIC_CHARACTERS", oracle);
        Assert.Contains("SS.FF6", oracle);
        Assert.Contains("%s.%f", mysql);
        Assert.Contains("%s.%f", doris);
        Assert.Contains("TEMPORARY PARTITION (`tp_orders`)", doris);
        Assert.Throws<NameGuardException>(() => DorisSqlWriter.WritePartitionFingerprintsQuery("db", table, day, day, "bad name"));
    }

    [Fact]
    public void LogPurgeRequiresTheExactAcknowledgedRange()
    {
        var stmt = OracleSqlWriter.WritePurgeMlogStatement("MES", "MLOG$_ORDERS", 21L, 33L);
        Assert.Contains("SEQUENCE$$ > :after_seq AND SEQUENCE$$ <= :last_seq", stmt.Sql);
        Assert.Equal(21L, stmt.Parameters[0].Value);
        Assert.Equal(33L, stmt.Parameters[1].Value);
        Assert.Throws<InvalidOperationException>(() => OracleSqlWriter.WritePurgeMlogStatement("MES", "LOG", 33L, 21L));
    }

    [Fact]
    public void TimestampReplayRequiresAnExplicitPositionAndUsesSourceWallTime()
    {
        Assert.Throws<InvalidOperationException>(() => SourceReadWindow.Since(s_table, null));
        var time = new DateTimeOffset(2026, 12, 10, 9, 10, 0, TimeSpan.FromHours(-6));
        var wm = new SyncWatermark(time, null, DateTimeOffset.UtcNow);
        Assert.Equal(time.DateTime.AddSeconds(-120), SourceReadWindow.Since(s_table, wm));
        Assert.Equal(DateTime.MinValue, SourceReadWindow.Since(s_table, wm with { LastUpdateTime = DateTimeOffset.MinValue }));
        Assert.Contains("SYSDATE", OracleSqlWriter.WriteSourceTimeQuery().Sql);
        Assert.Contains("CURRENT_TIMESTAMP(6)", MySqlSqlWriter.WriteSourceTimeQuery().Sql);
    }

    [Fact]
    public void NumericSplitsCoverTheWholeInt64RangeWithoutWrapping()
    {
        var ranges = SourceReadWindow.NumericSplits("id", long.MinValue, long.MaxValue, 3).Cast<NumericRangeSplit>().ToList();
        Assert.Equal(3, ranges.Count);
        Assert.Equal(long.MinValue, ranges[0].StartInclusive);
        Assert.Equal(long.MaxValue, ranges[^1].EndInclusive);
        Assert.Equal(ranges[0].EndInclusive + 1, ranges[1].StartInclusive);
        Assert.Equal(ranges[1].EndInclusive + 1, ranges[2].StartInclusive);
    }

    [Fact]
    public void DecimalMappingPreservesWideScalesAndRefusesLossyChecksums()
    {
        var schema = Schema([s_columns[0], s_columns[1], s_columns[2] with { Precision = 38, Scale = 24 }, s_columns[3]]);
        Assert.Contains("DECIMAL(38, 24)", DorisSqlWriter.WriteCreateTableDdl("db", s_table, schema));
        var bad = Schema([s_columns[0], s_columns[1], s_columns[2] with { Precision = 50 }, s_columns[3]]);
        Assert.Throws<InvalidOperationException>(() => DorisSqlWriter.WriteCreateTableDdl("db", s_table, bad));
        Assert.Equal(-0.28m, ExactDecimal.Parse("-.2800"));
        Assert.Equal(0m, ExactDecimal.Parse("-0.0000"));
        Assert.Throws<InvalidOperationException>(() => ExactDecimal.Parse("0.12345678901234567890123456789012"));
        Assert.Throws<InvalidOperationException>(() => ExactDecimal.Parse("12345678901234567890123456789012345678"));
    }
}
