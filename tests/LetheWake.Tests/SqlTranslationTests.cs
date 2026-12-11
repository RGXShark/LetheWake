using LetheWake.Contracts;
using LetheWake.Core.Translation;
using Xunit;

namespace LetheWake.Tests;

public sealed class SqlTranslationTests
{
    [Theory]
    [InlineData("WORK_ORDER")]
    [InlineData("MLOG$_WORK_ORDER")]
    [InlineData("col_1$a#2")]
    public void NameGuard_AcceptsValidIdentifiers(string identifier)
    {
        Assert.Equal(identifier, NameGuard.ValidateIdentifier(identifier));
    }

    [Theory]
    [InlineData("")]
    [InlineData("123abc")]
    [InlineData("users; DROP TABLE x")]
    [InlineData("col\"name")]
    [InlineData("col`name")]
    [InlineData("col name")]
    public void NameGuard_RejectsInjectionAndMalformedIdentifiers(string badIdentifier)
    {
        Assert.Throws<NameGuardException>(() => NameGuard.ValidateIdentifier(badIdentifier));
    }

    [Fact]
    public void OracleSqlWriter_TranslatesTypedSplitsToParameterizedSql()
    {
        var table = new TableSyncConfig
        {
            Name = "mes_work_order",
            SourceSchema = "MES",
            SourceTable = "WORK_ORDER",
            TargetTable = "ods_mes_work_order",
            Columns = ["ORDER_ID", "QTY", "UPDATE_TIME"],
            PrimaryKeys = ["ORDER_ID"],
            PartitionColumn = "CREATE_TIME",
            ChecksumNumericColumn = "QTY"
        };

        var rowIdStmt = OracleSqlWriter.WriteSelect(
            table, new OracleRowIdRangeSplit("r0", "AAAA", "ZZZZ"));
        Assert.Equal(
            "SELECT \"ORDER_ID\", \"QTY\", \"UPDATE_TIME\" FROM \"MES\".\"WORK_ORDER\" WHERE ROWID BETWEEN CHARTOROWID(:rid_start) AND CHARTOROWID(:rid_end)",
            rowIdStmt.Sql);
        Assert.Equal(2, rowIdStmt.Parameters.Count);

        var mlogStmt = OracleSqlWriter.WriteSelect(
            table, new OracleMlogSinceSplit("m0", "MLOG$_WORK_ORDER", ["ORDER_ID"], 42L));
        Assert.Contains("FROM \"MES\".\"MLOG$_WORK_ORDER\"", mlogStmt.Sql);
        Assert.Contains("WHERE SEQUENCE$$ > :last_seq", mlogStmt.Sql);
        Assert.Single(mlogStmt.Parameters);
        Assert.Equal(42L, mlogStmt.Parameters[0].Value);

        var extentStmt = OracleSqlWriter.WriteExtentRangesQuery("MES", "WORK_ORDER", 8);
        Assert.Contains("FROM dba_extents", extentStmt.Sql);
        Assert.Equal(3, extentStmt.Parameters.Count);

        var previewStmt = OracleSqlWriter.WriteSelect(table, new PreviewLimitSplit("p0", 15));
        Assert.Contains("WHERE ROWNUM <= :row_limit", previewStmt.Sql);
        Assert.Equal(15, previewStmt.Parameters[0].Value);
    }

