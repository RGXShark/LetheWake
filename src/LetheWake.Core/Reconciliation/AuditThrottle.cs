using LetheWake.Contracts;
using LetheWake.Core.Planning;

namespace LetheWake.Core.Reconciliation;

/// <summary>Local backpressure using lease duration as a proxy. This is not the
/// end-to-end source commit to Doris visibility measurement used for acceptance.</summary>
internal sealed class AuditThrottle
{
    private static readonly object s_lock = new();
    private static readonly Queue<double> s_samples = new();
    private readonly double _ceiling;
    private readonly VerificationPolicy _policy;
    private int _delay;

    private readonly string _folder;

    public AuditThrottle(VerificationPolicy policy, string folder)
    {
        _policy = policy;
        _folder = folder;
        _ceiling = RecentP95() * (1 + policy.MaxDelayPercent / 100d);
    }

    internal static void Observe(double ms)
    {
        lock (s_lock)
        {
            if (s_samples.Count >= 128) s_samples.Dequeue();
            s_samples.Enqueue(ms);
        }
    }

    private static double RecentP95()
    {
        lock (s_lock)
        {
            if (s_samples.Count < 10) return 0;
            return s_samples.Order().ElementAt((int)Math.Ceiling(s_samples.Count * .95) - 1);
        }
    }

    public async Task YieldAsync(CancellationToken ct)
    {
        if (!FullAudit.InWindow(_policy, DateTimeOffset.UtcNow))
            throw new InvalidOperationException("audit_outside_window");
        // Wait for a gap between transfers. Bound each wait so continuous traffic
        // can slow a comparison down without starving it indefinitely.
        bool Busy() => ExecutionLease.ActiveTransfers > 0 ||
            Directory.EnumerateFiles(_folder, "writer-*.busy").Any();
        if (Busy())
        {
            for (int i = 0; i < 20 && Busy(); i++)
                await Task.Delay(25, ct);
            _delay = Math.Min(1000, _delay + (_ceiling > 0 && RecentP95() > _ceiling ? 100 : 10));
        }
        else _delay /= 2;
        if (_delay > 0) await Task.Delay(_delay, ct);
    }
}
