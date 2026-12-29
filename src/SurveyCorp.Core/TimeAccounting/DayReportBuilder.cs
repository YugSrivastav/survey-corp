using SurveyCorp.Core.Models;

namespace SurveyCorp.Core.TimeAccounting;

/// <summary>
/// Builds a fully reconciled TodayReport for a local calendar day from UTC ActivityIntervals.
/// Guarantees every elapsed second is counted exactly once (even across midnight, DST changes,
/// overlapping raw records, or unexplained gaps) and leaves future time blank.
/// </summary>
public static class DayReportBuilder
{
    public static (DateTimeOffset DayStartUtc, DateTimeOffset DayEndUtc, DateTimeOffset DayStartLocal, DateTimeOffset DayEndLocal)
        GetLocalDayBounds(DateOnly localDate, TimeZoneInfo timeZone)
    {
        var startLocalUnspecified = localDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var nextLocalUnspecified = localDate.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);

        var startUtc = ConvertLocalStartToUtc(startLocalUnspecified, timeZone);
        var endUtc = ConvertLocalStartToUtc(nextLocalUnspecified, timeZone);

        var startLocal = TimeZoneInfo.ConvertTime(new DateTimeOffset(startUtc, TimeSpan.Zero), timeZone);
        var endLocal = TimeZoneInfo.ConvertTime(new DateTimeOffset(endUtc, TimeSpan.Zero), timeZone);

