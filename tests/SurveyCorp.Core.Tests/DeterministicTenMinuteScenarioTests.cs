using SurveyCorp.Core.Models;
using SurveyCorp.Core.TimeAccounting;
using Xunit;

namespace SurveyCorp.Core.Tests;

public sealed class DeterministicTenMinuteScenarioTests
{
    [Fact]
    public void TenMinuteScenario_Editor3_Browser2_Paused1_Asleep4_ReconcilesExactly()
    {
        // Fixed UTC day start: 2026-12-29 00:00:00Z
        var tz = TimeZoneInfo.Utc;
        var t0 = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);

        var store = new InMemoryActivityStore();
        var engine = new ActivitySessionEngine(store);

        // 0:00 - 3:00 -> Editor (VS Code)
        engine.Apply(new TimelineEvent(TimelineEventKind.TrackingStarted, t0, @"C:\Program Files\Code\Code.exe"));
        // 3:00 - 5:00 -> Browser (Google Chrome)
        engine.Apply(new TimelineEvent(TimelineEventKind.ForegroundChanged, t0.AddMinutes(3), "chrome.exe"));
        // 5:00 - 6:00 -> Paused
        engine.Apply(new TimelineEvent(TimelineEventKind.Paused, t0.AddMinutes(5)));
        // 6:00 - 10:00 -> Sleeping
        engine.Apply(new TimelineEvent(TimelineEventKind.SystemSuspended, t0.AddMinutes(6)));
        // Close at 10:00
        engine.Apply(new TimelineEvent(TimelineEventKind.Shutdown, t0.AddMinutes(10)));

        var report = DayReportBuilder.Build(
            new DateOnly(2026, 12, 29),
            store.AllIntervals,
            nowUtc: t0.AddMinutes(10),
            timeZone: tz);

        Assert.Equal(300, report.ForegroundSeconds, precision: 3); // 5 min
        Assert.Equal(0, report.IdleEstimateSeconds, precision: 3);
        Assert.Equal(60, report.PausedSeconds, precision: 3);      // 1 min
        Assert.Equal(240, report.SleepingSeconds, precision: 3);   // 4 min
        Assert.Equal(0, report.LockedSeconds, precision: 3);
        Assert.Equal(0, report.ExcludedSeconds, precision: 3);
        Assert.Equal(0, report.UntrackedSeconds, precision: 3);

        // All 10 elapsed minutes accounted for exactly once.
        Assert.Equal(600, report.ElapsedDaySeconds, precision: 3);
        Assert.Equal(600, report.AccountedElapsedSeconds, precision: 3);
        Assert.Equal(86400 - 600, report.FutureSeconds, precision: 3);

        // Ranked apps: VS Code (3m / 60%), Google Chrome (2m / 40%)
        Assert.Equal(2, report.AppDurations.Count);
        Assert.Equal("VS Code", report.AppDurations[0].AppName);
        Assert.Equal(180, report.AppDurations[0].DurationSeconds, precision: 3);
        Assert.Equal(60, report.AppDurations[0].PercentageOfForeground, precision: 2);

        Assert.Equal("Google Chrome", report.AppDurations[1].AppName);
        Assert.Equal(120, report.AppDurations[1].DurationSeconds, precision: 3);
        Assert.Equal(40, report.AppDurations[1].PercentageOfForeground, precision: 2);
    }
}
