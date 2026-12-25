using LetheWake.Contracts;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// R2 supplement: the compilable E→F numeric-decision boundary and its DDL gate. The scripted resolver is
/// only a W0 stand-in; it does not implement or promise the real W1 conversion policy.
/// </summary>
public sealed class MappingDecisionResolutionTests
{
    private static readonly IMappingDecisionResolver s_resolver = StubMappingDecisionResolver.Demo();

    [Fact]
    public void Number15_0_IsDecided_ToBigInt_WithNativeMetadata_AndIsDdlReady()
    {
        var column = MappingDecisionResolutionFixtures.Number("ORDER_ID", 15, 0);
        var report = s_resolver.Resolve(Schema(column), null, default);

        var resolution = Assert.Single(report.Columns);
        Assert.Equal(column, resolution.Column);
        Assert.Equal(MappingResolutionStatus.Decided, resolution.Status);
        Assert.NotNull(resolution.Decision);
        Assert.Equal("BIGINT", resolution.Decision!.TargetType);
        Assert.Equal(15, resolution.Decision.Precision);
        Assert.Equal(0, resolution.Decision.Scale);
        Assert.Equal(MappingRuleSource.NativeMetadata, resolution.Decision.RuleSource);
        Assert.False(resolution.Decision.IsLossy);
        Assert.Null(resolution.Candidate);
        Assert.Null(resolution.BlockerCode);
        Assert.True(MappingResolutionRules.IsDdlReady(report));
        Assert.Equal([resolution.Decision], MappingResolutionRules.RequireDdlDecisions(report));
    }

    [Fact]
    public void NullPrecision_Scale20_NeedsConfirmation_CandidateMustNotEnterDdl()
    {
        var column = MappingDecisionResolutionFixtures.Number("LEAK_RATE", null, 20);
        var report = s_resolver.Resolve(Schema(column), null, default);

        var resolution = Assert.Single(report.Columns);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, resolution.Status);
        Assert.Null(resolution.Decision); // MappingDecision.TargetType is required: no placeholder decision exists
        Assert.NotNull(resolution.Candidate);
        Assert.Equal("DECIMAL(38,20)", resolution.Candidate!.TargetType);
        Assert.False(string.IsNullOrWhiteSpace(resolution.Candidate.ConfirmationReason));
        Assert.False(MappingResolutionRules.IsDdlReady(report));
        var error = Assert.Throws<InvalidOperationException>(() => MappingResolutionRules.RequireDdlDecisions(report));
        Assert.Contains(MappingResolutionCodes.NotDecided, error.Message);

