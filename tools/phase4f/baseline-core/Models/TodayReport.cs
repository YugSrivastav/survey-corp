namespace SurveyCorp.Core.Models;

public sealed record AppDurationSummary(
    string AppName,
    double DurationSeconds,
    double PercentageOfForeground);

public sealed record TimelineSegment(
    DateTimeOffset StartLocal,
    DateTimeOffset EndLocal,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    ActivityState State,
    string? AppName,
    double DurationSeconds);

public sealed record TodayReport
{
    public DateOnly LocalDate { get; init; }
    public DateTimeOffset DayStartLocal { get; init; }
    public DateTimeOffset DayEndLocal { get; init; }
    public DateTimeOffset AsOfLocal { get; init; }
    public string TrackingStatus { get; init; } = "Active";
    public bool IsEmpty { get; init; }

    public double ElapsedDaySeconds { get; init; }
    public double FutureSeconds { get; init; }

    /// <summary>
    /// Total foreground Active time outside estimated idle periods.
    /// </summary>
    public double ForegroundSeconds { get; init; }

    /// <summary>
    /// Estimated idle time based on no-input threshold.
    /// </summary>
    public double IdleEstimateSeconds { get; init; }

    public double PausedSeconds { get; init; }
    public double LockedSeconds { get; init; }
    public double SleepingSeconds { get; init; }
    public double ExcludedSeconds { get; init; }
    public double UntrackedSeconds { get; init; }

    public double AccountedElapsedSeconds =>
        ForegroundSeconds +
        IdleEstimateSeconds +
        PausedSeconds +
        LockedSeconds +
        SleepingSeconds +
        ExcludedSeconds +
        UntrackedSeconds;

    public IReadOnlyList<AppDurationSummary> AppDurations { get; init; } = [];
    public IReadOnlyList<TimelineSegment> Segments { get; init; } = [];
}
