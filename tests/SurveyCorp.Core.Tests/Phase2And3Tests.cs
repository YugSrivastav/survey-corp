using Microsoft.Data.Sqlite;
using SurveyCorp.Core.Context;
using SurveyCorp.Core.Decisions;
using SurveyCorp.Core.Evaluation;
using SurveyCorp.Core.Memory;
using SurveyCorp.Core.Models;
using SurveyCorp.Core.Reflection;
using SurveyCorp.Core.Storage;
using SurveyCorp.Core.TimeAccounting;
using Xunit;

namespace SurveyCorp.Core.Tests;

public sealed class Phase2And3Tests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public Phase2And3Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "SurveyCorp_P23_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "activity.db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void Checkpoint1_V1ToV2Migration_PreservesDataAndIsIdempotent()
    {
        // Create a populated v1 database fixture manually.
        using (var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE schema_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE activity_intervals (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    start_utc TEXT NOT NULL,
                    end_utc TEXT NOT NULL,
                    state INTEGER NOT NULL,
                    app_name TEXT NULL,
                    evidence_source TEXT NOT NULL,
                    is_closed INTEGER NOT NULL
                );
                CREATE TABLE interval_corrections (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    interval_id INTEGER NOT NULL,
                    created_utc TEXT NOT NULL,
                    label TEXT NOT NULL,
                    note TEXT NULL
                );
                INSERT INTO schema_meta VALUES ('schema_version', '1');
                INSERT INTO activity_intervals (start_utc, end_utc, state, app_name, evidence_source, is_closed)
                    VALUES ('2026-12-29T08:00:00.0000000Z', '2026-12-29T08:30:00.0000000Z', 0, 'VS Code', 'foreground', 1);
                INSERT INTO interval_corrections (interval_id, created_utc, label, note)
                    VALUES (1, '2026-12-29T08:31:00.0000000Z', 'legacy-note', 'Preserved from v1');
                """;
            cmd.ExecuteNonQuery();
        }

        // Run migration TWICE to verify idempotency.
        using var store = new SqliteActivityStore(_dbPath);
        store.Initialize();
        store.Initialize();

        Assert.Equal(SqliteSchemaMigrator.CurrentVersion, store.GetSchemaVersion());
        var intervals = store.GetIntervalsOverlapping(
            new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
        Assert.Single(intervals);
        Assert.Equal("VS Code", intervals[0].AppName);

        var corrections = store.GetCorrectionsForInterval(intervals[0].Id);
        Assert.Single(corrections);
        Assert.Equal("legacy-note", corrections[0].Label);
    }

    [Fact]
    public void Checkpoint2_ContextClassifier_ThreeContextsInsideBrowserAndEditor_NoRawLeak()
    {
        var classifier = new ContextClassifier();
        var tutorial = classifier.Classify(new("Google Chrome", "https://youtube.com/watch?v=secret123 C# tutorial", ContextSource.BrowserExtension, IsPassiveMedia: true), []);
        var entertainment = classifier.Classify(new("Google Chrome", "Funny cat meme reaction compilation", ContextSource.BrowserExtension, IsPassiveMedia: true), []);
        var editor = classifier.Classify(new("VS Code", "portfolio index.tsx", ContextSource.WindowTitle), []);
        var sensitive = classifier.Classify(new("Google Chrome", "1Password vault password recovery code", ContextSource.WindowTitle), []);
        var unapproved = classifier.Classify(new("Google Chrome", "Secret unapproved page", ContextSource.BrowserExtension, IsApprovedSite: false), []);

        Assert.Equal(ActivityCategory.Learning, tutorial.Category);
        Assert.Equal(ActivityCategory.Entertainment, entertainment.Category);
        Assert.Equal(ActivityCategory.Building, editor.Category);

        // Zero raw URL/query/password leakage in evidence summaries
        Assert.DoesNotContain("secret123", tutorial.EvidenceSummary);
        Assert.DoesNotContain("youtube.com", tutorial.EvidenceSummary);
        Assert.True(sensitive.WasSkippedSensitiveOrDenied);
        Assert.DoesNotContain("1Password", sensitive.EvidenceSummary);
        Assert.True(unapproved.WasSkippedSensitiveOrDenied);
        Assert.DoesNotContain("Secret", unapproved.EvidenceSummary);
    }

    [Fact]
    public void Checkpoint3A_CorrectionAffectsSingleSpan_UndoRestores_DeleteBlocksStaleWorker()
    {
        using var store = new SqliteActivityStore(_dbPath);
        store.Initialize();
        var memory = new MemoryAndCorrectionService(store);
        var tz = TimeZoneInfo.Utc;
        var t0 = new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);

        var ivId = store.InsertInterval(new ActivityInterval
        {
            StartUtc = t0,
            EndUtc = t0.AddMinutes(20),
            State = ActivityState.Active,
            AppName = "Google Chrome",
            EvidenceSource = "foreground",
            IsClosed = true
        });

        var obs1Id = store.InsertObservation(new ContextObservation
        {
            IntervalId = ivId,
            StartUtc = t0,
            EndUtc = t0.AddMinutes(10),
            AppName = "Google Chrome",
            Source = ContextSource.BrowserExtension,
            Category = ActivityCategory.Entertainment,
            CoarseTopic = "video-entertainment",
            Uncertainty = 0.28,
            IsPassiveMedia = true,
            EvidenceSummary = "Entertainment video.",
            CreatedUtc = t0
        });

        store.InsertObservation(new ContextObservation
        {
            IntervalId = ivId,
            StartUtc = t0.AddMinutes(10),
            EndUtc = t0.AddMinutes(20),
            AppName = "Google Chrome",
            Source = ContextSource.BrowserExtension,
            Category = ActivityCategory.Entertainment,
            CoarseTopic = "video-entertainment",
            Uncertainty = 0.28,
            IsPassiveMedia = true,
            EvidenceSummary = "Second entertainment video.",
            CreatedUtc = t0.AddMinutes(10)
        });

        var obsList = store.GetObservationsOverlapping(t0, t0.AddMinutes(20));
        var obs1 = obsList.First(o => o.Id == obs1Id);

        // Correct ONLY the first video to Learning, remembering preference
        var corrId = memory.ApplyCorrection(ivId, obs1, ActivityCategory.Learning, "video-entertainment", rememberPreference: true, note: "Actually a documentary", nowUtc: t0.AddMinutes(21));

        var effective = memory.GetEffectiveObservationsForDay(new DateOnly(2026, 12, 29), tz);
        Assert.Equal(ActivityCategory.Learning, effective[0].Category);
        Assert.Equal(ActivityCategory.Entertainment, effective[1].Category); // Second video untouched!
        Assert.Single(store.GetActivePreferences());

        // Undo correction -> reverts both effective view and preference
        memory.UndoCorrection(corrId, new DateOnly(2026, 12, 29), t0.AddMinutes(22));
        var afterUndo = memory.GetEffectiveObservationsForDay(new DateOnly(2026, 12, 29), tz);
        Assert.Equal(ActivityCategory.Entertainment, afterUndo[0].Category);
        Assert.Empty(store.GetActivePreferences());

        // Phase 1 elapsed time accounting unchanged!
        var report = DayReportBuilder.Build(new DateOnly(2026, 12, 29), store.GetIntervalsOverlapping(t0, t0.AddMinutes(20)), t0.AddMinutes(20), tz);
        Assert.Equal(1200, report.ForegroundSeconds, precision: 3);

        // Generation-epoch guard prevents stale worker from restoring deleted data
        var staleGen = store.DataGeneration;
        store.DeleteAllActivityData();
        var rejectedId = store.InsertObservation(obs1, expectedGeneration: staleGen);
        Assert.Equal(-1, rejectedId);
        Assert.Empty(store.GetObservationsOverlapping(t0, t0.AddMinutes(20)));
    }

    [Fact]
    public void Checkpoint3B_DecisionsAndAdaptation_DeferCoding_ClarifyAmbiguous_BackOffAfterNegativeFeedback()
    {
        var router = new DecisionRouter();
        var settings = new AppSettings { DailyReminderCap = 5, QuietHoursStart = new TimeOnly(23, 0), QuietHoursEnd = new TimeOnly(6, 0) };
        var adapt = new AdaptationState { MinCooldownSeconds = 0, TimingDelaySeconds = 120, DailyCap = 4, CurrentTone = ReminderTone.Gentle };
        var now = new DateTimeOffset(2026, 12, 29, 14, 0, 0, TimeSpan.Zero);

        // Tutorial ended -> delayed follow-up
        var followUp = router.Decide(new(now, new(14, 0), ActivityCategory.Learning, "video-tutorial", 0.25, true, MediaJustEnded: true, SwitchedToBuilding: false, false, false, 15, 0, null, true, "test"), settings, adapt);
        Assert.Equal(DecisionAction.Remind, followUp.Action);
        Assert.Equal(now.AddSeconds(120), followUp.NextEligibleUtc);

        // Switched to coding -> deferred
        var deferred = router.Decide(new(now, new(14, 0), ActivityCategory.Building, "portfolio-dev", 0.2, false, MediaJustEnded: true, SwitchedToBuilding: true, false, false, 15, 0, null, true, "test"), settings, adapt);
        Assert.Equal(DecisionAction.Defer, deferred.Action);

        // Ambiguous -> clarify
        var clarify = router.Decide(new(now, new(14, 0), ActivityCategory.Unknown, "ambiguous-media", 0.72, true, false, false, false, false, 10, 0, null, true, "test"), settings, adapt);
        Assert.Equal(DecisionAction.Clarify, clarify.Action);

        // Repeated negative feedback reduces cap and increases cooldown
        var after1 = AdaptiveReminderPolicy.ApplyFeedback(adapt, "ignored", now);
        var after2 = AdaptiveReminderPolicy.ApplyFeedback(after1, "ignored", now.AddMinutes(5));
        Assert.True(after2.MinCooldownSeconds > adapt.MinCooldownSeconds);
        Assert.True(after2.DailyCap < adapt.DailyCap);

        // Deduplication across restarts
        using var store = new SqliteActivityStore(_dbPath);
        store.Initialize();
        var item = new InboxItem { Kind = InboxItemKind.FollowUp, State = InboxItemState.Pending, CreatedUtc = now, EligibleAfterUtc = now, ContextKey = "followup:tut:2026-12-29", Title = "Check-in", Message = "Done?", EvidenceSummary = "test", Uncertainty = 0.2 };
        Assert.NotNull(store.InsertInboxItemIfNotDuplicate(item));
        Assert.Null(store.InsertInboxItemIfNotDuplicate(item)); // Duplicate rejected!
    }

    [Fact]
    public void Checkpoint3C_Reflection_7DaysLearningVsBuilding_SuppressesSparse_RespectsCancel()
    {
        using var store = new SqliteActivityStore(_dbPath);
        store.Initialize();
        var engine = new ReflectionEngine(store);
        var start = new DateOnly(2026, 12, 23);
        var end = new DateOnly(2026, 12, 29);
        var now = new DateTimeOffset(2026, 12, 29, 18, 0, 0, TimeSpan.Zero);

        // 7 synthetic days: 3h learning/day (21h total) vs ~12.8m building/day (90m total)
        for (var i = 0; i < 7; i++)
        {
            store.UpsertDailySummary(new DailySummary
            {
                LocalDate = start.AddDays(i),
                LearningSeconds = 3 * 3600,
                BuildingSeconds = 90 * 60 / 7.0,
                EntertainmentSeconds = 0,
                OtherSeconds = 0,
                UnknownSeconds = 0,
                CoverageRatio = 0.85,
                UpdatedUtc = now
            });
        }

        // Unplug AC power -> job cancels and checkpoints safely!
        var onBattery = new ResourceSnapshot(IsOnAcPower: false, TimeSpan.FromMinutes(10), 5.0, 4096, false, false, false);
        var cancelledResult = engine.RunBoundedReflection(end, 7, () => onBattery, new AppSettings(), CancellationToken.None, now);
        Assert.Null(cancelledResult);
        Assert.Equal("cancelled", store.GetReflectionJob("2026-12-23..2026-12-29")?.Status);

        // Plug AC power back in -> resumes and finds the grounded learning-vs-building gap!
        var onAc = new ResourceSnapshot(IsOnAcPower: true, TimeSpan.FromMinutes(10), 5.0, 4096, false, false, false);
        var finding = engine.RunBoundedReflection(end, 7, () => onAc, new AppSettings(), CancellationToken.None, now);
        Assert.NotNull(finding);
        Assert.Contains("21.0h", finding!.Summary);
        Assert.Contains("90m", finding.Summary);
        Assert.Equal(7, finding.SampleDays);

        // Sparse evidence suppresses conclusion
        var sparse = new List<DailySummary>
        {
            new() { LocalDate = end, LearningSeconds = 3 * 3600, BuildingSeconds = 0, CoverageRatio = 0.9, UpdatedUtc = now }
        };
        Assert.Null(ReflectionEngine.AnalyzeLearningVsBuilding("sparse", sparse, now));
    }

    [Fact]
    public void Checkpoint3D_SyntheticBenchmark_CoreAndHeldOutPass()
    {
        var coreReport = SyntheticBenchmarkRunner.Run(SyntheticBenchmarkRunner.GetCoreCases());
        Assert.True(coreReport.Passed == coreReport.TotalCases, $"Core failures: {string.Join("; ", coreReport.Failures)}");
        Assert.Equal(0, coreReport.FalseReminders);
        Assert.Equal(0, coreReport.MissedDistractions);
        Assert.Equal(0, coreReport.UnnecessaryQuestions);

        var heldOut = SyntheticBenchmarkRunner.Run(SyntheticBenchmarkRunner.GetHeldOutCases());
        Assert.True(heldOut.Passed == heldOut.TotalCases, $"Held-out failures: {string.Join("; ", heldOut.Failures)}");
    }
}
