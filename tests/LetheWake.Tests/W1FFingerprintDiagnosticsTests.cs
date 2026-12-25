using LetheWake.Contracts;
using LetheWake.Core.Mapping;
using LetheWake.Core.Translation;
using Xunit;

namespace LetheWake.Tests;

/// <summary>W1-F: fingerprint semantics proof gate and the three distinct target diagnostics.</summary>
public sealed class W1FFingerprintDiagnosticsTests
{
    private static ColumnSchema Number(string name, int? precision, int? scale, bool isPk = false) =>
        new(name, CanonicalType.Decimal, "NUMBER", !isPk, precision, scale, IsPrimaryKey: isPk);

    private static TableSchema Schema(params ColumnSchema[] columns) =>
        new("MES", "ORDERS", columns, SchemaFingerprint.Compute("MES", "ORDERS", columns));

    private static TableSyncConfig Table(TableSchema schema, params string[] checksumColumns) => new()
    {
        Name = "orders",
        SourceSchema = "MES",
        SourceTable = "ORDERS",
        TargetTable = "ods_orders",
        PartitionColumn = "CREATED",
        ResolvedSchema = schema,
        ChecksumColumns = [.. checksumColumns]
    };

    [Fact]
    public void ProvenDecimalSchema_ProducesFingerprintSql_ForAllThreeDialects()
    {
        var schema = Schema(
            Number("ORDER_ID", 15, 0, isPk: true),
            Number("QTY", 18, 2),
            Number("CREATED", 14, 0));
        var table = Table(schema, "ORDER_ID", "QTY") with { ChecksumNumericColumn = "QTY" };
        var day = new DateOnly(2026, 12, 1);

        var oracle = OracleSqlWriter.WritePartitionFingerprintsQuery(table, day, day).Sql;
        var mysql = MySqlSqlWriter.WritePartitionFingerprintsQuery(table, day, day).Sql;
        var doris = DorisSqlWriter.WritePartitionFingerprintsQuery("db", table, day, day).Sql;

        Assert.Contains("38,2", oracle);
        Assert.Contains("38,2", mysql);
        Assert.Contains("38,2", doris);
        Assert.Contains("IS NULL THEN 'N' ELSE CONCAT('V'", oracle);
        Assert.Contains("IS NULL THEN 'N' ELSE CONCAT('V'", doris);
    }

