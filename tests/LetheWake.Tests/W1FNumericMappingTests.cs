using LetheWake.Contracts;
using LetheWake.Core.Mapping;
using LetheWake.Core.Translation;
using Xunit;

namespace LetheWake.Tests;

/// <summary>W1-F: real E→F numeric mapping policy (precision/scale matrix, confirmation, metadata red line).</summary>
public sealed class W1FNumericMappingTests
{
    private static ColumnSchema Number(string name, int? precision, int? scale) =>
        new(name, CanonicalType.Decimal, "NUMBER", true, precision, scale);

    private static TableSchema Schema(params ColumnSchema[] columns) =>
        new("MES", "ORDERS", columns, SchemaFingerprint.Compute("MES", "ORDERS", columns));

    private static MappingResolutionReport Resolve(TableSchema schema, params MappingOverride[] overrides) =>
        NumericMappingDecisionResolver.Default.Resolve(schema, overrides.Length == 0 ? null : overrides, default);

    [Fact]
    public void Number15_0_IsDecidedBigInt_FromNativeMetadata()
    {
        var column = Number("ORDER_ID", 15, 0);
        var schema = Schema(column);

        var report = Resolve(schema);
        var row = Assert.Single(report.Columns);

        Assert.Equal(MappingResolutionStatus.Decided, row.Status);
        Assert.Null(row.Candidate);
        Assert.Null(row.BlockerCode);
        var decision = Assert.IsType<MappingDecision>(row.Decision);
        Assert.Equal("BIGINT", decision.TargetType);
        Assert.Equal(MappingRuleSource.NativeMetadata, decision.RuleSource);
        Assert.False(decision.IsLossy);
        Assert.Null(decision.ConfirmationReason);
        Assert.Equal("ORDER_ID", decision.SourceColumn);
        Assert.Equal("NUMBER", decision.NativeType);
        Assert.Equal(15, decision.Precision);
        Assert.Equal(0, decision.Scale);
        Assert.Equal(CanonicalType.Int64, decision.TargetCanonicalType);
        Assert.False(string.IsNullOrWhiteSpace(decision.Fingerprint));
        Assert.Same(column, row.Column);
        Assert.Equal(schema.Fingerprint, report.SchemaFingerprint);

        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        Assert.True(MappingResolutionRules.IsDdlReady(report));
        Assert.Equal(decision, Assert.Single(MappingResolutionRules.RequireDdlDecisions(schema, report)));
    }

    [Theory]
    [InlineData(1, "INT")]
    [InlineData(3, "INT")]
    [InlineData(9, "INT")]
    [InlineData(10, "BIGINT")]
    [InlineData(18, "BIGINT")]
    [InlineData(19, "DECIMAL(19, 0)")]
    [InlineData(38, "DECIMAL(38, 0)")]
    public void NumberPrecisionThresholds_MapToIntBigintOrDecimal(int precision, string expected)
    {
        var schema = Schema(Number("N", precision, 0));
        var row = Assert.Single(Resolve(schema).Columns);
        Assert.Equal(MappingResolutionStatus.Decided, row.Status);
        Assert.Equal(expected, row.Decision!.TargetType);
        Assert.False(row.Decision.IsLossy);
        Assert.Equal(precision, row.Decision.Precision);
        Assert.Equal(0, row.Decision.Scale);
    }

    [Theory]
    [InlineData(null, 0, "DECIMAL(38, 0)")]
    [InlineData(null, 20, "DECIMAL(38, 20)")]
    [InlineData(null, 38, "DECIMAL(38, 38)")]
    [InlineData(null, null, "STRING")]
    public void UnprovenPrecision_IsNeedsConfirmation_WithCandidate_AndNeverReachesDdl(int? precision, int? scale,
        string expectedCandidate)
    {
        var schema = Schema(Number("LEAK_RATE", precision, scale));
        var report = Resolve(schema);
        var row = Assert.Single(report.Columns);

        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, row.Status);
        Assert.Null(row.Decision);
        var candidate = Assert.IsType<MappingCandidate>(row.Candidate);
        Assert.Equal(expectedCandidate, candidate.TargetType);
        Assert.True(candidate.IsLossy);
        Assert.False(string.IsNullOrWhiteSpace(candidate.ConfirmationReason));
        Assert.False(string.IsNullOrWhiteSpace(candidate.Fingerprint));
        Assert.Equal(precision, row.Column.Precision);
        Assert.Equal(scale, row.Column.Scale);
        Assert.Equal(precision, candidate.Precision);
        Assert.Equal(scale, candidate.Scale);

