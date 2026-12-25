using LetheWake.Tests;

namespace LetheWake.Tests;

/// <summary>
/// W1 fix-03 / 08 frozen private blind scenario catalog. Exact anchors, streams, ranges and
/// counts were fixed before any implementer diff was seen (evidence/08/blind-inputs.private.md,
/// SHA-256 d4b60ea2d123c3f4851be4feddcacc429e7e2c8a7646f176e09a7d64787e7230). Do not rewrite these
/// values to fit an implementation; every case is an independent acceptance input.
/// </summary>
internal static class W1Fix03QBlindCatalog
{
    private static readonly W1Fix03QScenarioSpec[] s_inRun =
    [
        new("P-ALPHA-STABLE", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Range(7422, 8198), W1Fix03QObservation.Range(7422, 8198), true, null),
        new("P-ALPHA-APPEND", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Range(7422, 8198), W1Fix03QObservation.Range(7422, 8364), true, null),
        new("P-BETA-STABLE-PRIOR", W1Fix03QStreams.Beta, true,
            W1Fix03QObservation.Range(17310, 18009), W1Fix03QObservation.Range(17310, 18009), true, null),
        new("P-BETA-APPEND", W1Fix03QStreams.Beta, false,
            W1Fix03QObservation.Range(17310, 17949), W1Fix03QObservation.Range(17310, 18129), true, null),
        new("P-ALPHA-CLEANUP-UNRELATED", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Range(6221, 8431), W1Fix03QObservation.Range(7021, 8446), true, null),
        new("P-ALPHA-CLEANUP-TO-BOUNDARY", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Range(6221, 8431), W1Fix03QObservation.Range(7422, 8446), true, null),
        new("P-BETA-CLEANUP-UNRELATED", W1Fix03QStreams.Beta, false,
            W1Fix03QObservation.Range(16409, 18029), W1Fix03QObservation.Range(17209, 18069), true, null),
        new("P-ALPHA-EMPTY-STABLE", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Empty, W1Fix03QObservation.Empty, true, null),
        new("P-ALPHA-EMPTY-TO-APPEND", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Empty, W1Fix03QObservation.Range(7422, 7450), true, null),
        new("P-ALPHA-STATIC-HIGH-MIN", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Range(7922, 7931), W1Fix03QObservation.Range(7922, 7931), true, null),
        new("P-ALPHA-GAP-FREE-APPEND-LARGE", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Range(7422, 8198), W1Fix03QObservation.Range(7422, 8431), true, null),
        new("N-ALPHA-MAX-SHRINKS-NO-APPEND", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Range(7422, 8431), W1Fix03QObservation.Range(7422, 8300), true, null),
        new("N-ALPHA-SHORTEN-APPEND-EXPLICIT", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Range(7422, 8431), W1Fix03QObservation.Range(8422, 8541), false, "mlog_log_purged_past_boundary"),
        new("N-ALPHA-SHORTEN-APPEND-PRIOR", W1Fix03QStreams.Alpha, true,
            W1Fix03QObservation.Range(7422, 8431), W1Fix03QObservation.Range(8422, 8541), false, "mlog_log_purged_past_boundary"),
        new("N-BETA-SHORTEN-APPEND-EXPLICIT", W1Fix03QStreams.Beta, false,
            W1Fix03QObservation.Range(17310, 18110), W1Fix03QObservation.Range(17975, 18259), false, "mlog_log_purged_past_boundary"),
        new("N-ALPHA-LATE-COMMIT", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Range(7422, 8431), W1Fix03QObservation.Range(7384, 8431), false, "mlog_late_commit_below_boundary"),
        new("N-ALPHA-LATE-COMMIT-AT-ANCHOR", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Range(7422, 8431), W1Fix03QObservation.Range(7421, 8431), false, "mlog_late_commit_below_boundary"),
        new("N-ALPHA-RANGE-UNAVAILABLE", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Range(7422, 8431),
            W1Fix03QObservation.Unavailable(904, "ORA-00904: \"SEQUENCE$$\": invalid identifier"), false, "mlog_coverage_unobservable"),
        new("N-ALPHA-SEQUENCE-COLUMN-LOST", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Range(7422, 8431), W1Fix03QObservation.Range(7422, 8431).WithoutSequenceColumn(), false, "mlog_sequence_column_missing"),
        new("N-ALPHA-PERMISSION-REVOKED", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Range(7422, 8431), W1Fix03QObservation.Range(7422, 8431).WithBoundsError(1031, "ORA-01031: insufficient privileges"), false, "mlog_permission_denied"),
        new("N-ALPHA-PROBE-THROWS", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Range(7422, 8431), W1Fix03QObservation.Range(7422, 8431), false, "mlog_revalidation_probe_failed", true),
        new("N-ALPHA-EMPTY-TO-GAP", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Empty, W1Fix03QObservation.Range(7822, 7931), false, "mlog_coverage_unproven"),
        new("N-ALPHA-GAP-TO-EMPTY", W1Fix03QStreams.Alpha, false,
            W1Fix03QObservation.Range(7422, 8431), W1Fix03QObservation.Empty, false, "mlog_log_purged_past_boundary")
    ];

    public static IReadOnlyList<W1Fix03QScenarioSpec> InRun => s_inRun;

    public static W1Fix03QScenarioSpec GetInRun(string id) =>
        s_inRun.First(spec => string.Equals(spec.Id, id, StringComparison.Ordinal));

    public static W1Fix03QScenarioSpec RestartShortened(bool prior) => new(
        prior ? "R-GAMMA-PRIOR-RESTART" : "R-GAMMA-EXPLICIT-RESTART",
        W1Fix03QStreams.Gamma, prior,
        W1Fix03QObservation.Range(50868, 51755),
        W1Fix03QObservation.Range(51567, 51767),
        false, "mlog_log_purged_past_boundary");

    public static W1Fix03QScenarioSpec RestartCorrectedInitial() => new(
        "R-GAMMA-EXPLICIT-RESTART-CONFIG-CORRECTED",
        W1Fix03QStreams.Gamma, false,
        W1Fix03QObservation.Range(50868, 51755),
        W1Fix03QObservation.Range(51567, 51767),
        false, "mlog_log_purged_past_boundary");

    public static W1Fix03QScenarioSpec RestartRecoverySeed(bool prior) => new(
        prior ? "R-GAMMA-PRIOR-RECOVERED" : "R-GAMMA-EXPLICIT-RECOVERED",
        W1Fix03QStreams.Gamma, prior,
        W1Fix03QObservation.Range(50868, 51755),
        W1Fix03QObservation.Range(51567, 51767),
        false, "mlog_log_purged_past_boundary");
}
