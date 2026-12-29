using SurveyCorp.Core.Models;
using SurveyCorp.Core.Storage;
using SurveyCorp.Core.TimeAccounting;
using Xunit;

namespace SurveyCorp.Core.Tests;

public sealed class DayReportBuilderTests
{
    [Fact]
    public void CrossingMidnight_SlicesIntervalByLocalCalendarDay()
    {
        var tz = TimeZoneInfo.Utc;
        var interval = new ActivityInterval
        {
            Id = 1,
            StartUtc = new DateTimeOffset(2026, 12, 28, 23, 50, 0, TimeSpan.Zero),
            EndUtc = new DateTimeOffset(2026, 12, 29, 0, 15, 0, TimeSpan.Zero),
            State = ActivityState.Active,
            AppName = "VS Code",
            EvidenceSource = "foreground",
            IsClosed = true
        };

        var dec28 = DayReportBuilder.Build(
            new DateOnly(2026, 12, 28),
            [interval],
            nowUtc: new DateTimeOffset(2026, 12, 29, 1, 0, 0, TimeSpan.Zero),
            timeZone: tz);

        var dec29 = DayReportBuilder.Build(
            new DateOnly(2026, 12, 29),
            [interval],
            nowUtc: new DateTimeOffset(2026, 12, 29, 1, 0, 0, TimeSpan.Zero),
            timeZone: tz);

        Assert.Equal(600, dec28.ForegroundSeconds, precision: 3); // 10 min on Dec 28
        Assert.Equal(900, dec29.ForegroundSeconds, precision: 3); // 15 min on Dec 29
        Assert.Equal(86400, dec28.AccountedElapsedSeconds, precision: 3);
        Assert.Equal(3600, dec29.AccountedElapsedSeconds, precision: 3);
    }

    [Fact]
    public void OverlappingRawIntervals_PrioritizeNonForegroundAndCountEachSecondOnce()
    {
        var tz = TimeZoneInfo.Utc;
        var t0 = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);

        var intervals = new List<ActivityInterval>
        {
            new()
            {
                Id = 1,
                StartUtc = t0,
                EndUtc = t0.AddMinutes(10),
                State = ActivityState.Active,
                AppName = "VS Code",
                IsClosed = true
            },
            new()
            {
                Id = 2,
                StartUtc = t0.AddMinutes(4),
                EndUtc = t0.AddMinutes(7),
                State = ActivityState.Locked,
                AppName = null,
                IsClosed = true
            }
        };

        var report = DayReportBuilder.Build(new DateOnly(2026, 12, 29), intervals, t0.AddMinutes(10), tz);

        Assert.Equal(420, report.ForegroundSeconds, precision: 3); // 7 min
        Assert.Equal(180, report.LockedSeconds, precision: 3);     // 3 min
        Assert.Equal(600, report.AccountedElapsedSeconds, precision: 3);
    }

    [Fact]
    public void SqliteStore_PersistsIntervalsCorrectionsAndDeletesCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "SurveyCorpTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "activity.db");
            using var store = new SqliteActivityStore(dbPath);
            store.Initialize();

            var t0 = new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);
            var id = store.InsertInterval(new ActivityInterval
            {
                StartUtc = t0,
                EndUtc = t0.AddMinutes(5),
                State = ActivityState.Active,
                AppName = "Google Chrome",
                EvidenceSource = "foreground",
                IsClosed = true
            });

            store.InsertCorrection(new IntervalCorrection
            {
                IntervalId = id,
                CreatedUtc = t0.AddMinutes(6),
                Label = "tutorial-aligned",
                Note = "Studying C# concurrency"
            });

            var loaded = store.GetIntervalsOverlapping(t0.AddMinutes(-1), t0.AddMinutes(10));
            Assert.Single(loaded);
            Assert.Equal("Google Chrome", loaded[0].AppName);

            var corrections = store.GetCorrectionsForInterval(id);
            Assert.Single(corrections);
            Assert.Equal("tutorial-aligned", corrections[0].Label);

            store.DeleteAllActivityData();
            Assert.Empty(store.GetIntervalsOverlapping(t0.AddMinutes(-1), t0.AddMinutes(10)));
            Assert.Empty(store.GetCorrectionsForInterval(id));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