        Assert.False(MappingResolutionRules.IsDdlReady(schema, report));
        Assert.False(MappingResolutionRules.IsDdlReady(report));
        var single = Assert.Throws<InvalidOperationException>(() => MappingResolutionRules.RequireDdlDecisions(report));
        var schemaGate = Assert.Throws<InvalidOperationException>(() => MappingResolutionRules.RequireDdlDecisions(schema, report));
        Assert.StartsWith(MappingResolutionCodes.NotDecided, single.Message);
        Assert.StartsWith(MappingResolutionCodes.NotDecided, schemaGate.Message);
        Assert.Contains("LEAK_RATE", schemaGate.Message);
    }

    [Fact]
    public void UnconstrainedNumber_DoesNotGuessDecimalOrDouble()
    {
        var schema = Schema(Number("ANYTHING", null, null));
        var row = Assert.Single(Resolve(schema).Columns);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, row.Status);
        Assert.Null(row.Decision);
        Assert.NotNull(row.Candidate);
        Assert.Equal("STRING", row.Candidate!.TargetType);
        Assert.NotEqual("DOUBLE", row.Candidate.TargetType);
        Assert.True(row.Candidate.IsLossy);
        Assert.False(MappingResolutionRules.IsDdlReady(schema, Resolve(schema)));
    }

    [Fact]
    public void NegativeScale_DerivesEffectiveIntegerDigits()
    {
        var column = Number("AMOUNT", 10, -2);
        var report = Resolve(Schema(column));
        var row = Assert.Single(report.Columns);
        Assert.Equal(MappingResolutionStatus.Decided, row.Status);
        var decision = row.Decision!;
        Assert.Equal("DECIMAL(12, 0)", decision.TargetType);
        Assert.False(decision.IsLossy);
        Assert.Equal(10, decision.Precision);
        Assert.Equal(-2, decision.Scale);
        Assert.Equal(CanonicalType.Decimal, decision.TargetCanonicalType);
        Assert.True(MappingResolutionRules.IsDdlReady(Schema(column), report));
    }

    [Fact]
    public void NegativeScale_Exceeding38Digits_IsNotSilentlyClamped()
    {
        var schema = Schema(Number("HUGE", 38, -1));
        var report = Resolve(schema);
        var row = Assert.Single(report.Columns);
        Assert.Contains(row.Status,
            new MappingResolutionStatus?[] { MappingResolutionStatus.NeedsConfirmation, MappingResolutionStatus.Blocked });
        Assert.Null(row.Decision);
        Assert.False(MappingResolutionRules.IsDdlReady(schema, report));
        if (row.Status == MappingResolutionStatus.NeedsConfirmation)
        {
            Assert.Equal("STRING", row.Candidate!.TargetType);
            Assert.False(string.IsNullOrWhiteSpace(row.Candidate.ConfirmationReason));
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(row.BlockerCode));
        }
    }

    [Theory]
    [InlineData(5, 8, "DECIMAL(8, 8)")]
    [InlineData(3, 5, "DECIMAL(5, 5)")]
    [InlineData(1, 2, "DECIMAL(2, 2)")]
    [InlineData(5, 5, "DECIMAL(5, 5)")]
    public void ScaleGreaterThanPrecision_NeedsOnlyTheFullFractionDigitCount(int precision, int scale,
        string expected)
    {
        var column = Number("RATE", precision, scale);
        var row = Assert.Single(Resolve(Schema(column)).Columns);
        Assert.Equal(MappingResolutionStatus.Decided, row.Status);
        Assert.Equal(expected, row.Decision!.TargetType);
        Assert.False(row.Decision.IsLossy);
        Assert.Equal(precision, row.Decision.Precision);
        Assert.Equal(scale, row.Decision.Scale);
    }

    [Theory]
    [InlineData(38, 0)]
    [InlineData(38, 20)]
    [InlineData(38, 38)]
    [InlineData(20, 0)]
    public void PrecisionUpToAndIncluding38_IsAllowed(int precision, int scale)
    {
        var schema = Schema(Number("N", precision, scale));
        var row = Assert.Single(Resolve(schema).Columns);
        Assert.Equal(MappingResolutionStatus.Decided, row.Status);
        Assert.True(MappingResolutionRules.IsDdlReady(schema, Resolve(schema)));
    }

    [Theory]
    [InlineData(39, 0)]
    [InlineData(39, 20)]
    [InlineData(50, 2)]
    [InlineData(0, 0)]
    public void PrecisionAbove38_IsBlocked(int precision, int scale)
    {
        var schema = Schema(Number("N", precision, scale));
        var row = Assert.Single(Resolve(schema).Columns);
        Assert.Equal(MappingResolutionStatus.Blocked, row.Status);
        Assert.Null(row.Decision);
        Assert.Null(row.Candidate);
        Assert.Equal(NumericMappingCodes.PrecisionExceedsLimit, row.BlockerCode);
        Assert.False(MappingResolutionRules.IsDdlReady(schema, Resolve(schema)));
    }

    [Fact]
    public void ScaleAbove38_NeedsConfirmation_WithStringCandidate()
    {
        var schema = Schema(Number("N", 38, 39));
        var row = Assert.Single(Resolve(schema).Columns);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, row.Status);
        Assert.Equal("STRING", row.Candidate!.TargetType);
        Assert.Equal(NumericMappingCodes.ScaleExceedsLimit, row.Candidate.ConfirmationReason);
    }

    [Fact]
    public void UnknownNativeType_IsBlocked_AndAllColumnsAreReturnedInOrder()
    {
        var columns = new[]
        {
            new ColumnSchema("GEO", CanonicalType.String, "SDO_GEOMETRY", true),
            Number("ID", 15, 0),
            Number("LEAK_RATE", null, 20),
            Number("AMOUNT", 10, -2)
        };
        var schema = Schema(columns);
        var report = Resolve(schema);

        Assert.Equal(columns.Length, report.Columns.Count);
        for (var i = 0; i < columns.Length; i++)
        {
            Assert.Same(columns[i], report.Columns[i].Column);
        }

        Assert.Equal(MappingResolutionStatus.Blocked, report.Columns[0].Status);
        Assert.Equal(MappingResolutionCodes.UnsupportedNativeType, report.Columns[0].BlockerCode);
        Assert.Equal(MappingResolutionStatus.Decided, report.Columns[1].Status);
        Assert.Equal("BIGINT", report.Columns[1].Decision!.TargetType);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, report.Columns[2].Status);
        Assert.Equal(MappingResolutionStatus.Decided, report.Columns[3].Status);
        Assert.Equal("DECIMAL(12, 0)", report.Columns[3].Decision!.TargetType);
    }

    [Fact]
    public void F5_AllThreeAnomalousColumns_AreListedTogether_InSchemaOrder()
    {
        var columns = new[]
        {
            Number("ORDER_ID", 15, 0),
            Number("LINE_NO", 3, 0),
            Number("UNIT_PRICE", 12, 4),
            Number("AMOUNT", 18, 2),
            Number("TAX_RATE", 5, 8),
            Number("QTY", 10, -2),
            Number("LEAK_RATE", null, 20),
            Number("CONFIRM_TRANS_RRN", null, null),
            Number("INV_CLEAN_VERSION", null, null)
        };
        var schema = Schema(columns);
        var report = Resolve(schema);

        Assert.Equal(9, report.Columns.Count);
        Assert.Equal(schema.Fingerprint, report.SchemaFingerprint);
        for (var i = 0; i < columns.Length; i++)
        {
            Assert.Equal(columns[i], report.Columns[i].Column);
            Assert.Same(columns[i], report.Columns[i].Column);
        }

        Assert.All(report.Columns.Take(6), row => Assert.Equal(MappingResolutionStatus.Decided, row.Status));
        Assert.Equal(new[] { 6, 7, 8 },
            report.Columns.Select((row, index) => (row, index))
                .Where(pair => pair.row.Status == MappingResolutionStatus.NeedsConfirmation)
                .Select(pair => pair.index).ToArray());
        Assert.Equal("DECIMAL(38, 20)", report.Columns[6].Candidate!.TargetType);
        Assert.Equal("STRING", report.Columns[7].Candidate!.TargetType);
        Assert.Equal("STRING", report.Columns[8].Candidate!.TargetType);
        Assert.All(report.Columns.Skip(6), row => Assert.Null(row.Decision));
        Assert.All(report.Columns.Skip(6), row => Assert.NotNull(row.Candidate));
        Assert.False(MappingResolutionRules.IsDdlReady(schema, report));
    }

    [Fact]
    public void F5_ConfirmedOverrides_MakeAllNineColumnsDdlReady_WithoutRewritingSourceMetadata()
    {
        var columns = new[]
        {
            Number("ORDER_ID", 15, 0),
            Number("LINE_NO", 3, 0),
            Number("UNIT_PRICE", 12, 4),
            Number("AMOUNT", 18, 2),
            Number("TAX_RATE", 5, 8),
            Number("QTY", 10, -2),
            Number("LEAK_RATE", null, 20),
            Number("CONFIRM_TRANS_RRN", null, null),
            Number("INV_CLEAN_VERSION", null, null)
        };
        var schema = Schema(columns);
        var overrides = new[]
        {
            new MappingOverride { SourceColumn = "LEAK_RATE", TargetType = "DECIMAL(38, 20)", Confirmed = true, Reason = "operator reviewed value range" },
            new MappingOverride { SourceColumn = "CONFIRM_TRANS_RRN", TargetType = "STRING", Confirmed = true, Reason = "exact decimal text plan" },
            new MappingOverride { SourceColumn = "INV_CLEAN_VERSION", TargetType = "DECIMAL(38, 0)", Confirmed = true, Reason = "operator reviewed value range" }
        };

        var report = Resolve(schema, overrides);
        Assert.Equal(9, report.Columns.Count);
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        var decisions = MappingResolutionRules.RequireDdlDecisions(schema, report);
        Assert.Equal(9, decisions.Count);

        var leak = report.Columns[6].Decision!;
        Assert.Equal("DECIMAL(38, 20)", leak.TargetType);
        Assert.Equal(MappingRuleSource.Confirmed, leak.RuleSource);
        Assert.True(leak.IsLossy);
        Assert.Equal("operator reviewed value range", leak.ConfirmationReason);
        Assert.Null(leak.Precision);
        Assert.Equal(20, leak.Scale);
        Assert.Equal(columns[6].Precision, leak.Precision);
        Assert.Equal(columns[6].Scale, leak.Scale);

        var text = report.Columns[7].Decision!;
        Assert.Equal("STRING", text.TargetType);
        Assert.Equal(MappingRuleSource.Confirmed, text.RuleSource);
        Assert.True(text.IsLossy);
        Assert.Null(text.Precision);
        Assert.Null(text.Scale);

        // Every decision still carries the raw source metadata (null stays null, never 0).
        for (var i = 0; i < columns.Length; i++)
        {
            var decision = report.Columns[i].Decision!;
            Assert.Equal(columns[i].Precision, decision.Precision);
            Assert.Equal(columns[i].Scale, decision.Scale);
            Assert.Equal(columns[i].NativeType, decision.NativeType);
            Assert.Equal(columns[i].Name, decision.SourceColumn);
        }
    }

    [Fact]
    public void ConfirmedOverride_WithChangedTargetPrecisionScale_NeverRewritesSourceMetadata()
    {
        var column = Number("ORDER_ID", 15, 0);
        var schema = Schema(column);
        var overrideItem = new MappingOverride
        {
            SourceColumn = "ORDER_ID",
            TargetType = "DECIMAL(9, 4)",
            Precision = 9,
            Scale = 4,
            Confirmed = true,
            Reason = "operator accepted narrower target"
        };

        var report = NumpMappingResolverResolve(schema, overrideItem);
        var row = Assert.Single(report.Columns);
        Assert.Equal(MappingResolutionStatus.Decided, row.Status);
        var decision = row.Decision!;
        Assert.Equal("DECIMAL(9, 4)", decision.TargetType);
        Assert.Equal(15, decision.Precision);
        Assert.Equal(0, decision.Scale);
        Assert.Equal(15, row.Column.Precision);
        Assert.Equal(0, row.Column.Scale);
        Assert.Equal(MappingRuleSource.Confirmed, decision.RuleSource);
        Assert.True(decision.IsLossy);
        Assert.Equal("operator accepted narrower target", decision.ConfirmationReason);
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
    }

    [Fact]
    public void ConfirmedOverride_WithOnlyTargetDimensions_BuildsDecimalTargetAndKeepsSource()
    {
        var column = Number("LEAK_RATE", null, 20);
        var schema = Schema(column);
        var report = NumpMappingResolverResolve(schema, new MappingOverride
        {
            SourceColumn = "LEAK_RATE", Precision = 38, Scale = 20, Confirmed = true, Reason = "reviewed"
        });
        var row = Assert.Single(report.Columns);
        Assert.Equal(MappingResolutionStatus.Decided, row.Status);
        Assert.Equal("DECIMAL(38, 20)", row.Decision!.TargetType);
        Assert.Null(row.Decision.Precision);
        Assert.Equal(20, row.Decision.Scale);
        Assert.True(row.Decision.IsLossy);
        Assert.Equal(MappingRuleSource.Confirmed, row.Decision.RuleSource);
    }

    [Fact]
    public void UnconfirmedOverride_StaysNeedsConfirmation_EvenForLosslessColumn()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0));
        var report = NumpMappingResolverResolve(schema,
            new MappingOverride { SourceColumn = "ORDER_ID", TargetType = "DECIMAL(15, 0)" });
        var row = Assert.Single(report.Columns);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, row.Status);
        Assert.Null(row.Decision);
        Assert.Equal("DECIMAL(15, 0)", row.Candidate!.TargetType);
        Assert.False(string.IsNullOrWhiteSpace(row.Candidate.ConfirmationReason));
        Assert.False(MappingResolutionRules.IsDdlReady(schema, report));
    }

    [Fact]
    public void ConfirmedOverride_WithBlankReason_IsNotAcceptedAsDdlReady()
    {
        var schema = Schema(Number("LEAK_RATE", null, 20));
        var report = NumpMappingResolverResolve(schema, new MappingOverride
        {
            SourceColumn = "LEAK_RATE", TargetType = "DECIMAL(38, 20)", Confirmed = true, Reason = "   "
        });
        var row = Assert.Single(report.Columns);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, row.Status);
        Assert.Null(row.Decision);
        Assert.NotNull(row.Candidate);
        Assert.False(MappingResolutionRules.IsDdlReady(schema, report));
    }

    [Fact]
    public void ConfirmedOverride_WithoutAnyTarget_IsBlocked()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0));
        var report = NumpMappingResolverResolve(schema, new MappingOverride
        {
            SourceColumn = "ORDER_ID", Confirmed = true, Reason = "confirmed but no target"
        });
        var row = Assert.Single(report.Columns);
        Assert.Equal(MappingResolutionStatus.Blocked, row.Status);
        Assert.False(string.IsNullOrWhiteSpace(row.BlockerCode));
        Assert.False(MappingResolutionRules.IsDdlReady(schema, report));
    }

    [Fact]
    public void ConfirmedOverride_WithInvalidTargetType_IsBlocked()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0));
        foreach (var bad in new[] { "DECIMAL(0,0)", "DECIMAL(39,0)", "DECIMAL(2,3)", "DROP TABLE x", "VARCHAR(0)" })
        {
            var report = NumpMappingResolverResolve(schema, new MappingOverride
            {
                SourceColumn = "ORDER_ID", TargetType = bad, Confirmed = true, Reason = "operator"
            });
            Assert.Equal(MappingResolutionStatus.Blocked, report.Columns[0].Status);
        }
    }

    [Fact]
    public void ConfirmedOverride_CanResolveAnOtherwiseBlockedUnknownNativeColumn()
    {
        var withUnknown = Schema(new ColumnSchema("GEO", CanonicalType.String, "SDO_GEOMETRY", true));
        Assert.Equal(MappingResolutionStatus.Blocked, Assert.Single(Resolve(withUnknown).Columns).Status);

        var report = NumpMappingResolverResolve(withUnknown, new MappingOverride
        {
            SourceColumn = "GEO", TargetType = "STRING", Confirmed = true, Reason = "operator confirmed exact text"
        });
        var row = Assert.Single(report.Columns);
        Assert.Equal(MappingResolutionStatus.Decided, row.Status);
        Assert.True(row.Decision!.IsLossy);
        Assert.Equal(MappingRuleSource.Confirmed, row.Decision.RuleSource);
        Assert.True(MappingResolutionRules.IsDdlReady(withUnknown, report));
    }

    [Fact]
    public void ConfirmedOverride_WithInvalidTargetAndBlankReason_IsBlockedNotNullCandidate()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0));
        var report = NumpMappingResolverResolve(schema, new MappingOverride
        {
            SourceColumn = "ORDER_ID", TargetType = "NOT A TYPE", Confirmed = true, Reason = " "
        });
        var row = Assert.Single(report.Columns);
        Assert.Equal(MappingResolutionStatus.Blocked, row.Status);
        Assert.Equal(NumericMappingCodes.InvalidTargetType, row.BlockerCode);
        Assert.Null(row.Candidate);
    }

    [Fact]
    public void DuplicateOverrides_BlockTheColumn_InsteadOfLastWins()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0));
        var report = NumpMappingResolverResolve(schema,
            new MappingOverride { SourceColumn = "ORDER_ID", TargetType = "STRING", Confirmed = true, Reason = "a" },
            new MappingOverride { SourceColumn = "ORDER_ID", TargetType = "DECIMAL(15, 0)", Confirmed = true, Reason = "b" });
        var row = Assert.Single(report.Columns);
        Assert.Equal(MappingResolutionStatus.Blocked, row.Status);
        Assert.Equal(MappingResolutionCodes.InvalidCandidate, row.BlockerCode);
    }

    [Fact]
    public void UnknownOverrideColumn_ThrowsArgumentExceptionWithContractCode()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0));
        var error = Assert.Throws<ArgumentException>(() => NumpMappingResolverResolve(schema,
            new MappingOverride { SourceColumn = "MISSING", TargetType = "STRING", Confirmed = true, Reason = "x" }));
        Assert.Contains(MappingResolutionCodes.UnknownOverrideColumn, error.Message);
    }

    [Fact]
    public void Resolver_ValidatesSchemaShape_LikeTheW0Contract()
    {
        Assert.Throws<ArgumentNullException>(() => NumericMappingDecisionResolver.Default.Resolve(null!, null, default));
        Assert.Throws<ArgumentException>(() =>
            NumericMappingDecisionResolver.Default.Resolve(new TableSchema("MES", "T", [], "fp"), null, default));
        Assert.Throws<ArgumentException>(() => NumericMappingDecisionResolver.Default.Resolve(
            new TableSchema("MES", "T", [Number("X", 15, 0), Number("X", 10, 0)], "fp"), null, default));
        Assert.Throws<ArgumentException>(() => NumericMappingDecisionResolver.Default.Resolve(
            new TableSchema("MES", "T", [new ColumnSchema(" ", CanonicalType.Decimal, "NUMBER", true, 15, 0)], "fp"), null, default));
    }

    [Fact]
    public void Resolve_IsCancellable()
    {
        var schema = Schema(Number("ORDER_ID", 15, 0));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => NumericMappingDecisionResolver.Default.Resolve(schema, null, cts.Token));
    }

    [Fact]
    public void Fingerprint_IsStable_AndReflectsInputs()
    {
        var first = Resolve(Schema(Number("ORDER_ID", 15, 0))).Columns[0].Decision!;
        var second = Resolve(Schema(Number("ORDER_ID", 15, 0))).Columns[0].Decision!;
        Assert.Equal(first.Fingerprint, second.Fingerprint);
        Assert.StartsWith("sha256:", first.Fingerprint);

        var changedPrecision = Resolve(Schema(Number("ORDER_ID", 16, 0))).Columns[0].Decision!;
        Assert.NotEqual(first.Fingerprint, changedPrecision.Fingerprint);

        var changedColumn = Resolve(Schema(Number("OTHER_ID", 15, 0))).Columns[0].Decision!;
        Assert.NotEqual(first.Fingerprint, changedColumn.Fingerprint);

        var confirmed = NumpMappingResolverResolve(Schema(Number("ORDER_ID", 15, 0)), new MappingOverride
        {
            SourceColumn = "ORDER_ID", TargetType = "DECIMAL(9, 4)", Confirmed = true, Reason = "narrower"
        }).Columns[0].Decision!;
        Assert.NotEqual(first.Fingerprint, confirmed.Fingerprint);
    }

    [Fact]
    public void SupportedNonNumericColumns_StillResolveToTheirLegacyTargetTypes()
    {
        var columns = new ColumnSchema[]
        {
            new("NOTE", CanonicalType.String, "VARCHAR2", true, MaxLength: 50),
            new("STATUS", CanonicalType.String, "VARCHAR2", true, MaxLength: 32),
            new("CREATED", CanonicalType.DateTime, "DATE", false),
            new("UPDATED", CanonicalType.Int64, "BIGINT", true),
            new("FLAG", CanonicalType.Boolean, "BOOLEAN", true),
            new("SCORE", CanonicalType.Double, "BINARY_DOUBLE", true),
            new("BODY", CanonicalType.Binary, "RAW", true),
            new("DAY", CanonicalType.Date, "DATE", true)
        };
        var schema = new TableSchema("MES", "T", columns, SchemaFingerprint.Compute("MES", "T", columns));
        var report = NumericMappingDecisionResolver.Default.Resolve(schema, null, default);

        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        Assert.Equal(
            new[] { "VARCHAR(100)", "VARCHAR(64)", "DATETIME(6)", "BIGINT", "BOOLEAN", "DOUBLE", "STRING", "DATE" },
            report.Columns.Select(row => row.Decision!.TargetType).ToArray());
    }

    [Fact]
    public void ScaleAbove38_AndPrecisionNull_DoNotThrow_AllColumnsAreStillReturned()
    {
        var columns = new ColumnSchema[]
        {
            Number("A", 38, 39),
            new("B", CanonicalType.String, "SDO_GEOMETRY", true),
            Number("C", null, 20),
            Number("D", 15, null),
            Number("E", 39, 0)
        };
        var schema = new TableSchema("MES", "T", columns, SchemaFingerprint.Compute("MES", "T", columns));
        var report = NumericMappingDecisionResolver.Default.Resolve(schema, null, default);
        Assert.Equal(5, report.Columns.Count);
        Assert.Equal(columns.Select(c => c.Name), report.Columns.Select(r => r.Column.Name));
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, report.Columns[0].Status);
        Assert.Equal(MappingResolutionStatus.Blocked, report.Columns[1].Status);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, report.Columns[2].Status);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, report.Columns[3].Status);
        Assert.Equal(MappingResolutionStatus.Blocked, report.Columns[4].Status);
    }

    private static MappingResolutionReport NumpMappingResolverResolve(TableSchema schema, params MappingOverride[] overrides) =>
        NumericMappingDecisionResolver.Default.Resolve(schema, overrides, default);
}