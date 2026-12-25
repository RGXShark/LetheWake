using System.Text.Json;
using LetheWake.Contracts;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// R3 supplement for the E→F mapping input boundary. The raw TableSchema returned by
/// ISourceAdapter.DescribeTableAsync is the authority for the F-side mapping report: the report may not
/// drop, add, reorder, duplicate, rename, or rewrite any source column. These tests exercise only the
/// W0 scripted stand-in and the DDL gate; they do not define W1 conversion policy.
/// </summary>
public sealed class W0MappingSchemaTests
{
    private static readonly IMappingDecisionResolver s_resolver = StubMappingDecisionResolver.Demo();

    [Fact]
    public void RawSchemaGate_AcceptsResolverReport_WhenEveryColumnIsDecided()
    {
        var schema = OrdersSchema();
        var report = ResolvedOrders();

        Assert.Equal(schema.Fingerprint, report.SchemaFingerprint);
        Assert.Equal(schema.Columns, report.Columns.Select(c => c.Column));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        Assert.True(MappingResolutionRules.IsDdlReady(report));

        var decisions = MappingResolutionRules.RequireDdlDecisions(schema, report);
        Assert.Equal(["ORDER_ID", "LINE_NO"], decisions.Select(d => d.SourceColumn));
        Assert.Equal(["BIGINT", "BIGINT"], decisions.Select(d => d.TargetType));
        Assert.Equal(decisions, MappingResolutionRules.RequireDdlDecisions(report));
    }

    [Fact]
    public void Resolver_RejectsNullSchemaAndEmptyOrNullColumns()
    {
        var nullSchema = Assert.Throws<ArgumentNullException>(() => s_resolver.Resolve(null!, null, default));
        Assert.Equal("schema", nullSchema.ParamName);

        Assert.Throws<ArgumentException>(() =>
            s_resolver.Resolve(new TableSchema("MES", "ORDERS", [], "schema-fp-01"), null, default));
        Assert.Throws<ArgumentException>(() =>
            s_resolver.Resolve(new TableSchema("MES", "ORDERS", null!, "schema-fp-01"), null, default));
    }

    [Fact]
    public void Resolver_RejectsBlankColumnName()
    {
        var blank = MappingDecisionResolutionFixtures.Number("   ", 15, 0);
        Assert.Throws<ArgumentException>(() =>
            s_resolver.Resolve(MappingDecisionResolutionFixtures.Schema(blank), null, default));
    }

    [Fact]
    public void Resolver_RejectsDuplicateColumnNames_WithDuplicateColumnCode()
    {
        var schema = MappingDecisionResolutionFixtures.Schema(
            MappingDecisionResolutionFixtures.Number("ORDER_ID", 15, 0),
            MappingDecisionResolutionFixtures.Number("ORDER_ID", 15, 0));

        var error = Assert.Throws<ArgumentException>(() => s_resolver.Resolve(schema, null, default));
        Assert.Contains(MappingResolutionCodes.DuplicateColumn, error.Message);
    }

    [Fact]
    public void Resolver_DistinguishesColumnNamesByOrdinal()
    {
        var schema = MappingDecisionResolutionFixtures.Schema(
            MappingDecisionResolutionFixtures.Number("ORDER_ID", 15, 0),
            MappingDecisionResolutionFixtures.Number("order_id", 15, 0));

        var report = s_resolver.Resolve(schema, null, default);

        Assert.Equal(2, report.Columns.Count);
        Assert.Equal(["ORDER_ID", "order_id"], report.Columns.Select(c => c.Column.Name));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
    }

    [Fact]
    public void RawSchemaGate_RejectsMissingColumn()
    {
        var schema = OrdersSchema();
        var report = ResolvedOrders();
        var missing = report with { Columns = [report.Columns[0]] };

        AssertRejectedBySchemaGate(schema, missing, MappingResolutionCodes.SchemaMismatch);

        // The single-argument gate has no original schema to compare with, so it cannot see the missing column.
        Assert.True(MappingResolutionRules.IsDdlReady(missing));
    }

    [Fact]
    public void RawSchemaGate_RejectsExtraColumn()
    {
        var schema = OrdersSchema();
        var report = ResolvedOrders();
        var extra = s_resolver.Resolve(
            MappingDecisionResolutionFixtures.Schema(MappingDecisionResolutionFixtures.Number("EXTRA", 15, 0)),
            null, default).Columns.Single();
        var withExtra = report with { Columns = [.. report.Columns, extra] };

        AssertRejectedBySchemaGate(schema, withExtra, MappingResolutionCodes.SchemaMismatch);
        Assert.True(MappingResolutionRules.IsDdlReady(withExtra));
    }

    [Fact]
    public void RawSchemaGate_RejectsReorderedColumns()
    {
        var schema = OrdersSchema();
        var report = ResolvedOrders();
        var reordered = report with { Columns = [report.Columns[1], report.Columns[0]] };

        AssertRejectedBySchemaGate(schema, reordered, MappingResolutionCodes.SchemaMismatch);
        Assert.True(MappingResolutionRules.IsDdlReady(reordered));
    }

    [Fact]
    public void RawSchemaGate_RejectsDuplicateReportColumns()
    {
        var report = ResolvedOrders();
        var duplicated = report with { Columns = [report.Columns[0], report.Columns[0]] };

        AssertRejectedBySchemaGate(OrdersSchema(), duplicated, MappingResolutionCodes.DuplicateColumn);
    }

