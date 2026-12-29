using SurveyCorp.Core.Models;
using SurveyCorp.Core.TimeAccounting;
using Xunit;

namespace SurveyCorp.Core.Tests;

public sealed class ActivitySessionEngineTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void IdleTransition_SplitsActiveIntervalAtIdleBoundary()
    {
        var store = new InMemoryActivityStore();
        var engine = new ActivitySessionEngine(store);

        engine.Apply(new TimelineEvent(TimelineEventKind.TrackingStarted, BaseTime, "code.exe"));
        // User stopped input at 09:04, detected at 09:09 (5 min idle threshold)
        engine.Apply(new TimelineEvent(TimelineEventKind.IdleStarted, BaseTime.AddMinutes(4), null, "idle-check"));
        engine.Apply(new TimelineEvent(TimelineEventKind.IdleEnded, BaseTime.AddMinutes(10), "code.exe"));
        engine.Apply(new TimelineEvent(TimelineEventKind.Shutdown, BaseTime.AddMinutes(15)));

        var intervals = store.AllIntervals;
        Assert.Equal(3, intervals.Count);

        Assert.Equal(ActivityState.Active, intervals[0].State);
        Assert.Equal(240, intervals[0].DurationSeconds, precision: 3);

        Assert.Equal(ActivityState.IdleEstimate, intervals[1].State);
        Assert.Null(intervals[1].AppName);
        Assert.Equal(360, intervals[1].DurationSeconds, precision: 3);

        Assert.Equal(ActivityState.Active, intervals[2].State);
        Assert.Equal(300, intervals[2].DurationSeconds, precision: 3);
    }

    [Fact]
    public void ExcludedApp_DiscardsAppIdentity()
    {
        var store = new InMemoryActivityStore();
        var engine = new ActivitySessionEngine(store, app => string.Equals(app, "Signal", StringComparison.OrdinalIgnoreCase));

        engine.Apply(new TimelineEvent(TimelineEventKind.TrackingStarted, BaseTime, "code.exe"));
        engine.Apply(new TimelineEvent(TimelineEventKind.ForegroundChanged, BaseTime.AddMinutes(2), "signal.exe"));
        engine.Apply(new TimelineEvent(TimelineEventKind.ForegroundChanged, BaseTime.AddMinutes(5), "code.exe"));
        engine.Apply(new TimelineEvent(TimelineEventKind.Shutdown, BaseTime.AddMinutes(7)));

        var excluded = store.AllIntervals.Single(x => x.State == ActivityState.Excluded);
        Assert.Null(excluded.AppName);
        Assert.Equal(180, excluded.DurationSeconds, precision: 3);
    }

    [Fact]
    public void PausePersistsAcrossLockAndSleep()
    {
        var store = new InMemoryActivityStore();
        var engine = new ActivitySessionEngine(store, initialPaused: true);

        engine.Apply(new TimelineEvent(TimelineEventKind.TrackingStarted, BaseTime, "code.exe"));
        engine.Apply(new TimelineEvent(TimelineEventKind.SessionLocked, BaseTime.AddMinutes(2)));
        engine.Apply(new TimelineEvent(TimelineEventKind.SessionUnlocked, BaseTime.AddMinutes(4), "code.exe"));
        engine.Apply(new TimelineEvent(TimelineEventKind.SystemSuspended, BaseTime.AddMinutes(6)));
        engine.Apply(new TimelineEvent(TimelineEventKind.SystemResumed, BaseTime.AddMinutes(10), "code.exe"));
        engine.Apply(new TimelineEvent(TimelineEventKind.Shutdown, BaseTime.AddMinutes(12)));

        Assert.True(engine.IsPaused);
        Assert.DoesNotContain(store.AllIntervals, x => x.State == ActivityState.Active);
        Assert.Equal(3, store.AllIntervals.Count(x => x.State == ActivityState.Paused));
    }

    [Fact]
    public void CrashRecovery_ClosesOpenIntervalAtLastCheckpoint_NotNow()
    {
        var store = new InMemoryActivityStore();
        var engine = new ActivitySessionEngine(store);

        engine.Apply(new TimelineEvent(TimelineEventKind.TrackingStarted, BaseTime, "code.exe"));
        engine.Apply(new TimelineEvent(TimelineEventKind.Checkpoint, BaseTime.AddMinutes(3)));
        // Simulate abrupt crash (no Shutdown event), restart 8 hours later!
        var recovered = engine.RecoverOpenIntervals();

        Assert.Equal(1, recovered);
        var crashed = store.AllIntervals.Single();
        Assert.True(crashed.IsClosed);
        Assert.Equal("crash-recovery", crashed.EvidenceSource);
        Assert.Equal(BaseTime.AddMinutes(3), crashed.EndUtc);

        // When building report at +8h, the overnight gap must be Untracked, NOT Active.
        var report = DayReportBuilder.Build(
            new DateOnly(2026, 12, 29),
            store.AllIntervals,
            nowUtc: BaseTime.AddHours(8),
            timeZone: TimeZoneInfo.Utc);

        Assert.Equal(180, report.ForegroundSeconds, precision: 3);
        Assert.True(report.UntrackedSeconds >= 8 * 3600 - 180);
    }

    [Fact]
    public void OverlappingAndOutOfOrderEvents_DoNotCreateNegativeOrOverlappingIntervals()
    {
        var store = new InMemoryActivityStore();
        var engine = new ActivitySessionEngine(store);

        engine.Apply(new TimelineEvent(TimelineEventKind.TrackingStarted, BaseTime, "code.exe"));
        engine.Apply(new TimelineEvent(TimelineEventKind.ForegroundChanged, BaseTime.AddSeconds(60), "chrome.exe"));
        // Out-of-order earlier event must not corrupt timeline
        engine.Apply(new TimelineEvent(TimelineEventKind.ForegroundChanged, BaseTime.AddSeconds(30), "notepad.exe"));
        engine.Apply(new TimelineEvent(TimelineEventKind.SessionLocked, BaseTime.AddSeconds(60))); // same timestamp
        engine.Apply(new TimelineEvent(TimelineEventKind.Shutdown, BaseTime.AddSeconds(120)));

        foreach (var iv in store.AllIntervals)
        {
            Assert.True(iv.EndUtc >= iv.StartUtc);
        }

        var report = DayReportBuilder.Build(
            new DateOnly(2026, 12, 29),
            store.AllIntervals,
            nowUtc: BaseTime.AddSeconds(120),
            timeZone: TimeZoneInfo.Utc);

        Assert.Equal(report.ElapsedDaySeconds, report.AccountedElapsedSeconds, precision: 3);
    }
}