        // An override supplied without explicit confirmation is still only a candidate.
        var unconfirmed = s_resolver.Resolve(Schema(column),
            [new MappingOverride { SourceColumn = "LEAK_RATE", TargetType = "DECIMAL(38,20)" }], default);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, Assert.Single(unconfirmed.Columns).Status);

        // Only an explicitly confirmed override becomes the decision and may reach DDL.
        var confirmed = s_resolver.Resolve(Schema(column),
            [new MappingOverride { SourceColumn = "LEAK_RATE", TargetType = "DECIMAL(38,20)", Confirmed = true }], default);
        var decided = Assert.Single(confirmed.Columns);
        Assert.Equal(MappingResolutionStatus.Decided, decided.Status);
        Assert.Equal("DECIMAL(38,20)", decided.Decision!.TargetType);
        Assert.Equal(MappingRuleSource.ExplicitConfig, decided.Decision.RuleSource);
        Assert.Null(decided.Candidate);
        Assert.Equal("DECIMAL(38,20)", Assert.Single(MappingResolutionRules.RequireDdlDecisions(confirmed)).TargetType);
    }

    [Fact]
    public void NullPrecision_NullScale_NeedsConfirmation_NoSilentType()
    {
        var column = MappingDecisionResolutionFixtures.Number("UNCONSTRAINED", null, null);
        var report = s_resolver.Resolve(Schema(column), null, default);

        var resolution = Assert.Single(report.Columns);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, resolution.Status);
        Assert.Null(resolution.Decision);
        Assert.NotNull(resolution.Candidate);
        Assert.Equal("STRING", resolution.Candidate!.TargetType);
        Assert.Null(resolution.Column.Precision);
        Assert.Null(resolution.Column.Scale);
        Assert.False(MappingResolutionRules.IsDdlReady(report));
        Assert.Throws<InvalidOperationException>(() => MappingResolutionRules.RequireDdlDecisions(report));
    }

    [Fact]
    public void NegativeScale_IsCovered_ByAnExplicitDecision()
    {
        var column = MappingDecisionResolutionFixtures.Number("NEG_SCALE", 10, -2);
        var report = s_resolver.Resolve(Schema(column), null, default);

        var resolution = Assert.Single(report.Columns);
        Assert.Equal(MappingResolutionStatus.Decided, resolution.Status);
        Assert.Equal("DECIMAL(12,0)", resolution.Decision!.TargetType);
        Assert.Equal(10, resolution.Decision.Precision);
        Assert.Equal(-2, resolution.Decision.Scale);
        Assert.True(MappingResolutionRules.IsDdlReady(report));
    }

    [Fact]
    public void UnknownNativeType_IsBlocked_AndAllColumnsAreReturnedInOrder()
    {
        var columns = new[]
        {
            MappingDecisionResolutionFixtures.Native("GEOM", "SDO_GEOMETRY"),
            MappingDecisionResolutionFixtures.Number("ORDER_ID", 15, 0),
            MappingDecisionResolutionFixtures.Number("LEAK_RATE", null, 20)
        };
        var report = s_resolver.Resolve(Schema(columns), null, default);

        Assert.Equal(3, report.Columns.Count);
        Assert.Equal(columns, report.Columns.Select(c => c.Column)); // all columns returned, same order/metadata
        Assert.Equal(MappingResolutionStatus.Blocked, report.Columns[0].Status);
        Assert.Equal(MappingResolutionCodes.UnsupportedNativeType, report.Columns[0].BlockerCode);
        Assert.Null(report.Columns[0].Decision);
        Assert.Equal(MappingResolutionStatus.Decided, report.Columns[1].Status);
        Assert.Equal(MappingResolutionStatus.NeedsConfirmation, report.Columns[2].Status);
        Assert.False(MappingResolutionRules.IsDdlReady(report));
        Assert.Throws<InvalidOperationException>(() => MappingResolutionRules.RequireDdlDecisions(report));
    }

    [Fact]
    public void EToF_ConsumptionExample_CompilesAndGatesDdl()
    {
        // E side: ISourceAdapter.DescribeTableAsync returns this raw TableSchema (native metadata only).
        // That same instance is the authoritative original for the DDL gate: the report must never
        // provide, repair, or reorder the expected schema.
        TableSchema schema = Schema(
            MappingDecisionResolutionFixtures.Number("ORDER_ID", 15, 0),
            MappingDecisionResolutionFixtures.Number("LEAK_RATE", null, 20));

        // F side: the mapping component is the only place that parses explicit operator overrides.
        IReadOnlyList<MappingOverride>? overrides = null;
        IMappingDecisionResolver resolver = StubMappingDecisionResolver.Demo(); // W1 real: F-owned resolver
        MappingResolutionReport report = resolver.Resolve(schema, overrides, CancellationToken.None);

        // Downstream (DDL / encoder / fingerprint) only accepts this gate; a Candidate is never a MappingDecision.
        Assert.False(MappingResolutionRules.IsDdlReady(report));
        Assert.False(MappingResolutionRules.IsDdlReady(schema, report));
        Assert.Throws<InvalidOperationException>(() => MappingResolutionRules.RequireDdlDecisions(report));
        Assert.Throws<InvalidOperationException>(() => MappingResolutionRules.RequireDdlDecisions(schema, report));

        var overrideForLeak = new MappingOverride
        {
            SourceColumn = "LEAK_RATE", TargetType = "DECIMAL(38,20)", Confirmed = true
        };
        var decided = resolver.Resolve(schema, [overrideForLeak], CancellationToken.None);
        Assert.True(MappingResolutionRules.IsDdlReady(decided));
        Assert.True(MappingResolutionRules.IsDdlReady(schema, decided));
        IReadOnlyList<MappingDecision> decisions = MappingResolutionRules.RequireDdlDecisions(decided);
        IReadOnlyList<MappingDecision> schemaDecisions = MappingResolutionRules.RequireDdlDecisions(schema, decided);

        Assert.Equal(["BIGINT", "DECIMAL(38,20)"], decisions.Select(d => d.TargetType));
        Assert.Equal(["ORDER_ID", "LEAK_RATE"], decisions.Select(d => d.SourceColumn));
        Assert.Equal(decisions.Select(d => d.TargetType), schemaDecisions.Select(d => d.TargetType));
        Assert.Equal(decisions.Select(d => d.SourceColumn), schemaDecisions.Select(d => d.SourceColumn));
    }

    [Fact]
    public void Resolver_HonoursCancellation_WithoutPartialResult()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            s_resolver.Resolve(Schema(MappingDecisionResolutionFixtures.Number("ORDER_ID", 15, 0)), null, cancelled.Token));
    }

    [Fact]
    public void DdlGate_TreatsUnknownStatusAndMissingDecisionAsNotDecided()
    {
        var column = MappingDecisionResolutionFixtures.Number("COL", 15, 0);
        var unknown = new MappingResolutionReport
        {
            Columns = [new MappingResolution { Column = column, Status = (MappingResolutionStatus)99 }]
        };
        Assert.False(MappingResolutionRules.IsDdlReady(unknown));
        Assert.Throws<InvalidOperationException>(() => MappingResolutionRules.RequireDdlDecisions(unknown));

        var missingDecision = new MappingResolutionReport
        {
            Columns = [new MappingResolution { Column = column, Status = MappingResolutionStatus.Decided }]
        };
        Assert.False(MappingResolutionRules.IsDdlReady(missingDecision));
        Assert.Throws<InvalidOperationException>(() => MappingResolutionRules.RequireDdlDecisions(missingDecision));

        Assert.False(MappingResolutionRules.IsDdlReady(new MappingResolutionReport { Columns = [] }));
    }

    private static TableSchema Schema(params ColumnSchema[] columns) =>
        MappingDecisionResolutionFixtures.Schema(columns);
}