    [Fact]
    public void RawSchemaGate_RejectsDuplicateColumnsInOriginalSchema()
    {
        var duplicateColumn = MappingDecisionResolutionFixtures.Number("ORDER_ID", 15, 0);
        var duplicateSchema = new TableSchema("MES", "ORDERS", [duplicateColumn, duplicateColumn], "schema-fp-01");
        var resolved = s_resolver.Resolve(MappingDecisionResolutionFixtures.Schema(duplicateColumn), null, default);
        var other = s_resolver.Resolve(
            MappingDecisionResolutionFixtures.Schema(MappingDecisionResolutionFixtures.Number("OTHER", 15, 0)),
            null, default).Columns.Single();
        var report = new MappingResolutionReport
        {
            Columns = [resolved.Columns.Single(), other],
            SchemaFingerprint = duplicateSchema.Fingerprint
        };

        AssertRejectedBySchemaGate(duplicateSchema, report, MappingResolutionCodes.DuplicateColumn);
    }

    [Fact]
    public void RawSchemaGate_RejectsColumnNameMismatch()
    {
        var schema = OrdersSchema();
        var report = ResolvedOrders();
        var wrongName = report.Columns[1] with
        {
            Column = report.Columns[1].Column with { Name = "NOT_LINE_NO" },
            Decision = report.Columns[1].Decision! with { SourceColumn = "NOT_LINE_NO" }
        };
        var tampered = report with { Columns = [report.Columns[0], wrongName] };

        AssertRejectedBySchemaGate(schema, tampered, MappingResolutionCodes.SchemaMismatch);
    }

