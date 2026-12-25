using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LetheWake.Contracts;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// W0 R3/R4 mapping-gate supplement. These tests pin the fail-closed DDL gate: missing state, unknown
/// state, incomplete or foreign decisions, source-metadata (Precision/Scale) contradictions, the
/// lossy/confirmation truth table and schema drift must all be rejected, with both public gate
/// methods sharing the same validation pass.
/// </summary>
public sealed class W0DdlGateTests
{
    private const string SchemaFingerprint = "schema-fp-01";
    private const string TargetDecimal = "DECIMAL(18,4)";

    private static readonly JsonSerializerOptions s_web = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public void MappingResolutionStatus_NumericValues_AreFrozen()
    {
        Assert.Equal(0, (int)MappingResolutionStatus.Decided);
        Assert.Equal(1, (int)MappingResolutionStatus.NeedsConfirmation);
        Assert.Equal(2, (int)MappingResolutionStatus.Blocked);

        Assert.Equal(MappingResolutionStatus.Decided, JsonSerializer.Deserialize<MappingResolutionStatus>("0", s_web));
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, JsonSerializer.Deserialize<MappingResolutionStatus>("1", s_web));
        Assert.Equal(MappingResolutionStatus.Blocked, JsonSerializer.Deserialize<MappingResolutionStatus>("2", s_web));
    }

    [Fact]
    public void ValidReport_PassesBothGateOverloads_AndReturnsDecisionsInSourceOrder()
    {
        var orderId = OrderId();
        var amount = Amount();
        var report = Report(
            Resolved(orderId, "BIGINT", targetCanonicalType: CanonicalType.Int64),
            Resolved(amount));
        var schema = Schema(orderId, amount);

        Assert.True(MappingResolutionRules.IsDdlReady(report));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        Assert.Equal(
            ["ORDER_ID", "AMOUNT"],
            MappingResolutionRules.RequireDdlDecisions(report).Select(decision => decision.SourceColumn));
        Assert.Equal(
            ["BIGINT", TargetDecimal],
            MappingResolutionRules.RequireDdlDecisions(schema, report).Select(decision => decision.TargetType));
    }

    [Fact]
    public void ConfirmedDecision_WithConfirmationReason_IsAccepted()
    {
        var column = Amount();
        var report = Report(Resolved(
            column,
            ruleSource: MappingRuleSource.Confirmed,
            confirmationReason: "operator confirmed the exact decimal plan"));

        Assert.True(MappingResolutionRules.IsDdlReady(report));
        Assert.Single(MappingResolutionRules.RequireDdlDecisions(report));
    }

    [Fact]
    public void Counterexample8_DecisionSourceColumn_OwnedByAnotherColumn_IsRejected()
    {
        var column = Amount();
        var resolution = Resolved(column);
        var report = Report(resolution with
        {
            Decision = resolution.Decision! with { SourceColumn = "OTHER_COLUMN" }
        });

        AssertRejected(report, MappingResolutionCodes.InvalidDecision, column.Name);
        AssertRejected(Schema(column), report, MappingResolutionCodes.InvalidDecision, column.Name);
    }

    [Fact]
    public void Counterexample9_DecisionWithoutExplicitStatus_IsRejected()
    {
        var column = Amount();
        var resolution = new MappingResolution
        {
            Column = column,
            Decision = DecisionFor(column)
        };
        Assert.Null(resolution.Status);
        var report = Report(resolution);

        var error = AssertRejected(report, MappingResolutionCodes.NotDecided, column.Name);
        Assert.Contains("status is missing", error.Message);
        AssertRejected(Schema(column), report, MappingResolutionCodes.NotDecided, column.Name);
    }

    [Fact]
    public void Json_MissingStatus_IsDeserializedAsNull_AndRejected()
    {
        var root = ValidReportJson();
        Assert.True(FirstResolution(root).Remove("status"));
        var report = DeserializeReport(root);

        Assert.Null(report.Columns[0].Status);
        var error = AssertRejected(report, MappingResolutionCodes.NotDecided, "AMOUNT");
        Assert.Contains("status is missing", error.Message);
        AssertRejected(Schema(Amount()), report, MappingResolutionCodes.NotDecided, "AMOUNT");
    }

    [Fact]
    public void Json_ExplicitNullStatus_IsRejected()
    {
        var json = ValidReportJson().ToJsonString();
        Assert.Contains("\"status\":\"Decided\"", json);
        var withNull = json.Replace("\"status\":\"Decided\"", "\"status\":null", StringComparison.Ordinal);
        Assert.Contains("\"status\":null", withNull);
        var report = JsonSerializer.Deserialize<MappingResolutionReport>(withNull, s_web)!;

        Assert.Null(report.Columns[0].Status);
        AssertRejected(report, MappingResolutionCodes.NotDecided, "AMOUNT");
    }

    [Fact]
    public void Json_NumberZeroStatus_IsDecided_AndPassesBothGateOverloads()
    {
        var root = ValidReportJson();
        FirstResolution(root)["status"] = JsonValue.Create(0);
        var report = DeserializeReport(root);

        Assert.Equal(MappingResolutionStatus.Decided, report.Columns[0].Status);
        Assert.True(MappingResolutionRules.IsDdlReady(report));
        Assert.True(MappingResolutionRules.IsDdlReady(Schema(Amount()), report));
    }

    [Fact]
    public void Json_NamedDecidedStatus_IsDecided_AndPassesBothGateOverloads()
    {
        var root = ValidReportJson();
        FirstResolution(root)["status"] = JsonValue.Create("Decided");
        var report = DeserializeReport(root);

        Assert.Equal(MappingResolutionStatus.Decided, report.Columns[0].Status);
        Assert.True(MappingResolutionRules.IsDdlReady(report));
        Assert.True(MappingResolutionRules.IsDdlReady(Schema(Amount()), report));
    }

    [Fact]
    public void Json_UnknownNumericStatus_IsRejected()
    {
        var root = ValidReportJson();
        FirstResolution(root)["status"] = JsonValue.Create(99);
        var report = DeserializeReport(root);

        Assert.True(report.Columns[0].Status.HasValue);
        Assert.Equal((MappingResolutionStatus)99, report.Columns[0].Status!.Value);
        AssertRejected(report, MappingResolutionCodes.InvalidDecision, "AMOUNT");
        AssertRejected(Schema(Amount()), report, MappingResolutionCodes.InvalidDecision, "AMOUNT");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Json_NonDecidedFrozenStatusValues_AreRejected(int statusValue)
    {
        var root = ValidReportJson();
        FirstResolution(root)["status"] = JsonValue.Create(statusValue);
        var report = DeserializeReport(root);

        Assert.Equal((MappingResolutionStatus)statusValue, report.Columns[0].Status);
        AssertRejected(report, MappingResolutionCodes.NotDecided, "AMOUNT");
    }

    [Fact]
    public void DecidedWithoutDecision_IsRejectedByBothGateOverloads()
    {
        var column = Amount();
        var report = Report(Resolved(column) with { Decision = null });

        AssertRejected(report, MappingResolutionCodes.InvalidDecision, column.Name);
        AssertRejected(Schema(column), report, MappingResolutionCodes.InvalidDecision, column.Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankTargetType_IsRejectedByBothGateOverloads(string targetType)
    {
        var column = Amount();
        var report = Report(Resolved(column, targetType: targetType));

        AssertRejected(report, MappingResolutionCodes.InvalidDecision, column.Name);
        AssertRejected(Schema(column), report, MappingResolutionCodes.InvalidDecision, column.Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankFingerprint_IsRejectedByBothGateOverloads(string fingerprint)
    {
        var column = Amount();
        var decision = DecisionFor(column) with { Fingerprint = fingerprint };
        var report = Report(Resolved(column) with { Decision = decision });

        AssertRejected(report, MappingResolutionCodes.InvalidDecision, column.Name);
        AssertRejected(Schema(column), report, MappingResolutionCodes.InvalidDecision, column.Name);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    public void UnspecifiedOrUnknownRuleSource_IsRejectedByBothGateOverloads(int ruleSource)
    {
        var column = Amount();
        var decision = DecisionFor(column) with { RuleSource = (MappingRuleSource)ruleSource };
        var report = Report(Resolved(column) with { Decision = decision });

        AssertRejected(report, MappingResolutionCodes.InvalidDecision, column.Name);
        AssertRejected(Schema(column), report, MappingResolutionCodes.InvalidDecision, column.Name);
    }

    [Fact]
    public void DecisionNativeTypeMismatch_IsRejectedByBothGateOverloads()
    {
        var column = Amount();
        var decision = DecisionFor(column) with { NativeType = "VARCHAR(20)" };
        var report = Report(Resolved(column) with { Decision = decision });

        AssertRejected(report, MappingResolutionCodes.InvalidDecision, column.Name);
        AssertRejected(Schema(column), report, MappingResolutionCodes.InvalidDecision, column.Name);
    }

    [Theory]
    [InlineData(15, 0, 9, 4)]
    [InlineData(15, 0, 9, 0)]
    [InlineData(15, 0, 15, 4)]
    [InlineData(null, 0, 0, 0)]
    [InlineData(15, null, 15, 0)]
    [InlineData(0, 0, null, 0)]
    [InlineData(15, 0, 15, null)]
    [InlineData(10, -2, 10, 2)]
    [InlineData(10, -2, 10, null)]
    public void DecisionPrecisionOrScaleMismatch_IsRejectedByBothGateOverloads(
        int? columnPrecision, int? columnScale, int? decisionPrecision, int? decisionScale)
    {
        var column = new ColumnSchema("AMOUNT", CanonicalType.Decimal, "NUMBER", true, columnPrecision, columnScale);
        var decision = DecisionFor(column) with { Precision = decisionPrecision, Scale = decisionScale };
        var report = Report(Resolved(column) with { Decision = decision });

        var single = AssertRejected(report, MappingResolutionCodes.InvalidDecision, column.Name);
        var schemaChecked = AssertRejected(Schema(column), report, MappingResolutionCodes.InvalidDecision, column.Name);
        Assert.Equal(single.Message, schemaChecked.Message);

        if (decisionPrecision != columnPrecision)
        {
            Assert.Contains(
                $"Decision.Precision ({decisionPrecision?.ToString() ?? "null"}) does not match column Precision ({columnPrecision?.ToString() ?? "null"})",
                single.Message);
        }
        else
        {
            Assert.Contains(
                $"Decision.Scale ({decisionScale?.ToString() ?? "null"}) does not match column Scale ({columnScale?.ToString() ?? "null"})",
                single.Message);
        }
    }

    [Theory]
    [InlineData(15, 0, 15, 0)]
    [InlineData(null, null, null, null)]
    [InlineData(0, 0, 0, 0)]
    [InlineData(null, 0, null, 0)]
    [InlineData(0, null, 0, null)]
    [InlineData(10, -2, 10, -2)]
    public void DecisionPrecisionAndScaleEqualToColumn_AreAcceptedByBothGateOverloads(
        int? columnPrecision, int? columnScale, int? decisionPrecision, int? decisionScale)
    {
        var column = new ColumnSchema("AMOUNT", CanonicalType.Decimal, "NUMBER", true, columnPrecision, columnScale);
        var decision = DecisionFor(column) with { Precision = decisionPrecision, Scale = decisionScale };
        var report = Report(Resolved(column) with { Decision = decision });

        AssertAcceptedByBothGateOverloads(Schema(column), report);
    }

    [Fact]
    public void DecidedWithCandidate_IsRejectedByBothGateOverloads()
    {
        var column = Amount();
        var report = Report(Resolved(column) with
        {
            Candidate = new MappingCandidate { TargetType = TargetDecimal, IsLossy = false }
        });

        AssertRejected(report, MappingResolutionCodes.InvalidDecision, column.Name);
        AssertRejected(Schema(column), report, MappingResolutionCodes.InvalidDecision, column.Name);
    }

    [Fact]
    public void DecidedWithBlockerCode_IsRejectedByBothGateOverloads()
    {
        var column = Amount();
        var report = Report(Resolved(column) with { BlockerCode = MappingResolutionCodes.UnsupportedNativeType });

        AssertRejected(report, MappingResolutionCodes.InvalidDecision, column.Name);
        AssertRejected(Schema(column), report, MappingResolutionCodes.InvalidDecision, column.Name);
    }

    [Theory]
    [InlineData(MappingResolutionStatus.NeedsConfirmation)]
    [InlineData(MappingResolutionStatus.Blocked)]
    public void NeedsConfirmationAndBlocked_AreRejectedByBothGateOverloads(MappingResolutionStatus status)
    {
        var column = Amount();
        var resolution = new MappingResolution
        {
            Column = column,
            Status = status,
            Candidate = status == MappingResolutionStatus.NeedsConfirmation
                ? new MappingCandidate { TargetType = TargetDecimal, IsLossy = false }
                : null,
            BlockerCode = status == MappingResolutionStatus.Blocked
                ? MappingResolutionCodes.UnsupportedNativeType
                : null
        };
        var report = Report(resolution);

        AssertRejected(report, MappingResolutionCodes.NotDecided, column.Name);
        AssertRejected(Schema(column), report, MappingResolutionCodes.NotDecided, column.Name);
    }

    [Fact]
    public void NeedsConfirmationWithoutCandidateOrBlocker_IsRejected()
    {
        var column = Amount();
        var report = Report(new MappingResolution
        {
            Column = column,
            Status = MappingResolutionStatus.NeedsConfirmation
        });

        var error = AssertRejected(report, MappingResolutionCodes.NotDecided, column.Name);
        Assert.Contains("neither Candidate nor BlockerCode", error.Message);
    }

    [Fact]
    public void ConfirmationReason_OnNonConfirmedRuleSource_IsRejectedByBothGateOverloads()
    {
        var column = Amount();
        var decision = DecisionFor(column, confirmationReason: "operator confirmation is still required");
        var report = Report(Resolved(column) with { Decision = decision });

        AssertRejected(report, MappingResolutionCodes.InvalidDecision, column.Name);
        AssertRejected(Schema(column), report, MappingResolutionCodes.InvalidDecision, column.Name);
    }

    [Theory]
    [InlineData(MappingRuleSource.NativeMetadata, null, MappingResolutionCodes.ConfirmationRequired)]
    [InlineData(MappingRuleSource.ExplicitConfig, null, MappingResolutionCodes.ConfirmationRequired)]
    [InlineData(MappingRuleSource.ProviderRule, null, MappingResolutionCodes.ConfirmationRequired)]
    [InlineData(MappingRuleSource.NativeMetadata, "operator confirmation is still required", MappingResolutionCodes.InvalidDecision)]
    [InlineData(MappingRuleSource.ExplicitConfig, "operator confirmation is still required", MappingResolutionCodes.InvalidDecision)]
    [InlineData(MappingRuleSource.ProviderRule, "operator confirmation is still required", MappingResolutionCodes.InvalidDecision)]
    public void LossyDecision_WithNonConfirmedRuleSource_IsRejectedByBothGateOverloads(
        MappingRuleSource ruleSource, string? confirmationReason, string expectedCode)
    {
        var column = Amount();
        var decision = DecisionFor(
            column,
            ruleSource: ruleSource,
            confirmationReason: confirmationReason,
            isLossy: true);
        var report = Report(Resolved(column) with { Decision = decision });

        var single = AssertRejected(report, expectedCode, column.Name);
        var schemaChecked = AssertRejected(Schema(column), report, expectedCode, column.Name);
        Assert.Equal(single.Message, schemaChecked.Message);

        if (confirmationReason is null)
        {
            Assert.Contains(
                "Lossy mapping decision requires RuleSource Confirmed with a non-blank ConfirmationReason",
                single.Message);
        }
        else
        {
            Assert.Contains("Decision.ConfirmationReason is set but RuleSource is not Confirmed", single.Message);
        }
    }

    [Theory]
    [InlineData(false, null, MappingResolutionCodes.ConfirmationRequired)]
    [InlineData(true, null, MappingResolutionCodes.ConfirmationRequired)]
    [InlineData(false, "", MappingResolutionCodes.InvalidDecision)]
    [InlineData(true, "", MappingResolutionCodes.InvalidDecision)]
    [InlineData(false, "   ", MappingResolutionCodes.InvalidDecision)]
    [InlineData(true, "   ", MappingResolutionCodes.InvalidDecision)]
    public void ConfirmedRuleSource_MissingOrBlankConfirmationReason_IsRejectedByBothGateOverloads(
        bool isLossy, string? confirmationReason, string expectedCode)
    {
        var column = Amount();
        var decision = DecisionFor(
            column,
            ruleSource: MappingRuleSource.Confirmed,
            confirmationReason: confirmationReason,
            isLossy: isLossy);
        var report = Report(Resolved(column) with { Decision = decision });

        var single = AssertRejected(report, expectedCode, column.Name);
        var schemaChecked = AssertRejected(Schema(column), report, expectedCode, column.Name);
        Assert.Equal(single.Message, schemaChecked.Message);

        if (confirmationReason is null)
        {
            Assert.Contains("Decision.RuleSource is Confirmed but Decision.ConfirmationReason is missing", single.Message);
        }
        else
        {
            Assert.Contains("Decision.ConfirmationReason must not be blank when provided", single.Message);
        }
    }

    [Theory]
    [InlineData(MappingRuleSource.NativeMetadata, false, "")]
    [InlineData(MappingRuleSource.ExplicitConfig, false, "")]
    [InlineData(MappingRuleSource.ProviderRule, false, "")]
    [InlineData(MappingRuleSource.NativeMetadata, true, "")]
    [InlineData(MappingRuleSource.ExplicitConfig, true, "")]
    [InlineData(MappingRuleSource.ProviderRule, true, "")]
    [InlineData(MappingRuleSource.NativeMetadata, false, "   ")]
    [InlineData(MappingRuleSource.ExplicitConfig, false, "   ")]
    [InlineData(MappingRuleSource.ProviderRule, false, "   ")]
    [InlineData(MappingRuleSource.NativeMetadata, true, "   ")]
    [InlineData(MappingRuleSource.ExplicitConfig, true, "   ")]
    [InlineData(MappingRuleSource.ProviderRule, true, "   ")]
    public void BlankNonNullConfirmationReason_IsRejectedByBothGateOverloads(
        MappingRuleSource ruleSource, bool isLossy, string confirmationReason)
    {
        var column = Amount();
        var decision = DecisionFor(
            column,
            ruleSource: ruleSource,
            confirmationReason: confirmationReason,
            isLossy: isLossy);
        var report = Report(Resolved(column) with { Decision = decision });

        var single = AssertRejected(report, MappingResolutionCodes.InvalidDecision, column.Name);
        var schemaChecked = AssertRejected(Schema(column), report, MappingResolutionCodes.InvalidDecision, column.Name);
        Assert.Equal(single.Message, schemaChecked.Message);
        Assert.Contains("Decision.ConfirmationReason must not be blank when provided", single.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfirmedDecision_WithNonBlankConfirmationReason_IsAcceptedByBothGateOverloads(bool isLossy)
    {
        var column = Amount();
        var decision = DecisionFor(
            column,
            ruleSource: MappingRuleSource.Confirmed,
            confirmationReason: "operator confirmed the decimal plan",
            isLossy: isLossy);
        var report = Report(Resolved(column) with { Decision = decision });

        AssertAcceptedByBothGateOverloads(Schema(column), report);
        Assert.Equal(decision, Assert.Single(MappingResolutionRules.RequireDdlDecisions(report)));
        Assert.Equal(decision, Assert.Single(MappingResolutionRules.RequireDdlDecisions(Schema(column), report)));
    }

    [Theory]
    [InlineData(MappingRuleSource.NativeMetadata)]
    [InlineData(MappingRuleSource.ExplicitConfig)]
    [InlineData(MappingRuleSource.ProviderRule)]
    public void NonLosslessDecision_WithNormalRuleSource_IsAcceptedByBothGateOverloads(MappingRuleSource ruleSource)
    {
        var column = Amount();
        var decision = DecisionFor(column, ruleSource: ruleSource);
        var report = Report(Resolved(column) with { Decision = decision });

        AssertAcceptedByBothGateOverloads(Schema(column), report);
    }

    [Theory]
    [InlineData("report")]
    [InlineData("resolution")]
    [InlineData("decision")]
    public void IncompatibleFormatVersion_AtAnyLayer_IsRejectedByBothGateOverloads(string layer)
    {
        var column = Amount();
        var resolution = Resolved(column);
        var report = Report(resolution);
        if (layer == "report")
        {
            report = report with { FormatVersion = 2 };
        }
        else if (layer == "resolution")
        {
            report = Report(resolution with { FormatVersion = 2 });
        }
        else
        {
            report = Report(resolution with { Decision = resolution.Decision! with { FormatVersion = 2 } });
        }

        var columnName = layer == "report" ? null : column.Name;
        AssertRejected(report, MappingResolutionCodes.InvalidDecision, columnName);
        AssertRejected(Schema(column), report, MappingResolutionCodes.InvalidDecision, columnName);
    }

    [Fact]
    public void DuplicateReportColumnName_IsRejectedByBothGateOverloads()
    {
        var column = Amount();
        var report = Report(Resolved(column), Resolved(column));

        AssertRejected(report, MappingResolutionCodes.DuplicateColumn, column.Name);
        AssertRejected(Schema(column, column), report, MappingResolutionCodes.DuplicateColumn, column.Name);
    }

    [Fact]
    public void UnknownTargetCanonicalType_IsRejectedByBothGateOverloads()
    {
        var column = Amount();
        var decision = DecisionFor(column) with { TargetCanonicalType = (CanonicalType)99 };
        var report = Report(Resolved(column) with { Decision = decision });

        AssertRejected(report, MappingResolutionCodes.InvalidDecision, column.Name);
        AssertRejected(Schema(column), report, MappingResolutionCodes.InvalidDecision, column.Name);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("nativeType")]
    public void BlankReportColumnMetadata_IsRejected(string field)
    {
        var column = field == "name"
            ? Amount() with { Name = " " }
            : Amount() with { NativeType = "   " };
        var report = Report(Resolved(column));

        AssertRejected(report, MappingResolutionCodes.InvalidDecision);
    }

    [Fact]
    public void NullReportOrEmptyColumns_IsRejected()
    {
        Assert.False(MappingResolutionRules.IsDdlReady((MappingResolutionReport?)null));
        var nullError = Assert.Throws<InvalidOperationException>(
            () => MappingResolutionRules.RequireDdlDecisions((MappingResolutionReport?)null));
        Assert.Contains(MappingResolutionCodes.NotDecided, nullError.Message);

        AssertRejected(Report(), MappingResolutionCodes.InvalidDecision);
        AssertRejected(new MappingResolutionReport { Columns = null! }, MappingResolutionCodes.InvalidDecision);
        AssertRejected(new MappingResolutionReport { Columns = [null!] }, MappingResolutionCodes.InvalidDecision);
        AssertRejected(Schema(Amount()), null, MappingResolutionCodes.InvalidDecision);
    }

    [Fact]
    public void ReportColumnWithoutColumnMetadata_IsRejected()
    {
        var report = Report(Resolved(Amount()) with { Column = null! });

        AssertRejected(report, MappingResolutionCodes.InvalidDecision);
    }

    [Fact]
    public void SchemaGate_MissingColumn_IsRejected_WhileReportAloneStaysValid()
    {
        var orderId = OrderId();
        var amount = Amount();
        var report = Report(Resolved(orderId, "BIGINT", targetCanonicalType: CanonicalType.Int64));

        Assert.True(MappingResolutionRules.IsDdlReady(report));
        var error = AssertRejected(Schema(orderId, amount), report, MappingResolutionCodes.SchemaMismatch, amount.Name);
        Assert.Contains("column count mismatch", error.Message);
    }

    [Fact]
    public void SchemaGate_ExtraColumn_IsRejected()
    {
        var orderId = OrderId();
        var amount = Amount();
        var report = Report(
            Resolved(amount),
            Resolved(orderId, "BIGINT", targetCanonicalType: CanonicalType.Int64));

        Assert.True(MappingResolutionRules.IsDdlReady(report));
        AssertRejected(Schema(amount), report, MappingResolutionCodes.SchemaMismatch, orderId.Name);
    }

    [Fact]
    public void SchemaGate_ReorderedColumns_IsRejected()
    {
        var orderId = OrderId();
        var amount = Amount();
        var report = Report(
            Resolved(amount),
            Resolved(orderId, "BIGINT", targetCanonicalType: CanonicalType.Int64));

        Assert.True(MappingResolutionRules.IsDdlReady(report));
        AssertRejected(Schema(orderId, amount), report, MappingResolutionCodes.SchemaMismatch, orderId.Name);
    }

    [Fact]
    public void SchemaGate_DuplicateColumn_IsRejected()
    {
        var column = Amount();
        var report = Report(Resolved(column), Resolved(column));

        AssertRejected(Schema(column, column), report, MappingResolutionCodes.DuplicateColumn, column.Name);
        AssertRejected(Schema(column, column), Report(Resolved(column)),
            MappingResolutionCodes.DuplicateColumn, column.Name);
    }

    [Theory]
    [InlineData("canonicalType")]
    [InlineData("nativeType")]
    [InlineData("nullable")]
    [InlineData("precision")]
    [InlineData("scale")]
    [InlineData("maxLength")]
    [InlineData("isPrimaryKey")]
    public void SchemaGate_MetadataTampering_IsRejected(string field)
    {
        var original = Amount();
        var tampered = field switch
        {
            "canonicalType" => original with { CanonicalType = CanonicalType.String },
            "nativeType" => original with { NativeType = "VARCHAR" },
            "nullable" => original with { Nullable = false },
            "precision" => original with { Precision = 19 },
            "scale" => original with { Scale = 2 },
            "maxLength" => original with { MaxLength = 32 },
            "isPrimaryKey" => original with { IsPrimaryKey = true },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        var resolution = Resolved(original);
        // Keep the report internally consistent (Precision/Scale must agree with its Column): only the
        // comparison against the untouched original E-side schema can reject the rewrite.
        var report = Report(resolution with
        {
            Column = tampered,
            Decision = resolution.Decision! with
            {
                NativeType = tampered.NativeType,
                Precision = tampered.Precision,
                Scale = tampered.Scale
            }
        });

        Assert.True(MappingResolutionRules.IsDdlReady(report));
        AssertRejected(Schema(original), report, MappingResolutionCodes.SchemaMismatch, original.Name);
    }

    [Fact]
    public void SchemaGate_SchemaFingerprintMismatch_IsRejected_WhenBothSidesAreNonBlank()
    {
        var column = Amount();
        var report = Report(Resolved(column));
        var schema = Schema(column) with { Fingerprint = "schema-fp-other" };

        Assert.True(MappingResolutionRules.IsDdlReady(report));
        AssertRejected(schema, report, MappingResolutionCodes.SchemaMismatch, column.Name);
    }

    [Fact]
    public void SchemaGate_MissingOrBlankFingerprint_OnEitherSide_IsSkipped()
    {
        var column = Amount();
        var schema = Schema(column);
        var report = Report(Resolved(column));

        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report with { SchemaFingerprint = null }));
        Assert.True(MappingResolutionRules.IsDdlReady(schema with { Fingerprint = string.Empty }, report));
        Assert.True(MappingResolutionRules.IsDdlReady(
            schema with { Fingerprint = "   " },
            report with { SchemaFingerprint = "  " }));
    }

    [Fact]
    public void SchemaGate_NullOrEmptyOriginalSchema_IsRejected()
    {
        var report = Report(Resolved(Amount()));

        AssertRejected((TableSchema?)null, report, MappingResolutionCodes.SchemaMismatch);
        AssertRejected(Schema(), report, MappingResolutionCodes.SchemaMismatch);
        AssertRejected(Schema(Amount() with { Name = " " }), report, MappingResolutionCodes.SchemaMismatch);
    }

    [Fact]
    public void SchemaGate_NullOriginalColumnEntry_IsRejected()
    {
        var schema = new TableSchema("MES", "ORDERS", [null!], SchemaFingerprint);

        AssertRejected(schema, Report(Resolved(Amount())), MappingResolutionCodes.SchemaMismatch);
    }

    private static JsonObject ValidReportJson() =>
        JsonNode.Parse(JsonSerializer.Serialize(Report(Resolved(Amount())), s_web))!.AsObject();

    private static JsonObject FirstResolution(JsonObject report) =>
        report["columns"]!.AsArray()[0]!.AsObject();

    private static MappingResolutionReport DeserializeReport(JsonObject report) =>
        JsonSerializer.Deserialize<MappingResolutionReport>(report.ToJsonString(), s_web)!;

    private static ColumnSchema Amount() =>
        new("AMOUNT", CanonicalType.Decimal, "NUMBER", true, 18, 4);

    private static ColumnSchema OrderId() =>
        new("ORDER_ID", CanonicalType.Int64, "NUMBER", true, 15, 0);

    private static MappingDecision DecisionFor(
        ColumnSchema column,
        string targetType = TargetDecimal,
        MappingRuleSource ruleSource = MappingRuleSource.NativeMetadata,
        string? confirmationReason = null,
        CanonicalType? targetCanonicalType = CanonicalType.Decimal,
        bool isLossy = false) => new()
    {
        SourceColumn = column.Name,
        NativeType = column.NativeType,
        Precision = column.Precision,
        Scale = column.Scale,
        TargetType = targetType,
        RuleSource = ruleSource,
        IsLossy = isLossy,
        ConfirmationReason = confirmationReason,
        Fingerprint = "decision-fingerprint:" + column.Name,
        TargetCanonicalType = targetCanonicalType
    };

    private static MappingResolution Resolved(
        ColumnSchema column,
        string targetType = TargetDecimal,
        MappingRuleSource ruleSource = MappingRuleSource.NativeMetadata,
        string? confirmationReason = null,
        CanonicalType? targetCanonicalType = CanonicalType.Decimal,
        bool isLossy = false) => new()
    {
        Column = column,
        Status = MappingResolutionStatus.Decided,
        Decision = DecisionFor(column, targetType, ruleSource, confirmationReason, targetCanonicalType, isLossy)
    };

    private static MappingResolutionReport Report(params MappingResolution[] columns) => new()
    {
        Columns = columns,
        SchemaFingerprint = SchemaFingerprint
    };

    private static TableSchema Schema(params ColumnSchema[] columns) =>
        new("MES", "ORDERS", columns, SchemaFingerprint);

    private static void AssertAcceptedByBothGateOverloads(TableSchema schema, MappingResolutionReport report)
    {
        Assert.True(MappingResolutionRules.IsDdlReady(report));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, report));
        var expected = report.Columns.Select(resolution => resolution.Decision!).ToArray();
        Assert.Equal(expected, MappingResolutionRules.RequireDdlDecisions(report));
        Assert.Equal(expected, MappingResolutionRules.RequireDdlDecisions(schema, report));
    }

    private static InvalidOperationException AssertRejected(
        MappingResolutionReport? report,
        string? expectedCode = null,
        string? expectedColumn = null)
    {
        Assert.False(MappingResolutionRules.IsDdlReady(report));
        var error = Assert.Throws<InvalidOperationException>(
            () => MappingResolutionRules.RequireDdlDecisions(report));
        Assert.Contains(MappingResolutionCodes.NotDecided, error.Message);
        Assert.StartsWith(MappingResolutionCodes.NotDecided + ":", error.Message);
        if (expectedCode is not null)
        {
            Assert.Contains(expectedCode, error.Message);
        }

        if (expectedColumn is not null)
        {
            Assert.Contains(expectedColumn, error.Message);
        }

        return error;
    }

    private static InvalidOperationException AssertRejected(
        TableSchema? originalSchema,
        MappingResolutionReport? report,
        string? expectedCode = null,
        string? expectedColumn = null)
    {
        Assert.False(MappingResolutionRules.IsDdlReady(originalSchema, report));
        var error = Assert.Throws<InvalidOperationException>(
            () => MappingResolutionRules.RequireDdlDecisions(originalSchema, report));
        Assert.Contains(MappingResolutionCodes.NotDecided, error.Message);
        Assert.StartsWith(MappingResolutionCodes.NotDecided + ":", error.Message);
        if (expectedCode is not null)
        {
            Assert.Contains(expectedCode, error.Message);
        }

        if (expectedColumn is not null)
        {
            Assert.Contains(expectedColumn, error.Message);
        }

        return error;
    }
}
