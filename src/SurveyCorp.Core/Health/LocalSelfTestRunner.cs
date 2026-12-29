using System.Diagnostics;
using System.IO;
using SurveyCorp.Core.Context;
using SurveyCorp.Core.Decisions;
using SurveyCorp.Core.Health;
using SurveyCorp.Core.Models;
using SurveyCorp.Core.Storage;
using SurveyCorp.Core.TimeAccounting;

namespace SurveyCorp.Core.Health;

/// <summary>
/// User-triggered local self-test runner ("Verify now").
/// Separates passive checks of real live connections from isolated synthetic pipeline tests
/// executed in a disposable temp SQLite database. ZERO contamination of personal totals or inbox.
/// </summary>
public static class LocalSelfTestRunner
{
    public static SelfTestReport Run(
        AppSettings settings,
        TrackingHealthTracker liveHealth,
        bool ocrAvailable)
    {
        var stages = new List<SelfTestStageResult>();
        var nowUtc = DateTimeOffset.UtcNow;

        // 1. Passive check: desktop consent
        var sw = Stopwatch.StartNew();
        stages.Add(settings.HasConsented
            ? new("Consent & Settings", SelfTestOutcome.Pass, sw.Elapsed.TotalMilliseconds, "Local opt-in accepted.", string.Empty)
            : new("Consent & Settings", SelfTestOutcome.Skipped, sw.Elapsed.TotalMilliseconds, "Tracking opt-in not yet accepted.", "Accept local tracking opt-in in Consent."));

        // 2. Passive check: browser bridge liveness (never faked with mock!)
        sw.Restart();
        var bridge = liveHealth.GetSourceSnapshot("bridge");
        if (!settings.EnableBrowserContext)
        {
            stages.Add(new("Live Browser Bridge", SelfTestOutcome.Skipped, sw.Elapsed.TotalMilliseconds, "Browser context opt-in is Off.", "Enable Browser Context in Settings to connect Chrome/Edge."));
        }
        else if (bridge.LastAcceptedUtc.HasValue && (nowUtc - bridge.LastAcceptedUtc.Value).TotalSeconds <= 180)
        {
            stages.Add(new("Live Browser Bridge", SelfTestOutcome.Pass, sw.Elapsed.TotalMilliseconds, $"Last accepted {(nowUtc - bridge.LastAcceptedUtc.Value).TotalSeconds:F0}s ago.", string.Empty));
        }
        else
        {
            stages.Add(new("Live Browser Bridge", SelfTestOutcome.Unavailable, sw.Elapsed.TotalMilliseconds, bridge.Seen ? $"No accepted message recently ({bridge.LastReason})." : "Never received a message from extension.", "Install/enable the Survey Corp v2 extension and approve a site."));
        }

        // 3. Passive check: offline OCR availability
        sw.Restart();
        if (!settings.EnableScreenOcr)
            stages.Add(new("Offline OCR", SelfTestOutcome.Skipped, sw.Elapsed.TotalMilliseconds, "OCR opt-in is Off.", "Enable OCR in Settings only if needed."));
        else if (ocrAvailable)
            stages.Add(new("Offline OCR", SelfTestOutcome.Pass, sw.Elapsed.TotalMilliseconds, "Windows.Media.Ocr available locally.", string.Empty));
        else
            stages.Add(new("Offline OCR", SelfTestOutcome.Unavailable, sw.Elapsed.TotalMilliseconds, "Offline OCR unavailable on this system.", "No action required; title/browser signals work without OCR."));

        // 4. Isolated synthetic pipeline test in disposable temp SQLite DB
        var tempDir = Path.Combine(Path.GetTempPath(), $"SurveyCorp_SelfTest_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            var dbPath = Path.Combine(tempDir, "selftest.db");

            sw.Restart();
            using var store = new SqliteActivityStore(dbPath);
            store.Initialize();
            stages.Add(new("Synthetic SQLite Store", SelfTestOutcome.Pass, sw.Elapsed.TotalMilliseconds, "Disposable DB initialized & migrated cleanly.", string.Empty));

            // 5. Permission gate canary (denied browser context must block fallback)
            sw.Restart();
            var denied = EffectivePermissionEvaluator.EvaluateBrowserMessage(
                settings with { HasConsented = true, IsPaused = false, EnableBrowserContext = true, ApprovedBrowserSites = ["docs.example"] },
                false, false, false, "Chrome", true, true, "docs.example");
            var permOk = !denied.Allowed && !denied.AllowTitleFallback && !denied.AllowOcrFallback;
            stages.Add(new("Permission Gate Check", permOk ? SelfTestOutcome.Pass : SelfTestOutcome.Fail, sw.Elapsed.TotalMilliseconds,
                permOk ? "Private browser context blocked with zero fallback." : "Fallback was not blocked!", permOk ? string.Empty : "Review EffectivePermissionEvaluator."));

            // 6. Synthetic classification + commit + accounting reconciliation
            sw.Restart();
            var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);
            var iv = new ActivityInterval
            {
                StartUtc = t0, EndUtc = t0.AddSeconds(600), State = ActivityState.Active, AppName = "VS Code", IsClosed = true
            };
            store.InsertInterval(iv);
            var classifier = new ContextClassifier();
            var cls = classifier.Classify(new ContextSignalInput("VS Code", "unit test verification", ContextSource.WindowTitle, false, true, false, "Ship Phase 5", null), []);
            var obs = new ContextObservation
            {
                IntervalId = 1, StartUtc = t0, EndUtc = t0.AddSeconds(120), AppName = "VS Code",
                Source = ContextSource.WindowTitle, Category = cls.Category, CoarseTopic = cls.CoarseTopic,
                Uncertainty = cls.Uncertainty, IsPassiveMedia = false, EvidenceSummary = cls.EvidenceSummary, CreatedUtc = t0
            };
            var obsId = store.InsertObservation(obs, store.DataGeneration);
            var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t0, TimeZoneInfo.Local).DateTime);
            var acc = ObservationAccountingService.ReconcileDay(localDate, TimeZoneInfo.Local, [iv], [obs], [], t0.AddSeconds(600));
            var accOk = obsId > 0 && Math.Abs((acc.ClassifiedSeconds + acc.UnknownSeconds) - acc.EligibleSeconds) < 0.01 && acc.ClassifiedSeconds > 0;
            stages.Add(new("Pipeline Classify + Reconcile", accOk ? SelfTestOutcome.Pass : SelfTestOutcome.Fail, sw.Elapsed.TotalMilliseconds,
                accOk ? $"Classified {acc.ClassifiedSeconds:F0}s / Eligible {acc.EligibleSeconds:F0}s (cov {acc.CoverageRatio:P0})." : "Reconciliation mismatch!", accOk ? string.Empty : "Inspect ObservationAccountingService."));

            // 7. Decision gate check (no real inbox delivery)
            sw.Restart();
            var router = new DecisionRouter();
            var dec = router.Decide(new DecisionInput(t0, new TimeOnly(12, 0), ActivityCategory.Building, "coding", 0.2, false, false, false, false, false, 10, 0, null, true, "self-test"), settings with { HasConsented = true }, AdaptiveReminderPolicy.ResetToDefaults(t0));
            stages.Add(new("Decision Engine Check", SelfTestOutcome.Pass, sw.Elapsed.TotalMilliseconds, $"Gate evaluated cleanly ({dec.Action}).", string.Empty));
        }
        catch (Exception ex)
        {
            stages.Add(new("Synthetic Pipeline", SelfTestOutcome.Fail, 0, $"Error: {TrackingHealthTracker.SanitizeReason(ex.GetType().Name)}", "Check local temp storage permissions."));
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }

        var passed = stages.All(s => s.Outcome != SelfTestOutcome.Fail);
        return new SelfTestReport(DateTimeOffset.UtcNow, passed, stages);
    }
}