    [Theory]
    [InlineData("native_type")]
    [InlineData("precision")]
    [InlineData("scale")]
    public void RawSchemaGate_RejectsTamperedColumnMetadata(string field)
    {
        var schema = OrdersSchema();
        var report = ResolvedOrders();
        var row = report.Columns[0];

        // Keep the report internally consistent while changing both the row's Column metadata and its
        // Decision metadata, so only the comparison with the original E-side schema can catch the rewrite.
        var tamperedRow = field switch
        {
            "native_type" => row with
            {
                Column = row.Column with { NativeType = "INTEGER" },
                Decision = row.Decision! with { NativeType = "INTEGER" }
            },
            "precision" => row with
            {
                Column = row.Column with { Precision = 16 },
                Decision = row.Decision! with { Precision = 16 }
            },
            "scale" => row with
            {
                Column = row.Column with { Scale = 1 },
                Decision = row.Decision! with { Scale = 1 }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        var tampered = report with { Columns = [tamperedRow, report.Columns[1]] };

        AssertRejectedBySchemaGate(schema, tampered, MappingResolutionCodes.SchemaMismatch);
    }

    [Fact]
    public void RawSchemaGate_RejectsSchemaFingerprintMismatch()
    {
        var report = ResolvedOrders() with { SchemaFingerprint = "schema-fp-other" };

        AssertRejectedBySchemaGate(OrdersSchema(), report, MappingResolutionCodes.SchemaMismatch);
    }

    [Fact]
    public void RawSchemaGate_RejectsWhenOriginalSchemaFingerprintDiffersFromReport()
    {
        var original = OrdersSchema() with { Fingerprint = "schema-fp-other" };
        var report = ResolvedOrders();

        AssertRejectedBySchemaGate(original, report, MappingResolutionCodes.SchemaMismatch);
    }

    [Fact]
    public void RawSchemaGate_RejectsNullOriginalSchemaAndNullReport()
    {
        var schema = OrdersSchema();
        var report = ResolvedOrders();

        Assert.False(MappingResolutionRules.IsDdlReady((TableSchema?)null, report));
        Assert.Throws<InvalidOperationException>(() => MappingResolutionRules.RequireDdlDecisions((TableSchema?)null, report));
        Assert.False(MappingResolutionRules.IsDdlReady(schema, (MappingResolutionReport?)null));
        Assert.Throws<InvalidOperationException>(() => MappingResolutionRules.RequireDdlDecisions(schema, (MappingResolutionReport?)null));
    }

    [Fact]
    public void Counterexample8_DecisionOwnedByAnotherColumn_IsRejectedByBothGates()
    {
        var schema = OrdersSchema();
        var report = ResolvedOrders();
        var mismatched = report.Columns[0] with
        {
            Decision = report.Columns[0].Decision! with { SourceColumn = "LINE_NO" }
        };
        var tampered = report with { Columns = [mismatched, report.Columns[1]] };

        AssertRejectedByBothGates(schema, tampered, MappingResolutionCodes.InvalidDecision);
    }

    [Fact]
    public void Counterexample9_DecisionWithoutExplicitStatus_IsRejectedByBothGates()
    {
        var schema = OrdersSchema();
        var report = ResolvedOrders();
        var missingStatus = report.Columns[0] with { Status = null };
        var tampered = report with { Columns = [missingStatus, report.Columns[1]] };

        AssertRejectedByBothGates(schema, tampered, MappingResolutionCodes.NotDecided);
    }

    [Fact]
    public void RawSchemaGate_RejectsDecisionWithForeignNativeType()
    {
        var schema = OrdersSchema();
        var report = ResolvedOrders();
        var mismatched = report.Columns[0] with
        {
            Decision = report.Columns[0].Decision! with { NativeType = "INTEGER" }
        };
        var tampered = report with { Columns = [mismatched, report.Columns[1]] };

        AssertRejectedByBothGates(schema, tampered, MappingResolutionCodes.InvalidDecision);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("VARCHAR(64)")]
    public void UnconfirmedOverride_AlwaysNeedsConfirmation_WithoutDecision(string? targetType)
    {
        var schema = OrdersSchema();
        var report = s_resolver.Resolve(schema,
            [new MappingOverride { SourceColumn = "ORDER_ID", TargetType = targetType }], default);
        var row = report.Columns[0];

        Assert.Equal<MappingResolutionStatus?>(MappingResolutionStatus.NeedsConfirmation, row.Status);
        Assert.Null(row.Decision);
        Assert.NotNull(row.Candidate);
        AssertRejectedByBothGates(schema, report);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ConfirmedOverride_WithBlankTargetType_IsBlockedAndCannotEnterDdl(string? targetType)
    {
        var schema = OrdersSchema();
        var report = s_resolver.Resolve(schema,
            [new MappingOverride { SourceColumn = "ORDER_ID", TargetType = targetType, Confirmed = true }], default);
        var row = report.Columns[0];

        Assert.Equal<MappingResolutionStatus?>(MappingResolutionStatus.Blocked, row.Status);
        Assert.Null(row.Decision);
        Assert.Null(row.Candidate);
        Assert.Equal(MappingResolutionCodes.InvalidCandidate, row.BlockerCode);
        AssertRejectedByBothGates(schema, report);
    }

    [Theory]
    [InlineData("NO_SUCH_COLUMN")]
    [InlineData("order_id")]
    [InlineData("")]
    public void Resolver_RejectsOverrideForUnknownColumn_WithUnknownOverrideColumnCode(string sourceColumn)
    {
        var error = Assert.Throws<ArgumentException>(() => s_resolver.Resolve(OrdersSchema(),
            [new MappingOverride { SourceColumn = sourceColumn, TargetType = "BIGINT", Confirmed = true }], default));

        Assert.Contains(MappingResolutionCodes.UnknownOverrideColumn, error.Message);
    }

    [Fact]
    public void DuplicateConflictingOverrides_BlockTheColumn_InsteadOfLastWins()
    {
        var schema = OrdersSchema();
        var report = s_resolver.Resolve(schema,
        [
            new MappingOverride { SourceColumn = "ORDER_ID", TargetType = "BIGINT", Confirmed = true },
            new MappingOverride { SourceColumn = "ORDER_ID", TargetType = "VARCHAR(64)", Confirmed = true }
        ], default);

        var blocked = report.Columns[0];
        Assert.Equal<MappingResolutionStatus?>(MappingResolutionStatus.Blocked, blocked.Status);
        Assert.Equal(MappingResolutionCodes.InvalidCandidate, blocked.BlockerCode);
        Assert.Null(blocked.Decision);
        Assert.Null(blocked.Candidate);
        Assert.Equal(2, report.Columns.Count);
        Assert.Equal<MappingResolutionStatus?>(MappingResolutionStatus.Decided, report.Columns[1].Status);
        AssertRejectedByBothGates(schema, report);
    }

    [Fact]
    public void DuplicateIdenticalOverrides_AlsoBlockTheColumn()
    {
        var schema = OrdersSchema();
        var overrideItem = new MappingOverride
        {
            SourceColumn = "ORDER_ID", TargetType = "BIGINT", Confirmed = true
        };
        var report = s_resolver.Resolve(schema, [overrideItem, overrideItem], default);

        var blocked = report.Columns[0];
        Assert.Equal<MappingResolutionStatus?>(MappingResolutionStatus.Blocked, blocked.Status);
        Assert.Equal(MappingResolutionCodes.InvalidCandidate, blocked.BlockerCode);
        Assert.Null(blocked.Decision);
        AssertRejectedByBothGates(schema, report);
    }

    [Fact]
    public void Candidate_IsNeverADdlDecision_UnderTheRawSchemaGate()
    {
        var schema = MappingDecisionResolutionFixtures.Schema(
            MappingDecisionResolutionFixtures.Number("LEAK_RATE", null, 20));
        var report = s_resolver.Resolve(schema, null, default);
        var row = report.Columns.Single();

        Assert.Equal<MappingResolutionStatus?>(MappingResolutionStatus.NeedsConfirmation, row.Status);
        Assert.Null(row.Decision);
        Assert.NotNull(row.Candidate);
        Assert.Equal("DECIMAL(38,20)", row.Candidate!.TargetType);
        AssertRejectedByBothGates(schema, report);
    }

    [Fact]
    public void PrecisionAndScale_NullIsNotZero_AndDecisionPreservesRawMetadata()
    {
        var nullPrecision = new ColumnSchema("NULL_PRECISION", CanonicalType.Decimal, "NUMBER", true, null, 0);
        var zeroPrecision = new ColumnSchema("ZERO_PRECISION", CanonicalType.Decimal, "NUMBER", true, 0, 0);
        var schema = MappingDecisionResolutionFixtures.Schema(nullPrecision, zeroPrecision);
        var report = s_resolver.Resolve(schema,
        [
            new MappingOverride { SourceColumn = "NULL_PRECISION", TargetType = "DECIMAL(18,0)", Confirmed = true },
            new MappingOverride { SourceColumn = "ZERO_PRECISION", TargetType = "DECIMAL(18,0)", Confirmed = true }
        ], default);

        Assert.Null(report.Columns[0].Column.Precision);
        Assert.Null(report.Columns[0].Decision!.Precision);
        Assert.Equal(0, report.Columns[0].Column.Scale);
        Assert.Equal(0, report.Columns[0].Decision!.Scale);
        Assert.Equal(0, report.Columns[1].Column.Precision);
        Assert.Equal(0, report.Columns[1].Decision!.Precision);
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        Assert.Equal(2, MappingResolutionRules.RequireDdlDecisions(schema, report).Count);
    }

    [Fact]
    public void NegativeScale_AndLargePrecision_ArePreservedByRawMetadata()
    {
        var negative = MappingDecisionResolutionFixtures.Number("NEG_SCALE", 10, -2);
        var large = MappingDecisionResolutionFixtures.Number("LARGE_PRECISION", 38, 6);
        var schema = MappingDecisionResolutionFixtures.Schema(negative, large);
        var report = s_resolver.Resolve(schema,
            [new MappingOverride { SourceColumn = "LARGE_PRECISION", TargetType = "DECIMAL(38,6)", Confirmed = true }],
            default);

        Assert.Equal<MappingResolutionStatus?>(MappingResolutionStatus.Decided, report.Columns[0].Status);
        Assert.Equal("DECIMAL(12,0)", report.Columns[0].Decision!.TargetType);
        Assert.Equal(10, report.Columns[0].Decision!.Precision);
        Assert.Equal(-2, report.Columns[0].Decision!.Scale);

        Assert.Equal<MappingResolutionStatus?>(MappingResolutionStatus.Decided, report.Columns[1].Status);
        Assert.Equal("DECIMAL(38,6)", report.Columns[1].Decision!.TargetType);
        Assert.Equal(38, report.Columns[1].Decision!.Precision);
        Assert.Equal(6, report.Columns[1].Decision!.Scale);
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
    }

    [Fact]
    public void NegativeScaleBeyondTheDemoRules_IsBlocked_NotSilentlyClamped()
    {
        var schema = MappingDecisionResolutionFixtures.Schema(
            MappingDecisionResolutionFixtures.Number("NEG_TOO_WIDE", 38, -1));
        var report = s_resolver.Resolve(schema, null, default);
        var row = report.Columns.Single();

        Assert.Equal<MappingResolutionStatus?>(MappingResolutionStatus.Blocked, row.Status);
        Assert.Equal(MappingResolutionCodes.UnsupportedNativeType, row.BlockerCode);
        Assert.Null(row.Decision);
        Assert.False(MappingResolutionRules.IsDdlReady(schema, report));
        Assert.Throws<InvalidOperationException>(() => MappingResolutionRules.RequireDdlDecisions(schema, report));
    }

    [Fact]
    public void JsonDeserialization_IgnoresUnknownField_AndPreservesNullVersusZeroPrecisionAndScale()
    {
        var schema = MappingDecisionResolutionFixtures.Schema(
            new ColumnSchema("NULL_PRECISION", CanonicalType.Decimal, "NUMBER", true, null, 0),
            new ColumnSchema("ZERO_PRECISION", CanonicalType.Decimal, "NUMBER", true, 0, 0),
            new ColumnSchema("NULL_SCALE", CanonicalType.Decimal, "NUMBER", true, 10, null));
        var report = s_resolver.Resolve(schema,
        [
            new MappingOverride { SourceColumn = "NULL_PRECISION", TargetType = "DECIMAL(18,0)", Confirmed = true },
            new MappingOverride { SourceColumn = "ZERO_PRECISION", TargetType = "DECIMAL(18,0)", Confirmed = true },
            new MappingOverride { SourceColumn = "NULL_SCALE", TargetType = "DECIMAL(10,0)", Confirmed = true }
        ], default);
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));

        var json = JsonSerializer.Serialize(report);
        var withUnknownField = json.Insert(1, "\"unknownField\":{\"nested\":true},\"anotherUnknown\":7,");

        using (var document = JsonDocument.Parse(withUnknownField))
        {
            Assert.True(document.RootElement.TryGetProperty("unknownField", out _));
        }

        var roundTripped = JsonSerializer.Deserialize<MappingResolutionReport>(withUnknownField);

        Assert.NotNull(roundTripped);
        Assert.Equal(report.SchemaFingerprint, roundTripped!.SchemaFingerprint);
        Assert.Equal(report.Columns.Count, roundTripped.Columns.Count);
        for (var index = 0; index < report.Columns.Count; index++)
        {
            Assert.Equal(report.Columns[index], roundTripped.Columns[index]);
        }

        var nullPrecision = roundTripped.Columns.Single(c => c.Column.Name == "NULL_PRECISION");
        Assert.Null(nullPrecision.Column.Precision);
        Assert.Equal(0, nullPrecision.Column.Scale);
        Assert.Null(nullPrecision.Decision!.Precision);
        Assert.Equal(0, nullPrecision.Decision!.Scale);

        var zeroPrecision = roundTripped.Columns.Single(c => c.Column.Name == "ZERO_PRECISION");
        Assert.Equal(0, zeroPrecision.Column.Precision);
        Assert.Equal(0, zeroPrecision.Decision!.Precision);

        var nullScale = roundTripped.Columns.Single(c => c.Column.Name == "NULL_SCALE");
        Assert.Equal(10, nullScale.Column.Precision);
        Assert.Null(nullScale.Column.Scale);
        Assert.Equal(10, nullScale.Decision!.Precision);
        Assert.Null(nullScale.Decision!.Scale);

        Assert.True(MappingResolutionRules.IsDdlReady(schema, roundTripped));
        Assert.Equal(
            MappingResolutionRules.RequireDdlDecisions(schema, report).Select(d => d.TargetType),
            MappingResolutionRules.RequireDdlDecisions(schema, roundTripped).Select(d => d.TargetType));
    }

    // ----- R4: Decision source metadata, null-versus-zero and confirmed-lossy boundaries -----

    [Theory]
    [InlineData("precision_only")]
    [InlineData("scale_only")]
    [InlineData("precision_and_scale")]
    public void DecisionPrecisionOrScaleMismatch_IsRejectedByBothGates(string field)
    {
        var column = MappingDecisionResolutionFixtures.Number("ORDER_ID", 15, 0);
        var schema = MappingDecisionResolutionFixtures.Schema(column);
        var report = s_resolver.Resolve(schema, null, default);
        var row = Assert.Single(report.Columns);
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        var decision = row.Decision!;

        var tampered = field switch
        {
            "precision_only" => row with { Decision = decision with { Precision = 9 } },
            "scale_only" => row with { Decision = decision with { Scale = 4 } },
            "precision_and_scale" => row with { Decision = decision with { Precision = 9, Scale = 4 } },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };

        // The report column itself still says NUMBER(15,0); only the decision's source metadata moved.
        Assert.Equal(15, row.Column.Precision);
        Assert.Equal(0, row.Column.Scale);
        AssertRejectedByBothGates(schema, report with { Columns = [tampered] });
    }

    [Theory]
    [InlineData(null, 0, 0, 0)]
    [InlineData(0, 0, null, 0)]
    [InlineData(15, null, 15, 0)]
    [InlineData(15, 0, 15, null)]
    [InlineData(null, null, 0, 0)]
    public void NullVersusZeroDecisionMetadata_IsRejectedByBothGates(
        int? sourcePrecision, int? sourceScale, int? decisionPrecision, int? decisionScale)
    {
        var column = MappingDecisionResolutionFixtures.Number("COL", sourcePrecision, sourceScale);
        var schema = MappingDecisionResolutionFixtures.Schema(column);
        var report = s_resolver.Resolve(schema,
            [new MappingOverride { SourceColumn = "COL", TargetType = "DECIMAL(18,0)", Confirmed = true }],
            default);
        var row = Assert.Single(report.Columns);
        var decision = row.Decision!;
        Assert.Equal<MappingResolutionStatus?>(MappingResolutionStatus.Decided, row.Status);
        Assert.Equal(sourcePrecision, row.Column.Precision);
        Assert.Equal(sourceScale, row.Column.Scale);
        Assert.Equal(sourcePrecision, decision.Precision);
        Assert.Equal(sourceScale, decision.Scale);
        Assert.True(MappingResolutionRules.IsDdlReady(report));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));

