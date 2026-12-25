using LetheWake.Contracts;

namespace LetheWake.Core.Recovery;

/// <summary>One batch's read-back observations. It is a pure read: it never writes or adjudicates.</summary>
public sealed record RecoveryBatchSnapshot
{
    public required RecoveryBatchAnchor Anchor { get; init; }
    public BatchEvidenceCommittedState? State { get; init; }
    public long EvidenceVersion { get; init; }
    public IReadOnlyList<BatchEvidence> Evidence { get; init; } = [];
    public IReadOnlyList<BatchEvidence> Legacy { get; init; } = [];
}

/// <summary>Upper bound of one scan invocation. One unit is one batch probe (state + typed query + legacy query).</summary>
public sealed record RecoveryScanBudget
{
    public int MaxQueries { get; init; } = int.MaxValue;
    public static RecoveryScanBudget Unlimited { get; } = new();
    public static RecoveryScanBudget Of(int maxQueries) => new() { MaxQueries = maxQueries };
}

/// <summary>
/// Resumable scan position. Pass it back unchanged to continue where the previous budget ran out.
/// Snapshots are only appended once per anchor, so resuming never double-reads a finished batch.
/// </summary>
public sealed record RecoveryScanCursor
{
    public int NextIndex { get; init; }
    public bool Complete { get; init; }
    public int QueriesUsed { get; init; }
    public int BatchCount { get; init; }
    public IReadOnlyList<RecoveryBatchSnapshot> Snapshots { get; init; } = [];
}

public sealed record RecoveryScanPass
{
    public required RecoveryScanCursor Cursor { get; init; }
    public int QueriesThisPass { get; init; }
    public bool BudgetExhausted { get; init; }
}

/// <summary>
/// Read-only, budgeted and resumable per-batch evidence scanner. It reads every open batch's own
/// stream (never ListByLabelAsync, never a suffix match, never a table row count) and does not stop
/// at the first UNKNOWN: a later batch must still be verified in the same round.
/// </summary>
public sealed class RecoveryBatchScanner
{
    private readonly IBatchEvidenceCommitter _committer;

    public RecoveryBatchScanner(IBatchEvidenceCommitter committer)
    {
        ArgumentNullException.ThrowIfNull(committer);
        _committer = committer;
    }

    public async Task<RecoveryScanPass> ScanAsync(
        IReadOnlyList<RecoveryBatchAnchor> anchors,
        RecoveryScanCursor? resume = null,
        RecoveryScanBudget? budget = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(anchors);

        var previous = resume ?? new RecoveryScanCursor { BatchCount = anchors.Count };
        if (previous.BatchCount != anchors.Count)
        {
            throw new ArgumentException("recovery_scan_cursor_mismatch", nameof(resume));
        }

        if (previous.NextIndex < 0 || previous.NextIndex > anchors.Count ||
            previous.Snapshots.Count != previous.NextIndex)
        {
            throw new ArgumentException("recovery_scan_cursor_invalid", nameof(resume));
        }

        // A resumable cursor belongs to exactly one ordered set: every already-scanned snapshot must
        // be the same anchor as the current list at that position. Otherwise a set change (added,
        // removed, reordered or duplicate labels) would stitch snapshots from two different rounds.
        for (var i = 0; i < previous.NextIndex; i++)
        {
            if (!Equals(previous.Snapshots[i].Anchor, anchors[i]))
            {
                throw new ArgumentException("recovery_scan_cursor_mismatch", nameof(resume));
            }
        }

        var maxQueries = budget?.MaxQueries ?? int.MaxValue;
        if (maxQueries < 0) throw new ArgumentOutOfRangeException(nameof(budget));

        if (previous.Complete || previous.NextIndex == anchors.Count)
        {
            return new RecoveryScanPass
            {
                Cursor = previous with { Complete = true },
                QueriesThisPass = 0,
                BudgetExhausted = false
            };
        }

        var snapshots = previous.Snapshots.ToList();
        var index = previous.NextIndex;
        var used = 0;

        while (index < anchors.Count && used < maxQueries)
        {
            ct.ThrowIfCancellationRequested();
            var anchor = anchors[index];

            var state = await _committer.ReadStateAsync(anchor.Stream, ct).ConfigureAwait(false);
            var evidence = await _committer.QueryAsync(anchor.Query, ct).ConfigureAwait(false);
            var legacy = await _committer.QueryUnversionedLegacyAsync(anchor.Query, ct).ConfigureAwait(false);

            snapshots.Add(new RecoveryBatchSnapshot
            {
                Anchor = anchor,
                State = state,
                EvidenceVersion = state?.Version ?? 0,
                Evidence = evidence,
                Legacy = legacy
            });

            index++;
            used++;
        }

        var cursor = previous with
        {
            NextIndex = index,
            Complete = index >= anchors.Count,
            QueriesUsed = previous.QueriesUsed + used,
            Snapshots = snapshots
        };

        return new RecoveryScanPass
        {
            Cursor = cursor,
            QueriesThisPass = used,
            BudgetExhausted = !cursor.Complete
        };
    }
}
