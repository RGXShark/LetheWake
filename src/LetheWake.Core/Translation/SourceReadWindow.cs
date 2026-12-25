using LetheWake.Contracts;

namespace LetheWake.Core.Translation;

/// <summary>
/// A source time boundary that is proven to be visible. A raw source clock (SYSDATE) is only an
/// observation; it is never by itself a visible commit boundary. The boundary is derived from the
/// source role and measured Data Guard apply lag. Unknown evidence yields an unverified boundary.
/// </summary>
public sealed record SourceTimeBoundary
{
    public DateTime? SafeUpperExclusive { get; init; }
    public string? ReasonCode { get; init; }
    public bool IsVerified => SafeUpperExclusive.HasValue;

    public static SourceTimeBoundary Unknown(string reasonCode) => new() { ReasonCode = reasonCode };
}

/// <summary>
/// Bounded time read facts for a source UpdateTime incremental round. <see cref="SinceInclusive"/>
/// is the (lookback widened) start of the read window; <see cref="UpperExclusive"/> is the proven
/// visible ceiling (null when evidence is unknown). A watermark must never exceed that ceiling.
/// </summary>
public sealed record SourceTimeWindow
{
    public bool IsVerified { get; init; }
    public DateTime SinceInclusive { get; init; }
    public DateTime? UpperExclusive { get; init; }
    public bool ClampedToUpper { get; init; }
    public string? ReasonCode { get; init; }
}

public static class SourceReadWindow
{
    public static DateTime Since(TableSyncConfig table, SyncWatermark? watermark)
    {
        // Database DATETIME/DATE values are wall-clock values. Do not re-interpret them
        // in a potentially different local time zone after restoring a checkpoint.
        var time = watermark?.LastUpdateTime?.DateTime
            ?? throw new InvalidOperationException("initialization_required");
        var ticks = (long)Math.Max(0, table.LookbackSeconds) * TimeSpan.TicksPerSecond;
        var floor = watermark.InitialFloor?.DateTime.Ticks ?? 0;
        return new DateTime(Math.Max(floor, time.Ticks - ticks), DateTimeKind.Unspecified);
    }

    public static IReadOnlyList<SplitSpec> NumericSplits(string column, long minId, long maxId, int desiredSplits)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(desiredSplits);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxId, minId);
        // Both span and the final, exclusive cursor can exceed Int64.MaxValue.
        var span = (Int128)maxId - minId + 1;
        var step = (span + desiredSplits - 1) / desiredSplits;
        var splits = new List<SplitSpec>();
        for (Int128 cursor = minId; cursor <= maxId; cursor += step)
        {
            var end = Int128.Min(maxId, cursor + step - 1);
            splits.Add(new NumericRangeSplit($"pk_{splits.Count:D3}", column, (long)cursor, (long)end));
        }

        return splits;
    }

    /// <summary>
    /// Resolves the proven visible time boundary from source role facts and the observed source
    /// clock. A primary is bounded by its source clock; a physical standby must subtract its
    /// measured apply lag. Unknown role, unknown open mode or an unmeasured standby lag remain
    /// unknown and authorize no advance (fail-closed, never assume SYSDATE is a commit boundary).
    /// </summary>
    public static SourceTimeBoundary ResolveUpperBound(SourceRoleFacts role, DateTime sourceClock)
    {
        ArgumentNullException.ThrowIfNull(role);
        if (role.Role == SourceDatabaseRole.Unknown)
        {
            return SourceTimeBoundary.Unknown("source_role_unknown");
        }

        if (role.OpenMode == SourceOpenMode.Unknown)
        {
            return SourceTimeBoundary.Unknown("source_open_mode_unknown");
        }

        if (role.Role == SourceDatabaseRole.Primary)
        {
            if (role.OpenMode != SourceOpenMode.ReadWrite)
            {
                return SourceTimeBoundary.Unknown("source_open_mode_unverified");
            }

            return new SourceTimeBoundary { SafeUpperExclusive = sourceClock };
        }

        if (role.Role == SourceDatabaseRole.PhysicalStandby)
        {
            if (role.ApplyLag is not { } lag || lag < TimeSpan.Zero)
            {
                return SourceTimeBoundary.Unknown("dg_lag_unverified");
            }

            return new SourceTimeBoundary { SafeUpperExclusive = sourceClock - lag };
        }

        return SourceTimeBoundary.Unknown("source_role_unknown");
    }

    /// <summary>
    /// Builds the bounded time read window for one UpdateTime incremental round. If the source
    /// boundary is not verified the window is marked unverified and the caller must not advance a
    /// watermark past the previous one. An old watermark above the proven boundary is clamped down
    /// to the boundary before the lookback is applied, so delayed rows are re-read.
    /// </summary>
    public static SourceTimeWindow ResolveTimeWindow(
        TableSyncConfig table, SyncWatermark? watermark, SourceRoleFacts role, DateTime sourceClock)
    {
        ArgumentNullException.ThrowIfNull(table);
        var boundary = ResolveUpperBound(role, sourceClock);
        if (watermark?.LastUpdateTime is not { } last)
        {
            throw new InvalidOperationException("initialization_required");
        }

        if (!boundary.IsVerified)
        {
            return new SourceTimeWindow
            {
                IsVerified = false,
                SinceInclusive = Since(table, watermark),
                ReasonCode = boundary.ReasonCode
            };
        }

        var upper = boundary.SafeUpperExclusive!.Value;
        var previous = last.DateTime;
        var clamped = previous > upper;
        var effective = clamped ? upper : previous;
        var floor = watermark.InitialFloor?.DateTime.Ticks ?? 0;
        var ticks = (long)Math.Max(0, table.LookbackSeconds) * TimeSpan.TicksPerSecond;
        return new SourceTimeWindow
        {
            IsVerified = true,
            SinceInclusive = new DateTime(Math.Max(floor, effective.Ticks - ticks), DateTimeKind.Unspecified),
            UpperExclusive = upper,
            ClampedToUpper = clamped
        };
    }

    /// <summary>
    /// Upper-bounds an observed maximum UpdateTime by the proven visible boundary. Future dirty
    /// values (for example 2099-01-01) are capped, never adopted into a watermark. Returns null
    /// when the boundary is unknown: no advance evidence.
    /// </summary>
    public static DateTime? CapObserved(DateTime observedMax, SourceTimeBoundary boundary)
    {
        ArgumentNullException.ThrowIfNull(boundary);
        if (boundary.SafeUpperExclusive is not { } upper)
        {
            return null;
        }

        return observedMax > upper ? upper : observedMax;
    }

    /// <summary>
    /// Combines a previous watermark time and an observed maximum UpdateTime, capped by the
    /// proven visible boundary. Returns null when the boundary is unknown (caller must not advance).
    /// </summary>
    public static DateTime? CapWatermark(DateTime? previous, DateTime? observedMax, SourceTimeBoundary boundary)
    {
        ArgumentNullException.ThrowIfNull(boundary);
        if (boundary.SafeUpperExclusive is not { } upper)
        {
            return null;
        }

        DateTime? candidate = (previous, observedMax) switch
        {
            (DateTime a, DateTime b) => a >= b ? a : b,
            (DateTime a, null) => a,
            (null, DateTime b) => b,
            _ => null
        };
        if (candidate is not { } value)
        {
            return null;
        }

        return value > upper ? upper : value;
    }
}