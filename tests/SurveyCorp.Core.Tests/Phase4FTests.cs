using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SurveyCorp.Core.Models;
using SurveyCorp.Core.Profile;
using SurveyCorp.Core.Storage;
using SurveyCorp.Core.TimeAccounting;
using Xunit;

namespace SurveyCorp.Core.Tests;

public sealed class Phase4FTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public Phase4FTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "SurveyCorp_P4F_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "activity.db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void RequiredFixture1_TenMinuteAccounting_ExactSecondsAnd70PctCoverage()
    {
        var tz = TimeZoneInfo.Utc;
        var t0 = new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);

        var intervals = new List<ActivityInterval>
        {
            new() { Id = 1, StartUtc = t0, EndUtc = t0.AddMinutes(10), State = ActivityState.Active, AppName = "Chrome", IsClosed = true }
        };

        // 0-3m learning (split into 2m + 1m renewals), 3-7m building (2m + 2m renewals), 7-10m unknown (no sample)
        var observations = new List<ContextObservation>
        {
            new() { Id = 1, IntervalId = 1, StartUtc = t0, EndUtc = t0.AddMinutes(2), Source = ContextSource.BrowserExtension, Category = ActivityCategory.Learning, CoarseTopic = "tutorial", CreatedUtc = t0 },
            new() { Id = 2, IntervalId = 1, StartUtc = t0.AddMinutes(2), EndUtc = t0.AddMinutes(3), Source = ContextSource.BrowserExtension, Category = ActivityCategory.Learning, CoarseTopic = "tutorial", CreatedUtc = t0.AddMinutes(2) },
            // Duplicate overlapping renewal must NOT double-count!
            new() { Id = 3, IntervalId = 1, StartUtc = t0.AddMinutes(2), EndUtc = t0.AddMinutes(3), Source = ContextSource.BrowserExtension, Category = ActivityCategory.Learning, CoarseTopic = "tutorial", CreatedUtc = t0.AddMinutes(2.1) },
            new() { Id = 4, IntervalId = 1, StartUtc = t0.AddMinutes(3), EndUtc = t0.AddMinutes(5), Source = ContextSource.WindowTitle, Category = ActivityCategory.Building, CoarseTopic = "editor", CreatedUtc = t0.AddMinutes(3) },
            new() { Id = 5, IntervalId = 1, StartUtc = t0.AddMinutes(5), EndUtc = t0.AddMinutes(7), Source = ContextSource.WindowTitle, Category = ActivityCategory.Building, CoarseTopic = "editor", CreatedUtc = t0.AddMinutes(5) },
        };

        var acct = ObservationAccountingService.ReconcileDay(new DateOnly(2026, 12, 29), tz, intervals, observations, [], t0.AddMinutes(10));

        Assert.Equal(600, acct.EligibleSeconds, precision: 3);
        Assert.Equal(420, acct.ClassifiedSeconds, precision: 3);
        Assert.Equal(180, acct.UnknownSeconds, precision: 3);
        Assert.Equal(180, acct.LearningSeconds, precision: 3);
        Assert.Equal(240, acct.BuildingSeconds, precision: 3);
        Assert.Equal(0.70, acct.CoverageRatio!.Value, precision: 3);
    }

    [Fact]
    public void RequiredFixture1_LoneStaleSampleStopsAtFreshnessLimit()
    {
        var tz = TimeZoneInfo.Utc;
        var t0 = new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);

        var intervals = new List<ActivityInterval>
        {
            new() { Id = 1, StartUtc = t0, EndUtc = t0.AddMinutes(10), State = ActivityState.Active, AppName = "Chrome", IsClosed = true }
        };
        // Claims 10 minutes without renewal, but BrowserExtension freshness bound is 120s!
        var obs = new List<ContextObservation>
        {
            new() { Id = 1, IntervalId = 1, StartUtc = t0, EndUtc = t0.AddMinutes(10), Source = ContextSource.BrowserExtension, Category = ActivityCategory.Learning, CoarseTopic = "stale", CreatedUtc = t0 }
        };

        var acct = ObservationAccountingService.ReconcileDay(new DateOnly(2026, 12, 29), tz, intervals, obs, [], t0.AddMinutes(10));
        Assert.Equal(120, acct.LearningSeconds, precision: 3);
        Assert.Equal(480, acct.UnknownSeconds, precision: 3);
        Assert.Equal(0.20, acct.CoverageRatio!.Value, precision: 3);
    }

    [Fact]
    public void RequiredFixture2_PartialSubIntervalCorrection_AndUndo()
    {
        var tz = TimeZoneInfo.Utc;
        var t0 = new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);

        var intervals = new List<ActivityInterval>
        {
            new() { Id = 1, StartUtc = t0, EndUtc = t0.AddMinutes(10), State = ActivityState.Active, AppName = "Chrome", IsClosed = true }
        };
        var obs = new List<ContextObservation>
        {
            new() { Id = 1, IntervalId = 1, StartUtc = t0, EndUtc = t0.AddMinutes(2), Source = ContextSource.BrowserExtension, Category = ActivityCategory.Learning, CreatedUtc = t0 },
            new() { Id = 2, IntervalId = 1, StartUtc = t0.AddMinutes(2), EndUtc = t0.AddMinutes(3), Source = ContextSource.BrowserExtension, Category = ActivityCategory.Learning, CreatedUtc = t0.AddMinutes(2) },
            new() { Id = 3, IntervalId = 1, StartUtc = t0.AddMinutes(3), EndUtc = t0.AddMinutes(5), Source = ContextSource.WindowTitle, Category = ActivityCategory.Building, CreatedUtc = t0.AddMinutes(3) },
            new() { Id = 4, IntervalId = 1, StartUtc = t0.AddMinutes(5), EndUtc = t0.AddMinutes(7), Source = ContextSource.WindowTitle, Category = ActivityCategory.Building, CreatedUtc = t0.AddMinutes(5) },
        };

        // Correct ONLY the middle 90 seconds (09:04:15 - 09:05:45) of the 4m build span to Learning!
        var corr = new IntervalCorrection
        {
            Id = 10,
            IntervalId = 1,
            StartUtc = t0.AddSeconds(255),
            EndUtc = t0.AddSeconds(345),
            CorrectedCategory = ActivityCategory.Learning,
            CorrectedTopic = "corrected-learning",
            CreatedUtc = t0.AddMinutes(11),
            IsUndone = false
        };

        var afterCorr = ObservationAccountingService.ReconcileDay(new DateOnly(2026, 12, 29), tz, intervals, obs, [corr], t0.AddMinutes(10));
        Assert.Equal(270, afterCorr.LearningSeconds, precision: 3);
        Assert.Equal(150, afterCorr.BuildingSeconds, precision: 3);
        Assert.Equal(180, afterCorr.UnknownSeconds, precision: 3);

        // Undo restores exact original totals!
        var undone = corr with { IsUndone = true, UndoneUtc = t0.AddMinutes(12) };
        var afterUndo = ObservationAccountingService.ReconcileDay(new DateOnly(2026, 12, 29), tz, intervals, obs, [undone], t0.AddMinutes(10));
        Assert.Equal(180, afterUndo.LearningSeconds, precision: 3);
        Assert.Equal(240, afterUndo.BuildingSeconds, precision: 3);
        Assert.Equal(180, afterUndo.UnknownSeconds, precision: 3);
    }

    [Fact]
    public void MigrationV3_CleanAndRepeatedStartupIdempotent()
    {
        using var store = new SqliteActivityStore(_dbPath);
        store.Initialize();
        store.Initialize(); // idempotent!
        Assert.Equal(3, store.GetSchemaVersion());
    }

    [Fact]
    public void BehavioralProfileReducer_Mute_GoalSwitch_Backoff_Reversal_AndSnapshotBudget()
    {
        var st = BehavioralProfileReducer.CreateInitial("Build portfolio", 60);

        // Day 1: explicit mute must suppress everything
        var (s1, d1) = BehavioralProfileReducer.Step(st, new ProfileDayPacket(
            1, "2026-10-01", "Build portfolio", 60, false, true, 7200, 0, 0, 0, 0, 0.9, 100,
            [new ProfileEventFact("setting", "mute")], []));
        Assert.Equal("silence", d1!.Action);
        Assert.Equal("mute", s1.Policy.Cadence);

        // Day 2: unmute + goal switch increments GoalId and clears stale goal state
        var (s2, _) = BehavioralProfileReducer.Step(s1, new ProfileDayPacket(
            2, "2026-10-02", null, null, false, false, 0, 0, 0, 0, 0, 0.0, 0,
            [new ProfileEventFact("setting", "unmute"), new ProfileEventFact("goal", "Learn Rust")], []));
        Assert.Equal(2, s2.Policy.GoalId);
        Assert.Equal("standard", s2.Policy.Cadence);

        // 2 consecutive negative feedbacks -> reduced cadence
        var (s3, _) = BehavioralProfileReducer.Step(s2, new ProfileDayPacket(3, "2026-10-03", null, null, true, false, 0, 0, 0, 0, 0, 0, 0, [new ProfileEventFact("feedback", "dismiss")], []));
        var (s4, _) = BehavioralProfileReducer.Step(s3, new ProfileDayPacket(4, "2026-10-04", null, null, true, false, 0, 0, 0, 0, 0, 0, 0, [new ProfileEventFact("feedback", "dismiss")], []));
        Assert.Equal("reduced", s4.Policy.Cadence);

        // Fill 35 days and verify snapshot stays WELL under 32 KiB target!
        var cur = s4;
        for (var d = 5; d <= 40; d++)
        {
            (cur, _) = BehavioralProfileReducer.Step(cur, new ProfileDayPacket(
                d, $"2026-10-{Math.Min(28, d % 28 + 1):D2}", null, null, false, false, 1800, 3600, 600, 300, 600, 0.85, 45, [], []));
        }

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(cur);
        Assert.True(jsonBytes.Length < 32 * 1024, $"Snapshot size {jsonBytes.Length} exceeded 32 KiB target!");

        // Measure 500 cached decision steps -> assert sub-millisecond p95!
        var times = new List<double>();
        for (var i = 0; i < 500; i++)
        {
            var sw = Stopwatch.StartNew();
            _ = BehavioralProfileReducer.Step(cur, new ProfileDayPacket(41, "2026-11-10", null, null, false, true, 0, 3600, 0, 0, 0, 0.9, 45, [], []));
            sw.Stop();
            times.Add(sw.Elapsed.TotalMilliseconds);
        }

        times.Sort();
        var p95 = times[(int)(times.Count * 0.95)];
        Assert.True(p95 < 1.0, $"Reducer p95 latency {p95:F3} ms exceeded 1.0 ms target!");
    }

    [Fact]
    public void BehavioralProfileReducer_PrefixInvarianceAndNoTargetMutationOnProposal()
    {
        var st = BehavioralProfileReducer.CreateInitial("Ship app", 60);
        var cur = st;
        for (var d = 1; d <= 6; d++)
        {
            var isOpp = d == 6;
            var (next, dec) = BehavioralProfileReducer.Step(cur, new ProfileDayPacket(
                d, $"2026-10-{d:D2}", d == 1 ? "Ship app" : null, d == 1 ? 60 : null,
                false, isOpp, 7200, 600, 0, 0, 600, 0.90, 20, [], []));
            cur = next;
            if (isOpp)
            {
                Assert.Equal("ask", dec!.Action);
                Assert.Equal(60, dec.Target); // Target NEVER mutated without acceptance!
                Assert.All(dec.Evidence, evDay => Assert.True(evDay <= d));
            }
        }
    }
}
