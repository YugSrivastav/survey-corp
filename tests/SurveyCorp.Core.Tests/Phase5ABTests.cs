using SurveyCorp.Core.Health;
using SurveyCorp.Core.Models;
using SurveyCorp.Core.TimeAccounting;
using Xunit;

namespace SurveyCorp.Core.Tests;

public sealed class Phase5ABTests
{
    [Fact]
    public void Accounting_Deterministic600sScenario_Exact6667Coverage()
    {
        var tz = TimeZoneInfo.Utc;
        var date = new DateOnly(2026, 12, 29);
        var t0 = new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);

        // 600s total: 360s eligible Active + 240s Excluded
        var intervals = new List<ActivityInterval>
        {
            new() { Id = 1, StartUtc = t0, EndUtc = t0.AddSeconds(360), State = ActivityState.Active, AppName = "VS Code", IsClosed = true },
            new() { Id = 2, StartUtc = t0.AddSeconds(360), EndUtc = t0.AddSeconds(600), State = ActivityState.Excluded, AppName = null, IsClosed = true },
        };

        // Two 120s observations = 240s classified; remaining 120s stays Unknown
        var obs = new List<ContextObservation>
        {
            new() { Id = 1, IntervalId = 1, StartUtc = t0, EndUtc = t0.AddSeconds(120), AppName = "VS Code", Source = ContextSource.WindowTitle, Category = ActivityCategory.Building, CoarseTopic = "coding", CreatedUtc = t0 },
            new() { Id = 2, IntervalId = 1, StartUtc = t0.AddSeconds(120), EndUtc = t0.AddSeconds(240), AppName = "VS Code", Source = ContextSource.WindowTitle, Category = ActivityCategory.Research, CoarseTopic = "docs", CreatedUtc = t0.AddSeconds(120) },
        };

        var acc = ObservationAccountingService.ReconcileDay(date, tz, intervals, obs, [], t0.AddSeconds(600));

        Assert.Equal(360.0, acc.EligibleSeconds, precision: 3);
        Assert.Equal(240.0, acc.ClassifiedSeconds, precision: 3);
        Assert.Equal(120.0, acc.UnknownSeconds, precision: 3);
        Assert.Equal(acc.EligibleSeconds, acc.ClassifiedSeconds + acc.UnknownSeconds, precision: 3);
        Assert.NotNull(acc.CoverageRatio);
        Assert.Equal(240.0 / 360.0, acc.CoverageRatio!.Value, precision: 4);
        Assert.Equal(66.67, Math.Round(acc.CoverageRatio.Value * 100, 2));
    }

    [Fact]
    public void Accounting_ZeroEligible_ReturnsNullCoverage()
    {
        var t0 = new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);
        var acc = ObservationAccountingService.ReconcileDay(new DateOnly(2026, 12, 29), TimeZoneInfo.Utc, [], [], [], t0);
        Assert.Equal(0, acc.EligibleSeconds);
        Assert.Null(acc.CoverageRatio);
    }

    [Fact]
    public void Accounting_PassiveMedia_ReportedSeparatelyWithoutDoubleCounting()
    {
        var t0 = new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);
        var intervals = new List<ActivityInterval>
        {
            new() { Id = 1, StartUtc = t0, EndUtc = t0.AddSeconds(120), State = ActivityState.Active, AppName = "Chrome", IsClosed = true }
        };
        var obs = new List<ContextObservation>
        {
            new() { Id = 1, IntervalId = 1, StartUtc = t0, EndUtc = t0.AddSeconds(120), AppName = "Chrome", Source = ContextSource.BrowserExtension, Category = ActivityCategory.Learning, CoarseTopic = "lecture", IsPassiveMedia = true, CreatedUtc = t0 }
        };
        var acc = ObservationAccountingService.ReconcileDay(new DateOnly(2026, 12, 29), TimeZoneInfo.Utc, intervals, obs, [], t0.AddSeconds(120));
        Assert.Equal(120.0, acc.PassiveMediaSeconds, precision: 3);
        Assert.Equal(120.0, acc.ClassifiedSeconds, precision: 3);
        Assert.Equal(120.0, acc.LearningSeconds, precision: 3);
    }

    [Fact]
    public void Permissions_DeniedBrowserContext_BlocksTitleAndOcrFallback()
    {
        var settings = new AppSettings
        {
            HasConsented = true,
            EnableRichAppContext = true,
            EnableBrowserContext = true,
            EnableScreenOcr = true,
            ApprovedBrowserSites = ["docs.example"],
            AllowedOcrApps = ["Chrome"]
        };

        var fgBrowser = EffectivePermissionEvaluator.EvaluateForeground(settings, false, false, false, "Chrome");
        Assert.False(fgBrowser.AllowTitleFallback);
        Assert.False(fgBrowser.AllowOcrFallback);

        var priv = EffectivePermissionEvaluator.EvaluateBrowserMessage(settings, false, false, false, "Chrome", true, true, "docs.example");
        Assert.False(priv.Allowed);
        Assert.False(priv.AllowTitleFallback);
        Assert.False(priv.AllowOcrFallback);

        var unapproved = EffectivePermissionEvaluator.EvaluateBrowserMessage(settings, false, false, false, "Chrome", true, false, "secret.example");
        Assert.False(unapproved.Allowed);
        Assert.Equal("site_not_approved", unapproved.ReasonCode);
    }

    [Fact]
    public void Permissions_NewMediaOptInDefaultsOff()
    {
        var defaults = new AppSettings();
        Assert.False(defaults.EnableYouTubeMediaEvents);
        var res = EffectivePermissionEvaluator.EvaluateMediaEvent(
            defaults with { HasConsented = true, EnableBrowserContext = true, ApprovedBrowserSites = ["youtube.com"] },
            false, false, false, "Chrome", true, false, "youtube.com");
        Assert.False(res.Allowed);
        Assert.Equal("media_events_disabled", res.ReasonCode);
    }

    [Fact]
    public void HealthTracker_SanitizesCanaryContent_AndCapsRecentReasons()
    {
        const string canary = "CANARY_SECRET_TITLE_98765";
        var tracker = new TrackingHealthTracker();
        for (var i = 0; i < 30; i++)
        {
            tracker.RecordSourceSignal("chrome", false, $"rejected:{canary}", DateTimeOffset.UtcNow, isError: true);
        }

        var snap = new TrackingHealthSnapshot(
            DateTimeOffset.UtcNow, "today", HealthSourceState.Error, "test",
            null, 0, 0, 0, 0, null, 0, 30,
            [], tracker.GetPipelineCounters(), tracker.GetSummaryMeta().RecentReasons);
        var json = TrackingHealthTracker.BuildRedactedExportJson(snap);

        Assert.DoesNotContain(canary, json);
        Assert.True(snap.RecentReasons.Count <= 20);

        tracker.ResetDiagnostics();
        Assert.Equal(0, tracker.GetPipelineCounters().Received);
        Assert.Empty(tracker.GetSummaryMeta().RecentReasons);
    }

    [Fact]
    public void SelfTest_RunsIsolatedAndNeverFakesLiveBrowserGreen()
    {
        var tracker = new TrackingHealthTracker();
        var settings = new AppSettings { HasConsented = true, EnableBrowserContext = true, ApprovedBrowserSites = ["youtube.com"] };
        var report = LocalSelfTestRunner.Run(settings, tracker, ocrAvailable: false);

        Assert.True(report.OverallPassed);
        var bridge = report.Stages.Single(s => s.StageName == "Live Browser Bridge");
        Assert.Equal(SelfTestOutcome.Unavailable, bridge.Outcome);
    }
}