    [Fact]
    public void NegativeScaleDecimalColumn_FingerprintSemanticsAreUnproven_AndBlockAutoRepair()
    {
        // NUMBER(10,-2) has a lossless DDL mapping (DECIMAL(12,0)) but its Oracle
        // fixed-scale TO_CHAR mask cannot be proven to render the same text as Doris.
        var schema = Schema(Number("AMOUNT", 10, -2));
        var table = Table(schema, "AMOUNT");
        var day = new DateOnly(2026, 12, 1);

        var oracle = Assert.Throws<InvalidOperationException>(() =>
            OracleSqlWriter.WritePartitionFingerprintsQuery(table, day, day));
        Assert.StartsWith(FingerprintSemantics.UnprovenCode, oracle.Message);
        Assert.Contains("automatic repair disabled", oracle.Message);

        Assert.Throws<InvalidOperationException>(() => MySqlSqlWriter.WritePartitionFingerprintsQuery(table, day, day));
        Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WritePartitionFingerprintsQuery("db", table, day, day));
    }

    [Theory]
    [InlineData(5, 8)]
    [InlineData(38, 38)]
    [InlineData(38, 24)]
    public void DecimalShapesOutsideTheProvenRange_RefuseFingerprintSql(int precision, int scale)
    {
        var schema = Schema(Number("AMOUNT", precision, scale));
        var table = Table(schema, "AMOUNT");
        var day = new DateOnly(2026, 12, 1);

        if (precision == 38 && scale == 24)
        {
            // 38,24 is the existing proven wide-decimal checksum shape.
            Assert.NotEmpty(DorisSqlWriter.WritePartitionFingerprintsQuery("db", table, day, day).Sql);
            return;
        }

        var error = Assert.Throws<InvalidOperationException>(() =>
            DorisSqlWriter.WritePartitionFingerprintsQuery("db", table, day, day));
        Assert.StartsWith(FingerprintSemantics.UnprovenCode, error.Message);
    }

    [Fact]
    public void FingerprintSemantics_FindUnprovenReason_CoversShapesDirectly()
    {
        Assert.Null(FingerprintSemantics.FindUnprovenReason(Number("OK", 18, 2)));
        Assert.Null(FingerprintSemantics.FindUnprovenReason(new ColumnSchema("D", CanonicalType.DateTime, "DATE", false)));
        Assert.NotNull(FingerprintSemantics.FindUnprovenReason(Number("NEG", 10, -2)));
        Assert.NotNull(FingerprintSemantics.FindUnprovenReason(Number("WIDE", 5, 8)));
        Assert.NotNull(FingerprintSemantics.FindUnprovenReason(Number("SCALE38", 38, 38)));
        Assert.Equal("unsupported_checksum_type",
            FingerprintSemantics.FindUnprovenReason(new ColumnSchema("F", CanonicalType.Double, "BINARY_DOUBLE", true)));
        Assert.NotNull(FingerprintSemantics.FindUnprovenReason(
            new ColumnSchema("TS", CanonicalType.DateTime, "TIMESTAMP", true, Scale: 7)));
        Assert.Null(FingerprintSemantics.FindUnprovenReason(null));
    }

    [Fact]
    public void FingerprintSemantics_WithoutResolvedSchema_KeepsLegacyPath()
    {
        var table = new TableSyncConfig
        {
            Name = "orders", SourceSchema = "MES", SourceTable = "ORDERS", TargetTable = "ods_orders",
            PartitionColumn = "CREATED", ChecksumColumns = ["ID"], ChecksumNumericColumn = "QTY"
        };
        var day = new DateOnly(2026, 12, 1);
        var sql = DorisSqlWriter.WritePartitionFingerprintsQuery("db", table, day, day).Sql;
        Assert.Contains("38,6", sql);
    }

    [Theory]
    [InlineData(1146, DorisTargetDiagnosticKind.TableMissing, "target_table_missing")]
    [InlineData(1049, DorisTargetDiagnosticKind.TableMissing, "target_table_missing")]
    [InlineData(1044, DorisTargetDiagnosticKind.PermissionInsufficient, "target_permission_insufficient")]
    [InlineData(1045, DorisTargetDiagnosticKind.PermissionInsufficient, "target_permission_insufficient")]
    [InlineData(1142, DorisTargetDiagnosticKind.PermissionInsufficient, "target_permission_insufficient")]
    [InlineData(1227, DorisTargetDiagnosticKind.PermissionInsufficient, "target_permission_insufficient")]
    [InlineData(1054, DorisTargetDiagnosticKind.StructureIncompatible, "target_structure_incompatible")]
    [InlineData(1050, DorisTargetDiagnosticKind.StructureIncompatible, "target_structure_incompatible")]
    [InlineData(1060, DorisTargetDiagnosticKind.StructureIncompatible, "target_structure_incompatible")]
    public void ErrorNumbers_AreClassifiedIntoTheThreeDistinctTargetDiagnoses(int number,
        DorisTargetDiagnosticKind kind, string code)
    {
        var diagnostic = DorisTargetDiagnostics.Classify(number, "synthetic target error");
        Assert.Equal(kind, diagnostic.Kind);
        Assert.Equal(code, diagnostic.Code);
        Assert.True(diagnostic.IsBlocking);
        Assert.True(DorisTargetDiagnostics.TryClassify(number, "synthetic target error", out var same));
        Assert.Equal(kind, same.Kind);
    }

    [Theory]
    [InlineData("Table 'ods_mfg.ods_orders' doesn't exist", DorisTargetDiagnosticKind.TableMissing)]
    [InlineData("Unknown table 'ods_orders'", DorisTargetDiagnosticKind.TableMissing)]
    [InlineData("Access denied for user 'etl'@'%' to database 'ods_mfg'", DorisTargetDiagnosticKind.PermissionInsufficient)]
    [InlineData("SELECT command denied to user 'etl'@'%' for table 'ods_orders'", DorisTargetDiagnosticKind.PermissionInsufficient)]
    [InlineData("Unknown column 'QTY' in 'field list'", DorisTargetDiagnosticKind.StructureIncompatible)]
    [InlineData("You have an error in your SQL syntax; check the manual", DorisTargetDiagnosticKind.Unclassified)]
    public void ErrorMessages_AreClassified_WithoutClaimingMoreThanTextSupports(string message,
        DorisTargetDiagnosticKind expected)
    {
        var diagnostic = DorisTargetDiagnostics.Classify(null, message);
        Assert.Equal(expected, diagnostic.Kind);
    }

    [Fact]
    public void ExceptionChain_IsClassified_WithoutReferencingADriverAssembly()
    {
        var inner = new FakeDbException(1146, "Table 'ods_mfg.ods_orders' doesn't exist");
        var outer = new InvalidOperationException("ddl probe failed", inner);

        var diagnostic = DorisTargetDiagnostics.Classify(outer);
        Assert.Equal(DorisTargetDiagnosticKind.TableMissing, diagnostic.Kind);
        Assert.Equal(DorisTargetDiagnostics.TableMissingCode, diagnostic.Code);

        var aggregate = new AggregateException(new InvalidOperationException("not this"), new FakeDbException(1142,
            "SELECT command denied"));
        Assert.Equal(DorisTargetDiagnosticKind.PermissionInsufficient, DorisTargetDiagnostics.Classify(aggregate).Kind);

        Assert.Equal(DorisTargetDiagnosticKind.StructureIncompatible,
            DorisTargetDiagnostics.Classify(new FakeDbException(1054, "Unknown column 'X' in 'field list'")).Kind);
    }

    [Fact]
    public void CompareStructure_DistinguishesMissingOrMismatchedTargetShape()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0), Number("QTY", 18, 4));
        var report = NumericMappingDecisionResolver.Default.Resolve(schema, null, default);
        var decisions = MappingResolutionRules.RequireDdlDecisions(schema, report);

        Assert.Null(DorisTargetDiagnostics.CompareStructure(decisions,
        [
            new DorisTargetColumn("ORDER_ID", "BIGINT"),
            new DorisTargetColumn("qty", "DECIMAL(18, 4)")
        ]));

        var missing = DorisTargetDiagnostics.CompareStructure(decisions,
            [new DorisTargetColumn("ORDER_ID", "BIGINT")]);
        Assert.Equal(DorisTargetDiagnosticKind.StructureIncompatible, missing!.Kind);
        Assert.Equal(DorisTargetDiagnostics.StructureIncompatibleCode, missing.Code);
        Assert.Contains("QTY", missing.Detail);

        var wrongType = DorisTargetDiagnostics.CompareStructure(decisions,
        [
            new DorisTargetColumn("ORDER_ID", "BIGINT"),
            new DorisTargetColumn("QTY", "DOUBLE")
        ]);
        Assert.Equal(DorisTargetDiagnosticKind.StructureIncompatible, wrongType!.Kind);

        var extra = DorisTargetDiagnostics.CompareStructure(decisions,
        [
            new DorisTargetColumn("ORDER_ID", "BIGINT"),
            new DorisTargetColumn("QTY", "DECIMAL(18, 4)"),
            new DorisTargetColumn("UNEXPECTED", "STRING")
        ]);
        Assert.Equal(DorisTargetDiagnosticKind.StructureIncompatible, extra!.Kind);
        Assert.Contains("UNEXPECTED", extra.Detail);
    }

    [Fact]
    public void TheThreeDiagnosesUseDistinctMachineCodes()
    {
        var missing = DorisTargetDiagnostics.Classify(1146, "x");
        var permission = DorisTargetDiagnostics.Classify(1044, "x");
        var structure = DorisTargetDiagnostics.Classify(1054, "x");
        Assert.Equal(3, new[] { missing.Code, permission.Code, structure.Code }.Distinct(StringComparer.Ordinal).Count());
    }

    private sealed class FakeDbException(int number, string message) : Exception(message)
    {
        public int Number { get; } = number;
    }
}