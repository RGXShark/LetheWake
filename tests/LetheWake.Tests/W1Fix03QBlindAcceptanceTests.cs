using Xunit;

namespace LetheWake.Tests;

public sealed class W1Fix03QBlindAcceptanceTests
{
    public static IEnumerable<object[]> InRunIds() =>
        W1Fix03QBlindCatalog.InRun.Select(spec => new object[] { spec.Id });

    [Theory]
    [MemberData(nameof(InRunIds))]
    public async Task InRunBlindScenario_MatchesFrozenExpectation(string scenarioId)
    {
        var spec = W1Fix03QBlindCatalog.GetInRun(scenarioId);
        var stream = W1Fix03QStreams.Get(spec.StreamKey);
        using var workspace = new W1Fix03QWorkspace(stream.DirPrefix);
        var db = workspace.NewDb("state");
        var run = await W1Fix03QRunner.RunAsync(spec, db);
        W1Fix03QEvidence.Emit(spec.Id, W1Fix03QEvidence.Describe(run));
        W1Fix03QAsserts.AssertInRun(run);
    }
}
