using System.IO;
using SurveyCorp.Core.Decisions;
using SurveyCorp.Core.Health;
using SurveyCorp.Core.Models;
using SurveyCorp.Core.Storage;
using SurveyCorp.Core.TimeAccounting;
using Xunit;

namespace SurveyCorp.Core.Tests;

public sealed class Phase5CompleteTests
{
    [Fact]
    public void CloseObservation_TruncatesTrailingSpan_NeverExtendsPastBoundary()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"sc_p5c_close_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            using var store = new SqliteActivityStore(Path.Combine(tmp, "activity.db"));
            store.Initialize();
            var t0 = new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);
            var ivId = store.InsertInterval(new ActivityInterval { StartUtc = t0, EndUtc = t0.AddMinutes(5), State = ActivityState.Active, AppName = "Chrome", IsClosed = true });
            var obsId = store.InsertObservation(new ContextObservation
            {
                IntervalId = ivId, StartUtc = t0, EndUtc = t0.AddSeconds(120), AppName = "Chrome",
                Source = ContextSource.BrowserExtension, Category = ActivityCategory.Learning,
                CoarseTopic = "docs", CreatedUtc = t0
            });

            // User left after 15 seconds -> close observation at t0 + 15s
            store.CloseObservation(obsId, t0.AddSeconds(15));
            var rows = store.GetObservationsOverlapping(t0.AddMinutes(-1), t0.AddMinutes(5));
            Assert.Single(rows);
            Assert.Equal(15.0, (rows[0].EndUtc - rows[0].StartUtc).TotalSeconds, precision: 3);

            // Attempt to close later than current end -> must NOT extend!
            store.CloseObservation(obsId, t0.AddSeconds(90));
            rows = store.GetObservationsOverlapping(t0.AddMinutes(-1), t0.AddMinutes(5));
            Assert.Equal(15.0, (rows[0].EndUtc - rows[0].StartUtc).TotalSeconds, precision: 3);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void DecisionRouter_Enforces20MinuteSustainedDistractionGate()
    {
        var router = new DecisionRouter();
        var settings = new AppSettings { HasConsented = true, DailyReminderCap = 4 };
        var adapt = AdaptiveReminderPolicy.ResetToDefaults(DateTimeOffset.UtcNow);
        var t0 = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

        var early = router.Decide(new DecisionInput(t0, new TimeOnly(12, 0), ActivityCategory.Entertainment, "video", 0.2, false, false, false, false, false, 0, 0, null, true, "test", OffGoalMinutes: 0.5), settings, adapt);
        Assert.Equal(DecisionAction.Silence, early.Action);

        var below = router.Decide(new DecisionInput(t0, new TimeOnly(12, 0), ActivityCategory.Entertainment, "video", 0.2, false, false, false, false, false, 0, 0, null, true, "test", OffGoalMinutes: 19.9), settings, adapt);
        Assert.Equal(DecisionAction.Silence, below.Action);

        var at = router.Decide(new DecisionInput(t0, new TimeOnly(12, 0), ActivityCategory.Entertainment, "video", 0.2, false, false, false, false, false, 0, 0, null, true, "test", OffGoalMinutes: 20.0), settings, adapt);
        Assert.Equal(DecisionAction.Remind, at.Action);
    }

    [Fact]
    public void DeleteAllActivityData_BumpsGeneration_AndBlocksStaleInsert()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"sc_p5c_del_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            using var store = new SqliteActivityStore(Path.Combine(tmp, "activity.db"));
            store.Initialize();
            var genBefore = store.DataGeneration;
            var t0 = DateTimeOffset.UtcNow;
            store.DeleteAllActivityData();
            Assert.True(store.DataGeneration > genBefore);

            // Stale background write using old generation must be dropped (-1)!
            var id = store.InsertObservation(new ContextObservation
            {
                StartUtc = t0, EndUtc = t0.AddSeconds(120), AppName = "Chrome",
                Source = ContextSource.BrowserExtension, Category = ActivityCategory.Entertainment,
                CoarseTopic = "stale", CreatedUtc = t0
            }, expectedGeneration: genBefore);
            Assert.Equal(-1, id);
            Assert.Empty(store.GetObservationsOverlapping(t0.AddHours(-1), t0.AddHours(1)));
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void Corrections_And_Undo_PersistAcrossReopen()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"sc_p5c_corr_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        var db = Path.Combine(tmp, "activity.db");
        try
        {
            var t0 = new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);
            long ivId;
            long corrId;
            using (var store = new SqliteActivityStore(db))
            {
                store.Initialize();
                ivId = store.InsertInterval(new ActivityInterval { StartUtc = t0, EndUtc = t0.AddSeconds(300), State = ActivityState.Active, AppName = "Chrome", IsClosed = true });
                corrId = store.InsertCorrectionReturningId(new IntervalCorrection
                {
                    IntervalId = ivId, CreatedUtc = t0, Label = "Learning",
                    StartUtc = t0, EndUtc = t0.AddSeconds(180),
                    CorrectedCategory = ActivityCategory.Learning, CorrectedTopic = "docs"
                });
            }

            // Reopen DB cleanly and verify partial correction survives restart
            using (var store2 = new SqliteActivityStore(db))
            {
                store2.Initialize();
                var ivs = store2.GetIntervalsOverlapping(t0, t0.AddMinutes(10));
                var corrs = store2.GetActiveCorrectionsOverlapping(t0, t0.AddMinutes(10));
                var acc = ObservationAccountingService.ReconcileDay(new DateOnly(2026, 12, 29), TimeZoneInfo.Utc, ivs, [], corrs, t0.AddSeconds(300));
                Assert.Equal(180.0, acc.LearningSeconds, precision: 3);
                Assert.Equal(120.0, acc.UnknownSeconds, precision: 3);

                // Undo and verify unknown returns to 300s
                store2.UndoCorrection(corrId, t0.AddMinutes(1));
                var corrsAfter = store2.GetActiveCorrectionsOverlapping(t0, t0.AddMinutes(10));
                var acc2 = ObservationAccountingService.ReconcileDay(new DateOnly(2026, 12, 29), TimeZoneInfo.Utc, ivs, [], corrsAfter, t0.AddSeconds(300));
                Assert.Equal(0.0, acc2.LearningSeconds, precision: 3);
                Assert.Equal(300.0, acc2.UnknownSeconds, precision: 3);
            }
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void DayReportBuilder_HandlesDstSpringForwardAndMidnightCleanly()
    {
        // US Eastern DST spring-forward: 2026-03-08 has 23 hours!
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var date = new DateOnly(2026, 3, 8);
        var (ds, de, _, _) = DayReportBuilder.GetLocalDayBounds(date, eastern);
        Assert.Equal(23.0, (de - ds).TotalHours, precision: 3);

        var rep = DayReportBuilder.Build(date, [], de, eastern);
        Assert.Equal(23.0 * 3600.0, rep.ElapsedDaySeconds, precision: 2);
        Assert.Equal(rep.ElapsedDaySeconds, rep.AccountedElapsedSeconds, precision: 2);
    }

    [Fact]
    public void ReconciledAccounting_ExactOnMidnightCrossingInterval()
    {
        var tz = TimeZoneInfo.Utc;
        var day1 = new DateOnly(2026, 12, 28);
        var day2 = new DateOnly(2026, 12, 29);
        var start = new DateTimeOffset(2026, 12, 28, 23, 55, 0, TimeSpan.Zero);
        var end = new DateTimeOffset(2026, 12, 29, 0, 5, 0, TimeSpan.Zero);
        var iv = new ActivityInterval { Id = 1, StartUtc = start, EndUtc = end, State = ActivityState.Active, AppName = "VS Code", IsClosed = true };

        var r1 = DayReportBuilder.Build(day1, [iv], new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero), tz);
        var r2 = DayReportBuilder.Build(day2, [iv], new DateTimeOffset(2026, 12, 29, 1, 0, 0, TimeSpan.Zero), tz);
        Assert.Equal(300.0, r1.ForegroundSeconds, precision: 2);
        Assert.Equal(300.0, r2.ForegroundSeconds, precision: 2);
    }

    [Fact]
    public void DayReportBuilder_OpenFreshInterval_TicksLiveToAsOf_WhileStaleCrashDoesNot()
    {
        var tz = TimeZoneInfo.Utc;
        var day = new DateOnly(2026, 12, 29);
        var start = new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);

        // Open interval last checkpointed at +10s, viewing live at +45s -> MUST show 45s (not frozen at 10s!)
        var fresh = new ActivityInterval { Id = 1, StartUtc = start, EndUtc = start.AddSeconds(10), State = ActivityState.Active, AppName = "SurveyCorp", IsClosed = false };
        var repFresh = DayReportBuilder.Build(day, [fresh], start.AddSeconds(45), tz);
        Assert.Equal(45.0, repFresh.ForegroundSeconds, precision: 2);

        // Open interval last checkpointed 1 hour ago (crash) -> MUST stop at recordedEnd (10s), never fabricate 3600s!
        var repStale = DayReportBuilder.Build(day, [fresh], start.AddHours(1), tz);
        Assert.Equal(10.0, repStale.ForegroundSeconds, precision: 2);
    }
}