        return (new DateTimeOffset(startUtc, TimeSpan.Zero), new DateTimeOffset(endUtc, TimeSpan.Zero), startLocal, endLocal);
    }

    public static TodayReport Build(
        DateOnly localDate,
        IReadOnlyList<ActivityInterval> intervals,
        DateTimeOffset nowUtc,
        TimeZoneInfo? timeZone = null,
        string trackingStatus = "Active")
    {
        var tz = timeZone ?? TimeZoneInfo.Local;
        var (dayStartUtc, dayEndUtc, dayStartLocal, dayEndLocal) = GetLocalDayBounds(localDate, tz);

        var utcNow = nowUtc.ToUniversalTime();
        var asOfUtc = utcNow < dayStartUtc ? dayStartUtc : (utcNow > dayEndUtc ? dayEndUtc : utcNow);
        var asOfLocal = TimeZoneInfo.ConvertTime(asOfUtc, tz);

        var elapsedSeconds = Math.Max(0, (asOfUtc - dayStartUtc).TotalSeconds);
        var futureSeconds = Math.Max(0, (dayEndUtc - asOfUtc).TotalSeconds);

        // Clip intervals to [dayStartUtc, asOfUtc]
        var clipped = new List<(DateTimeOffset Start, DateTimeOffset End, ActivityState State, string? AppName, long Id)>();
        foreach (var iv in intervals)
        {
            var rawStart = iv.StartUtc.ToUniversalTime();
            // For an open live interval (Active/Idle/Paused/Locked/Sleeping), advance smoothly to asOfUtc
            // as long as the last checkpoint is within 180s (so live UI ticks in real time without per-second DB writes,
            // while stale/crashed intervals from hours ago never fabricate elapsed time!).
            DateTimeOffset rawEnd;
            if (iv.IsClosed)
            {
                rawEnd = iv.EndUtc.ToUniversalTime();
            }
            else
            {
                var recordedEnd = iv.EndUtc.ToUniversalTime();
                var staleGap = asOfUtc - recordedEnd;
                rawEnd = (staleGap >= TimeSpan.Zero && staleGap <= TimeSpan.FromSeconds(180))
                    ? asOfUtc
                    : (recordedEnd > asOfUtc ? asOfUtc : recordedEnd);
            }

            if (rawEnd <= rawStart)
            {
                continue;
            }

            var s = rawStart < dayStartUtc ? dayStartUtc : rawStart;
            var e = rawEnd > asOfUtc ? asOfUtc : rawEnd;
            if (e > s)
            {
                var safeApp = iv.State == ActivityState.Active ? iv.AppName : null;
                clipped.Add((s, e, iv.State, safeApp, iv.Id));
            }
        }

        // Build sweep-line boundaries to deduplicate any overlapping intervals cleanly.
        var boundaries = new SortedSet<DateTimeOffset> { dayStartUtc, asOfUtc };
        foreach (var c in clipped)
        {
            boundaries.Add(c.Start);
            boundaries.Add(c.End);
        }

        var rawSegments = new List<TimelineSegment>();
        var sortedBoundaries = boundaries.ToArray();

        for (var i = 0; i < sortedBoundaries.Length - 1; i++)
        {
            var segStart = sortedBoundaries[i];
            var segEnd = sortedBoundaries[i + 1];
            if (segEnd <= segStart)
            {
                continue;
            }

            // Pick the highest-priority covering interval for this atomic slice.
            (DateTimeOffset Start, DateTimeOffset End, ActivityState State, string? AppName, long Id)? winner = null;
            var winnerPriority = -1;

            foreach (var c in clipped)
            {
                if (c.Start <= segStart && c.End >= segEnd)
                {
                    var p = GetPriority(c.State);
                    if (winner is null || p > winnerPriority || (p == winnerPriority && c.Id > winner.Value.Id))
                    {
                        winner = c;
                        winnerPriority = p;
                    }
                }
            }

            var state = winner?.State ?? ActivityState.Untracked;
            var appName = state == ActivityState.Active ? winner?.AppName : null;
            var duration = (segEnd - segStart).TotalSeconds;

            // Coalesce adjacent segments with identical state and app name.
            if (rawSegments.Count > 0 &&
                rawSegments[^1].State == state &&
                string.Equals(rawSegments[^1].AppName, appName, StringComparison.OrdinalIgnoreCase) &&
                rawSegments[^1].EndUtc == segStart)
            {
                var prev = rawSegments[^1];
                rawSegments[^1] = prev with
                {
                    EndUtc = segEnd,
                    EndLocal = TimeZoneInfo.ConvertTime(segEnd, tz),
                    DurationSeconds = prev.DurationSeconds + duration
                };
            }
            else
            {
                rawSegments.Add(new TimelineSegment(
                    StartLocal: TimeZoneInfo.ConvertTime(segStart, tz),
                    EndLocal: TimeZoneInfo.ConvertTime(segEnd, tz),
                    StartUtc: segStart,
                    EndUtc: segEnd,
                    State: state,
                    AppName: appName,
                    DurationSeconds: duration));
            }
        }

        double foreground = 0, idle = 0, paused = 0, locked = 0, sleeping = 0, excluded = 0, untracked = 0;
        var appTotals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        foreach (var seg in rawSegments)
        {
            switch (seg.State)
            {
                case ActivityState.Active:
                    foreground += seg.DurationSeconds;
                    var label = string.IsNullOrWhiteSpace(seg.AppName) ? "Unknown app" : seg.AppName;
                    appTotals[label] = appTotals.GetValueOrDefault(label) + seg.DurationSeconds;
                    break;
                case ActivityState.IdleEstimate:
                    idle += seg.DurationSeconds;
                    break;
                case ActivityState.Paused:
                    paused += seg.DurationSeconds;
                    break;
                case ActivityState.Locked:
                    locked += seg.DurationSeconds;
                    break;
                case ActivityState.Sleeping:
                    sleeping += seg.DurationSeconds;
                    break;
                case ActivityState.Excluded:
                    excluded += seg.DurationSeconds;
                    break;
                default:
                    untracked += seg.DurationSeconds;
                    break;
            }
        }

        var rankedApps = appTotals
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new AppDurationSummary(
                kv.Key,
                kv.Value,
                foreground > 0 ? kv.Value / foreground * 100.0 : 0.0))
            .ToList();

        var isEmpty = clipped.Count == 0;

        return new TodayReport
        {
            LocalDate = localDate,
            DayStartLocal = dayStartLocal,
            DayEndLocal = dayEndLocal,
            AsOfLocal = asOfLocal,
            TrackingStatus = trackingStatus,
            IsEmpty = isEmpty,
            ElapsedDaySeconds = elapsedSeconds,
            FutureSeconds = futureSeconds,
            ForegroundSeconds = foreground,
            IdleEstimateSeconds = idle,
            PausedSeconds = paused,
            LockedSeconds = locked,
            SleepingSeconds = sleeping,
            ExcludedSeconds = excluded,
            UntrackedSeconds = untracked,
            AppDurations = rankedApps,
            Segments = rawSegments
        };
    }

    /// <summary>
    /// Priority ordering ensures non-foreground states never accidentally accrue to Active time
    /// when raw intervals overlap.
    /// </summary>
    private static int GetPriority(ActivityState state) => state switch
    {
        ActivityState.Sleeping => 6,
        ActivityState.Locked => 5,
        ActivityState.Paused => 4,
        ActivityState.Excluded => 3,
        ActivityState.IdleEstimate => 2,
        ActivityState.Active => 1,
        _ => 0
    };

    private static DateTime ConvertLocalStartToUtc(DateTime localUnspecified, TimeZoneInfo tz)
    {
        // Handle DST spring-forward invalid local midnight safely.
        if (tz.IsInvalidTime(localUnspecified))
        {
            var rules = tz.GetAdjustmentRules();
            var adjusted = localUnspecified.AddHours(1);
            if (rules.Length > 0)
            {
                return TimeZoneInfo.ConvertTimeToUtc(adjusted, tz);
            }

            return TimeZoneInfo.ConvertTimeToUtc(adjusted, tz);
        }

        return TimeZoneInfo.ConvertTimeToUtc(localUnspecified, tz);
    }
}