        var tampered = row with
        {
            Decision = decision with { Precision = decisionPrecision, Scale = decisionScale }
        };

        AssertRejectedByBothGates(schema, report with { Columns = [tampered] });
    }

    [Theory]
    [InlineData(null, 20, true)]
    [InlineData(null, null, true)]
    [InlineData(0, 0, true)]
    [InlineData(10, -2, false)]
    public void NullableSourceMetadata_IsAcceptedByBothGates_AfterConfirmedOverrideOrNormalResolution(
        int? precision, int? scale, bool useConfirmedOverride)
    {
        var column = MappingDecisionResolutionFixtures.Number("COL", precision, scale);
        var schema = MappingDecisionResolutionFixtures.Schema(column);
        var report = useConfirmedOverride
            ? s_resolver.Resolve(schema,
                [new MappingOverride { SourceColumn = "COL", TargetType = "DECIMAL(18,4)", Confirmed = true }],
                default)
            : s_resolver.Resolve(schema, null, default);
        var row = Assert.Single(report.Columns);

        Assert.Equal<MappingResolutionStatus?>(MappingResolutionStatus.Decided, row.Status);
        Assert.Equal(column, row.Column);
        Assert.Equal(precision, row.Column.Precision);
        Assert.Equal(scale, row.Column.Scale);
        Assert.Equal(precision, row.Decision!.Precision);
        Assert.Equal(scale, row.Decision!.Scale);
        Assert.True(MappingResolutionRules.IsDdlReady(report));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        Assert.Equal(row.Decision, Assert.Single(MappingResolutionRules.RequireDdlDecisions(report)));
        Assert.Equal(row.Decision, Assert.Single(MappingResolutionRules.RequireDdlDecisions(schema, report)));
    }

    [Theory]
    [InlineData(null, 20)]
    [InlineData(15, 0)]
    public void TargetOverridePrecisionScale_DoesNotRewriteSourceMetadata(int? sourcePrecision, int? sourceScale)
    {
        var column = MappingDecisionResolutionFixtures.Number("LEAK_RATE", sourcePrecision, sourceScale);
        var schema = MappingDecisionResolutionFixtures.Schema(column);
        var report = s_resolver.Resolve(schema,
        [
            new MappingOverride
            {
                SourceColumn = "LEAK_RATE",
                TargetType = "DECIMAL(18,4)",
                Precision = 18,
                Scale = 4,
                Confirmed = true
            }
        ], default);
        var row = Assert.Single(report.Columns);
        var decision = row.Decision!;

        Assert.Equal<MappingResolutionStatus?>(MappingResolutionStatus.Decided, row.Status);
        Assert.Null(row.Candidate);
        Assert.Equal(column, row.Column);
        Assert.Equal(sourcePrecision, row.Column.Precision);
        Assert.Equal(sourceScale, row.Column.Scale);
        Assert.Equal(sourcePrecision, decision.Precision);
        Assert.Equal(sourceScale, decision.Scale);
        Assert.Equal("DECIMAL(18,4)", decision.TargetType);
        Assert.Equal(MappingRuleSource.ExplicitConfig, decision.RuleSource);
        Assert.False(decision.IsLossy);
        Assert.Null(decision.ConfirmationReason);

        Assert.True(MappingResolutionRules.IsDdlReady(report));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        Assert.Equal(decision, Assert.Single(MappingResolutionRules.RequireDdlDecisions(report)));
        Assert.Equal(decision, Assert.Single(MappingResolutionRules.RequireDdlDecisions(schema, report)));

        // Writing the override's target metadata (18,4) into the decision's source metadata is rejected.
        var forged = report with
        {
            Columns = [row with { Decision = decision with { Precision = 18, Scale = 4 } }]
        };
        AssertRejectedByBothGates(schema, forged);
    }

    [Theory]
    [InlineData(null, 20)]
    [InlineData(null, 0)]
    [InlineData(15, 0)]
    public void UnconfirmedOverride_StaysNeedsConfirmation_AndCandidateKeepsSourceMetadata(
        int? sourcePrecision, int? sourceScale)
    {
        var column = MappingDecisionResolutionFixtures.Number("LEAK_RATE", sourcePrecision, sourceScale);
        var schema = MappingDecisionResolutionFixtures.Schema(column);
        var report = s_resolver.Resolve(schema,
        [
            new MappingOverride
            {
                SourceColumn = "LEAK_RATE",
                TargetType = "DECIMAL(18,4)",
                Precision = 18,
                Scale = 4,
                Confirmed = false,
                Reason = "operator_confirmed_truncation"
            }
        ], default);
        var row = Assert.Single(report.Columns);

        Assert.Equal<MappingResolutionStatus?>(MappingResolutionStatus.NeedsConfirmation, row.Status);
        Assert.Null(row.Decision);
        Assert.NotNull(row.Candidate);
        Assert.Equal("DECIMAL(18,4)", row.Candidate!.TargetType);
        Assert.Equal(sourcePrecision, row.Candidate.Precision);
        Assert.Equal(sourceScale, row.Candidate.Scale);
        Assert.Equal(sourcePrecision, row.Column.Precision);
        Assert.Equal(sourceScale, row.Column.Scale);
        AssertRejectedByBothGates(schema, report);
    }

    [Theory]
    [InlineData(MappingRuleSource.NativeMetadata, null)]
    [InlineData(MappingRuleSource.ExplicitConfig, null)]
    [InlineData(MappingRuleSource.ExplicitConfig, "operator_confirmed_truncation")]
    [InlineData(MappingRuleSource.Confirmed, null)]
    [InlineData(MappingRuleSource.Confirmed, "")]
    [InlineData(MappingRuleSource.Confirmed, "   ")]
    public void LossyDecision_WithoutValidConfirmation_IsRejectedByBothGates(
        MappingRuleSource ruleSource, string? confirmationReason)
    {
        var column = MappingDecisionResolutionFixtures.Number("ORDER_ID", 15, 0);
        var schema = MappingDecisionResolutionFixtures.Schema(column);
        var report = s_resolver.Resolve(schema, null, default);
        var row = Assert.Single(report.Columns);
        var decision = row.Decision!;
        Assert.False(decision.IsLossy);
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));

        var lossy = row with
        {
            Decision = decision with
            {
                IsLossy = true,
                RuleSource = ruleSource,
                ConfirmationReason = confirmationReason
            }
        };

        AssertRejectedByBothGates(schema, report with { Columns = [lossy] });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ConfirmedRuleSource_WithoutNonBlankConfirmationReason_IsRejectedByBothGates(string? confirmationReason)
    {
        var schema = OrdersSchema();
        var report = ResolvedOrders();
        var row = report.Columns[0];
        var decision = row.Decision!;

        var tampered = report with
        {
            Columns =
            [
                row with
                {
                    Decision = decision with
                    {
                        RuleSource = MappingRuleSource.Confirmed,
                        ConfirmationReason = confirmationReason
                    }
                },
                report.Columns[1]
            ]
        };

        AssertRejectedByBothGates(schema, tampered);
    }

    [Theory]
    [InlineData(MappingRuleSource.NativeMetadata, "")]
    [InlineData(MappingRuleSource.NativeMetadata, "   ")]
    [InlineData(MappingRuleSource.NativeMetadata, "operator_confirmed_truncation")]
    [InlineData(MappingRuleSource.ExplicitConfig, "")]
    [InlineData(MappingRuleSource.ExplicitConfig, "   ")]
    [InlineData(MappingRuleSource.ExplicitConfig, "operator_confirmed_truncation")]
    public void NonConfirmedRuleSource_CarryingConfirmationReason_IsRejectedByBothGates(
        MappingRuleSource ruleSource, string confirmationReason)
    {
        var schema = OrdersSchema();
        var report = ResolvedOrders();
        var row = report.Columns[0];
        var decision = row.Decision!;

        var tampered = report with
        {
            Columns =
            [
                row with
                {
                    Decision = decision with { RuleSource = ruleSource, ConfirmationReason = confirmationReason }
                },
                report.Columns[1]
            ]
        };

        AssertRejectedByBothGates(schema, tampered);
    }

    [Fact]
    public void ConfirmedLossyDecision_IsAcceptedByBothGates_AndReturnedByRequireDdlDecisions()
    {
        var column = MappingDecisionResolutionFixtures.Number("LEAK_RATE", null, 20);
        var schema = MappingDecisionResolutionFixtures.Schema(column);
        var report = StubMappingDecisionResolver.ConfirmedLossyDemo().Resolve(schema,
        [
            new MappingOverride
            {
                SourceColumn = "LEAK_RATE",
                TargetType = "DECIMAL(38,20)",
                Confirmed = true,
                Reason = "operator_confirmed_truncation"
            }
        ], default);
        var row = Assert.Single(report.Columns);
        var decision = row.Decision!;

        Assert.Equal<MappingResolutionStatus?>(MappingResolutionStatus.Decided, row.Status);
        Assert.Null(row.Candidate);
        Assert.True(decision.IsLossy);
        Assert.Equal(MappingRuleSource.Confirmed, decision.RuleSource);
        Assert.Equal("operator_confirmed_truncation", decision.ConfirmationReason);
        Assert.Equal("DECIMAL(38,20)", decision.TargetType);
        Assert.Null(decision.Precision);
        Assert.Equal(20, decision.Scale);
        Assert.True(MappingResolutionRules.IsDdlReady(report));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        Assert.Equal(decision, Assert.Single(MappingResolutionRules.RequireDdlDecisions(report)));
        Assert.Equal(decision, Assert.Single(MappingResolutionRules.RequireDdlDecisions(schema, report)));
    }

    [Fact]
    public void NonLossyNativeMapping_IsAcceptedByBothGates()
    {
        var schema = OrdersSchema();
        var report = ResolvedOrders();
        var decisions = MappingResolutionRules.RequireDdlDecisions(schema, report);

        Assert.Equal(2, decisions.Count);
        Assert.All(decisions, decision => Assert.False(decision.IsLossy));
        Assert.All(decisions, decision => Assert.Equal(MappingRuleSource.NativeMetadata, decision.RuleSource));
        Assert.All(decisions, decision => Assert.Null(decision.ConfirmationReason));
        Assert.True(MappingResolutionRules.IsDdlReady(report));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        Assert.Equal(decisions, MappingResolutionRules.RequireDdlDecisions(report));
    }

    [Fact]
    public void DemoConfirmedOverride_RemainsNonLossyExplicitConfig_WithoutConfirmationReason()
    {
        var column = MappingDecisionResolutionFixtures.Number("LEAK_RATE", null, 20);
        var schema = MappingDecisionResolutionFixtures.Schema(column);
        var report = s_resolver.Resolve(schema,
            [new MappingOverride { SourceColumn = "LEAK_RATE", TargetType = "DECIMAL(38,20)", Confirmed = true }],
            default);
        var row = Assert.Single(report.Columns);
        var decision = row.Decision!;

        Assert.Equal(MappingRuleSource.ExplicitConfig, decision.RuleSource);
        Assert.False(decision.IsLossy);
        Assert.Null(decision.ConfirmationReason);
        Assert.Equal(column.Precision, decision.Precision);
        Assert.Equal(column.Scale, decision.Scale);
        Assert.True(MappingResolutionRules.IsDdlReady(report));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
    }

    [Theory]
    [InlineData("valid_null_precision")]
    [InlineData("valid_zero_precision")]
    [InlineData("invalid_precision_null_to_zero")]
    [InlineData("invalid_precision_zero_to_null")]
    [InlineData("invalid_scale_null_to_zero")]
    [InlineData("invalid_scale_zero_to_null")]
    [InlineData("invalid_lossy_native_metadata")]
    [InlineData("invalid_confirmed_lossy_without_reason")]
    [InlineData("valid_confirmed_lossy")]
    public void JsonRoundTrip_PreservesNullableMetadataAndLossyGateOutcome(string scenario)
    {
        var (schema, report, expectedReady) = BuildJsonRoundTripCase(scenario);

        Assert.Equal(expectedReady, MappingResolutionRules.IsDdlReady(report));
        Assert.Equal(expectedReady, MappingResolutionRules.IsDdlReady(schema, report));

        var roundTripped = RoundTripReport(report);
        Assert.Equal(report.Columns.Count, roundTripped.Columns.Count);
        for (var index = 0; index < report.Columns.Count; index++)
        {
            Assert.Equal(report.Columns[index], roundTripped.Columns[index]);
        }

        Assert.Equal(expectedReady, MappingResolutionRules.IsDdlReady(roundTripped));
        Assert.Equal(expectedReady, MappingResolutionRules.IsDdlReady(schema, roundTripped));
        if (expectedReady)
        {
            var expectedDecisions = MappingResolutionRules.RequireDdlDecisions(schema, report);
            Assert.Equal(expectedDecisions, MappingResolutionRules.RequireDdlDecisions(roundTripped));
            Assert.Equal(expectedDecisions, MappingResolutionRules.RequireDdlDecisions(schema, roundTripped));
        }
        else
        {
            var singleError = Assert.Throws<InvalidOperationException>(
                () => MappingResolutionRules.RequireDdlDecisions(roundTripped));
            Assert.Contains(MappingResolutionCodes.NotDecided, singleError.Message);
            var schemaError = Assert.Throws<InvalidOperationException>(
                () => MappingResolutionRules.RequireDdlDecisions(schema, roundTripped));
            Assert.Contains(MappingResolutionCodes.NotDecided, schemaError.Message);
        }

        var originalDecision = report.Columns[0].Decision!;
        var parsedDecision = roundTripped.Columns[0].Decision!;
        Assert.Equal(originalDecision.Precision is null, parsedDecision.Precision is null);
        Assert.Equal(originalDecision.Scale is null, parsedDecision.Scale is null);
        Assert.Equal(originalDecision.Precision, parsedDecision.Precision);
        Assert.Equal(originalDecision.Scale, parsedDecision.Scale);
        Assert.Equal(originalDecision.IsLossy, parsedDecision.IsLossy);
    }

    private static TableSchema OrdersSchema() => MappingDecisionResolutionFixtures.Schema(
        MappingDecisionResolutionFixtures.Number("ORDER_ID", 15, 0),
        MappingDecisionResolutionFixtures.Number("LINE_NO", 15, 0));

    private static MappingResolutionReport ResolvedOrders() =>
        s_resolver.Resolve(OrdersSchema(), null, default);

    private static MappingResolutionReport RoundTripReport(MappingResolutionReport report)
    {
        var json = JsonSerializer.Serialize(report);
        var roundTripped = JsonSerializer.Deserialize<MappingResolutionReport>(json);
        Assert.NotNull(roundTripped);
        return roundTripped!;
    }

    private static MappingResolutionReport TamperSingleDecision(MappingResolutionReport report,
        Func<MappingDecision, MappingDecision> tamper) => report with
    {
        Columns = [report.Columns[0] with { Decision = tamper(report.Columns[0].Decision!) }]
    };

    private static (TableSchema Schema, MappingResolutionReport Report, bool ExpectedReady) BuildJsonRoundTripCase(
        string scenario)
    {
        static (TableSchema Schema, MappingResolutionReport Report) Confirmed(
            int? precision, int? scale, string targetType)
        {
            var column = MappingDecisionResolutionFixtures.Number("COL", precision, scale);
            var schema = MappingDecisionResolutionFixtures.Schema(column);
            var report = s_resolver.Resolve(schema,
                [new MappingOverride { SourceColumn = "COL", TargetType = targetType, Confirmed = true }], default);
            return (schema, report);
        }

        static (TableSchema Schema, MappingResolutionReport Report) Plain(int? precision, int? scale)
        {
            var column = MappingDecisionResolutionFixtures.Number("COL", precision, scale);
            var schema = MappingDecisionResolutionFixtures.Schema(column);
            return (schema, s_resolver.Resolve(schema, null, default));
        }

        static (TableSchema Schema, MappingResolutionReport Report) LossyConfirmed(bool withReason)
        {
            var column = MappingDecisionResolutionFixtures.Number("COL", 15, 0);
            var schema = MappingDecisionResolutionFixtures.Schema(column);
            var report = StubMappingDecisionResolver.ConfirmedLossyDemo().Resolve(schema,
            [
                new MappingOverride
                {
                    SourceColumn = "COL",
                    TargetType = "DECIMAL(18,4)",
                    Confirmed = true,
                    Reason = withReason ? "operator_confirmed_truncation" : null
                }
            ], default);
            return (schema, report);
        }

        switch (scenario)
        {
            case "valid_null_precision":
            {
                var (schema, report) = Confirmed(null, 20, "DECIMAL(38,20)");
                return (schema, report, true);
            }
            case "valid_zero_precision":
            {
                var (schema, report) = Confirmed(0, 0, "DECIMAL(18,0)");
                return (schema, report, true);
            }
            case "invalid_precision_null_to_zero":
            {
                var (schema, report) = Confirmed(null, 20, "DECIMAL(38,20)");
                return (schema, TamperSingleDecision(report, decision => decision with { Precision = 0 }), false);
            }
            case "invalid_precision_zero_to_null":
            {
                var (schema, report) = Confirmed(0, 0, "DECIMAL(18,0)");
                return (schema, TamperSingleDecision(report, decision => decision with { Precision = null }), false);
            }
            case "invalid_scale_null_to_zero":
            {
                var (schema, report) = Confirmed(15, null, "DECIMAL(18,0)");
                return (schema, TamperSingleDecision(report, decision => decision with { Scale = 0 }), false);
            }
            case "invalid_scale_zero_to_null":
            {
                var (schema, report) = Plain(15, 0);
                return (schema, TamperSingleDecision(report, decision => decision with { Scale = null }), false);
            }
            case "invalid_lossy_native_metadata":
            {
                var (schema, report) = Plain(15, 0);
                return (schema, TamperSingleDecision(report, decision => decision with { IsLossy = true }), false);
            }
            case "invalid_confirmed_lossy_without_reason":
            {
                var (schema, report) = LossyConfirmed(withReason: false);
                return (schema, report, false);
            }
            case "valid_confirmed_lossy":
            {
                var (schema, report) = LossyConfirmed(withReason: true);
                return (schema, report, true);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }
    }

    private static void AssertRejectedBySchemaGate(TableSchema originalSchema, MappingResolutionReport report,
        string? detailCode = null)
    {
        Assert.False(MappingResolutionRules.IsDdlReady(originalSchema, report));
        var error = Assert.Throws<InvalidOperationException>(
            () => MappingResolutionRules.RequireDdlDecisions(originalSchema, report));
        Assert.Contains(MappingResolutionCodes.NotDecided, error.Message);
        if (detailCode is not null)
        {
            Assert.Contains(detailCode, error.Message);
        }
    }

    private static void AssertRejectedByBothGates(TableSchema originalSchema, MappingResolutionReport report,
        string? detailCode = null)
    {
        Assert.False(MappingResolutionRules.IsDdlReady(report));
        var singleError = Assert.Throws<InvalidOperationException>(
            () => MappingResolutionRules.RequireDdlDecisions(report));
        Assert.Contains(MappingResolutionCodes.NotDecided, singleError.Message);
        if (detailCode is not null)
        {
            Assert.Contains(detailCode, singleError.Message);
        }

        AssertRejectedBySchemaGate(originalSchema, report, detailCode);
    }
}