    [Fact]
    public void MySqlSqlWriter_TranslatesTypedSplitsToParameterizedSql()
    {
        var table = new TableSyncConfig
        {
            Name = "wms_log",
            SourceSchema = "wms",
            SourceTable = "inventory_log",
            TargetTable = "ods_wms_inventory_log",
            Columns = ["id", "delta_qty", "update_time"],
            PrimaryKeys = ["id"],
            PartitionColumn = "create_time",
            ChecksumNumericColumn = "delta_qty"
        };

        var pkStmt = MySqlSqlWriter.WriteSelect(
            table, new NumericRangeSplit("pk_0", "id", 100, 200));
        Assert.Equal(
            "SELECT `id`, `delta_qty`, `update_time` FROM `wms`.`inventory_log` WHERE `id` >= @pk_start AND `id` <= @pk_end",
            pkStmt.Sql);
        Assert.Equal(100L, pkStmt.Parameters[0].Value);
        Assert.Equal(200L, pkStmt.Parameters[1].Value);

        var fpStmt = MySqlSqlWriter.WritePartitionFingerprintsQuery(
            table, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 7));
        Assert.Contains("GROUP BY DATE(`create_time`)", fpStmt.Sql);
        Assert.Contains("SUM(`delta_qty`)", fpStmt.Sql);
    }

    [Fact]
    public void DorisSqlWriter_GeneratesUniqueKeyAutoPartitionDdlWithKeysFirst()
    {
        var config = new TableSyncConfig
        {
            Name = "mes_work_order",
            SourceTable = "WORK_ORDER",
            TargetTable = "ods_mes_work_order",
            PrimaryKeys = ["ORDER_ID"],
            PartitionColumn = "CREATE_TIME"
        };

        ColumnSchema[] cols =
        [
            new("STATUS", CanonicalType.String, "VARCHAR2", true, MaxLength: 32),
            new("ORDER_ID", CanonicalType.Int64, "NUMBER", false, Precision: 18, Scale: 0, IsPrimaryKey: true),
            new("QTY", CanonicalType.Decimal, "NUMBER", true, Precision: 18, Scale: 4),
            new("CREATE_TIME", CanonicalType.DateTime, "DATE", false)
        ];

        var schema = new TableSchema("MES", "WORK_ORDER", cols, SchemaFingerprint.Compute("MES", "WORK_ORDER", cols));
        var ddl = DorisSqlWriter.WriteCreateTableDdl("ods_mfg", config, schema);

        // Key columns (ORDER_ID, CREATE_TIME) must precede value columns (STATUS, QTY) in Doris DDL.
        var orderIdx = ddl.IndexOf("`ORDER_ID` BIGINT NOT NULL", StringComparison.Ordinal);
        var createIdx = ddl.IndexOf("`CREATE_TIME` DATETIME(6) NOT NULL", StringComparison.Ordinal);
        var statusIdx = ddl.IndexOf("`STATUS` VARCHAR(64) NULL", StringComparison.Ordinal);

        Assert.True(orderIdx > 0 && createIdx > orderIdx && statusIdx > createIdx);
        Assert.Contains("UNIQUE KEY(`ORDER_ID`, `CREATE_TIME`)", ddl);
        Assert.Contains("AUTO PARTITION BY RANGE (date_trunc(`CREATE_TIME`, 'day')) ()", ddl);
        Assert.Contains("\"enable_unique_key_merge_on_write\" = \"true\"", ddl);
    }

    [Fact]
    public void DorisPartitionRangeParser_MatchesStrictLowerBoundOnly()
    {
        const string nov30Range = "[types: [DATETIMEV2]; keys: [2026-11-30 00:00:00]; ..types: [DATETIMEV2]; keys: [2026-12-01 00:00:00]; )";
        const string dec01Range = "[types: [DATETIMEV2]; keys: [2026-12-01 00:00:00]; ..types: [DATETIMEV2]; keys: [2026-12-02 00:00:00]; )";

        Assert.True(DorisPartitionRangeParser.MatchesLowerBoundDay(nov30Range, new DateOnly(2026, 11, 30)));
        Assert.False(DorisPartitionRangeParser.MatchesLowerBoundDay(nov30Range, new DateOnly(2026, 12, 1)));
        Assert.True(DorisPartitionRangeParser.MatchesLowerBoundDay(dec01Range, new DateOnly(2026, 12, 1)));
        Assert.False(DorisPartitionRangeParser.MatchesLowerBoundDay(dec01Range, new DateOnly(2026, 12, 2)));
    }

    [Fact]
    public void CrossDbMd5HashChecksum_GeneratedConsistentlyAcrossOracleMySqlAndDoris()
    {
        var table = new TableSyncConfig
        {
            Name = "status_only",
            SourceTable = "WORK_ORDER",
            TargetTable = "ods_mes_work_order",
            PartitionColumn = "CREATE_TIME",
            ChecksumColumns = ["ORDER_ID", "STATUS"]
        };

        var from = new DateOnly(2026, 12, 1);
        var to = new DateOnly(2026, 12, 7);

        var oracleStmt = OracleSqlWriter.WritePartitionFingerprintsQuery(table, from, to);
        var mysqlStmt = MySqlSqlWriter.WritePartitionFingerprintsQuery(table, from, to);
        var dorisStmt = DorisSqlWriter.WritePartitionFingerprintsQuery("ods_mfg", table, from, to);

        Assert.Contains("STANDARD_HASH(", oracleStmt.Sql);
        Assert.Contains("'MD5'", oracleStmt.Sql);
        Assert.Contains("CONV(SUBSTR(MD5(CONCAT_WS('|'", mysqlStmt.Sql);
        Assert.Contains("CONV(SUBSTR(MD5(CONCAT_WS('|'", dorisStmt.Sql);
    }

    [Fact]
    public void OracleSqlWriter_BoundedMlogQuery_RespectsMaxRows()
    {
        var table = new TableSyncConfig
        {
            Name = "mes_work_order",
            SourceSchema = "MES",
            SourceTable = "WORK_ORDER",
            TargetTable = "ods_mes_work_order",
            Columns = ["ORDER_ID", "STATUS"],
            PrimaryKeys = ["ORDER_ID"]
        };

        var stmt = OracleSqlWriter.WriteSelect(
            table, new OracleMlogSinceSplit("m0", "MLOG$_WORK_ORDER", ["ORDER_ID"], 100L, MaxRows: 5000));

        Assert.Contains("WHERE ROWNUM <= :max_rows", stmt.Sql);
        Assert.Equal(2, stmt.Parameters.Count);
        Assert.Equal(5000, stmt.Parameters[1].Value);
    }
}
