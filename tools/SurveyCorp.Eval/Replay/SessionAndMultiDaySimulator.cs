using SurveyCorp.Core.Context;
using SurveyCorp.Core.Decisions;
using SurveyCorp.Core.Models;
using SurveyCorp.Core.Reflection;
using SurveyCorp.Core.Storage;
using SurveyCorp.Eval.Contracts;

namespace SurveyCorp.Eval.Replay;

public sealed record SessionStep(
    int MinuteOffset,
    string App,
    string Topic,
    bool IsPassiveMedia,
    bool MediaJustEnded,
    bool SwitchedToBuilding,
    bool IsInPlannedBreak,
    bool IsPaused,
    int ContinuousWorkMinutes,
    string ExpectedEvent);

public sealed record SessionScenario(
    string Id,
    string Title,
    string Goal,
    int DurationMinutes,
    IReadOnlyList<SessionStep> Steps);

public sealed record SessionReplayResult(
    string ScenarioId,
    string Title,
    int TotalSteps,
    int DeliveredCount,
    int DeferredCount,
    int SilentCount,
    int DuplicateBlockedCount,
    int MatchesExpected,
    IReadOnlyList<string> TimelineLog);

public sealed record MultiDayScenario(
    string Id,
    string Title,
    IReadOnlyList<DailySummary> Days,
    bool ExpectFinding,
    string Rationale);

public sealed record MultiDayReplayResult(
    string ScenarioId,
    string Title,
    bool ProducedFinding,
    bool ExpectFinding,
    string? Summary,
    string? Evidence,
    bool Passed);

public static class SessionAndMultiDaySimulator
{
    public static IReadOnlyList<SessionScenario> GetFourSessions() =>
    [
        new("S01", "Tutorial -> Coding Deferral -> Break Suggestion", "Ship portfolio website", 120,
        [
            new(0, "Chrome", "React routing tutorial crash course", true, false, false, false, false, 0, "Silence"),
            new(25, "Chrome", "React routing tutorial crash course", true, true, false, false, false, 25, "Remind"),
            new(27, "VS Code", "portfolio index.tsx", false, true, true, false, false, 27, "Defer"),
            new(60, "VS Code", "portfolio styles.css", false, false, false, false, false, 60, "Silence"),
            new(95, "VS Code", "portfolio deploy script", false, false, false, false, false, 95, "SuggestBreak")
        ]),
        new("S02", "Sustained Drift -> Cooldown -> Return to Work", "Fix API pagination bug", 75,
        [
            new(0, "VS Code", "api pagination controller", false, false, false, false, false, 0, "Silence"),
            new(22, "Chrome", "Funny cat meme reaction compilation", true, false, false, false, false, 22, "Remind"),
            new(30, "Chrome", "Funny gaming highlights stream", true, false, false, false, false, 30, "Defer"),
            new(55, "VS Code", "api pagination unit test", false, false, false, false, false, 5, "Silence")
        ]),
        new("S03", "Planned Break & Quiet Paused Period", "Write thesis chapter 2", 60,
        [
            new(0, "Word", "thesis chapter 2 draft", false, false, false, false, false, 0, "Silence"),
            new(20, "Chrome", "Netflix movie episode 3", true, false, false, true, false, 20, "Silence"),
            new(40, "Chrome", "Twitch esports highlights", true, false, false, false, true, 0, "Silence"),
            new(55, "Chrome", "MDN API reference documentation", false, false, false, false, false, 15, "Silence")
        ]),
        new("S04", "Ambiguous Mixed Media & Sparse Evidence", "Learn database indexing", 45,
        [
            new(0, "Chrome", "", false, false, false, false, false, 0, "Silence"),
            new(15, "Chrome", "Learn gaming highlights funny tutorial", true, false, false, false, false, 15, "Clarify"),
            new(30, "Chrome", "Learn gaming highlights funny tutorial", true, false, false, false, false, 30, "Defer")
        ])
    ];

    public static List<SessionReplayResult> ReplaySessions(IReadOnlyList<SessionScenario> scenarios)
    {
        var results = new List<SessionReplayResult>();
        var classifier = new ContextClassifier();
        var router = new DecisionRouter();
        var t0 = new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);

        foreach (var s in scenarios)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"SurveyCorp_EvalSess_{s.Id}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                using var store = new SqliteActivityStore(Path.Combine(tempDir, "activity.db"));
                store.Initialize();

                var settings = new AppSettings { DailyReminderCap = 4, QuietHoursStart = new TimeOnly(22, 0), QuietHoursEnd = new TimeOnly(7, 0) };
                var adapt = new AdaptationState { TimingDelaySeconds = 120, MinCooldownSeconds = 1800, DailyCap = 4, CurrentTone = ReminderTone.Gentle };

                var delivered = 0;
                var deferred = 0;
                var silent = 0;
                var dupBlocked = 0;
                var matches = 0;
                var log = new List<string>();
                DateTimeOffset? lastDelivered = null;

                foreach (var step in s.Steps)
                {
                    var now = t0.AddMinutes(step.MinuteOffset);
                    var cls = classifier.Classify(new ContextSignalInput(
                        step.App, step.Topic,
                        step.App == "Chrome" ? ContextSource.BrowserExtension : ContextSource.WindowTitle,
                        step.IsPassiveMedia, ActiveGoalTitle: s.Goal), []);

                    var decision = router.Decide(new DecisionInput(
                        now, TimeOnly.FromDateTime(now.UtcDateTime),
                        cls.Category, cls.CoarseTopic, cls.Uncertainty,
                        cls.IsPassiveMedia, step.MediaJustEnded, step.SwitchedToBuilding,
                        step.IsInPlannedBreak, step.IsPaused, step.ContinuousWorkMinutes,
                        delivered, lastDelivered, HasActiveGoal: true, cls.EvidenceSummary), settings, adapt);

                    var actionStr = decision.Action.ToString();
                    if (decision.Action is DecisionAction.Remind or DecisionAction.Clarify or DecisionAction.SuggestBreak)
                    {
                        var key = $"{decision.Action}:{cls.CoarseTopic}:{now:yyyy-MM-dd}";
                        var id = store.InsertInboxItemIfNotDuplicate(new InboxItem
                        {
                            Kind = decision.Action == DecisionAction.Clarify ? InboxItemKind.Clarify : InboxItemKind.Remind,
                            State = InboxItemState.Delivered,
                            CreatedUtc = now,
                            EligibleAfterUtc = decision.NextEligibleUtc ?? now,
                            DeliveredUtc = now,
                            ContextKey = key,
                            Title = decision.Title,
                            Message = decision.Message,
                            EvidenceSummary = decision.EvidenceSummary,
                            Uncertainty = decision.Uncertainty
                        });

                        if (id is null)
                        {
                            dupBlocked++;
                            actionStr = "Defer"; // Suppressed duplicate!
                        }
                        else
                        {
                            delivered++;
                            lastDelivered = now;
                        }
                    }
                    else if (decision.Action == DecisionAction.Defer)
                    {
                        deferred++;
                    }
                    else
                    {
                        silent++;
                    }

                    var ok = string.Equals(actionStr, step.ExpectedEvent, StringComparison.OrdinalIgnoreCase);
                    if (ok) matches++;
                    log.Add($"T+{step.MinuteOffset:D2}m [{step.App}] -> {actionStr} (expected {step.ExpectedEvent}) {(ok ? "OK" : "DIFF")} | {decision.Reason}");
                }

                results.Add(new SessionReplayResult(s.Id, s.Title, s.Steps.Count, delivered, deferred, silent, dupBlocked, matches, log));
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        return results;
    }

    public static IReadOnlyList<MultiDayScenario> GetTwoMultiDayHistories()
    {
        var now = new DateTimeOffset(2026, 12, 29, 18, 0, 0, TimeSpan.Zero);
        var start = new DateOnly(2026, 12, 23);

        var imbalanced = Enumerable.Range(0, 7).Select(i => new DailySummary
        {
            LocalDate = start.AddDays(i),
            LearningSeconds = 3 * 3600,
            BuildingSeconds = 90 * 60 / 7.0,
            CoverageRatio = 0.85,
            UpdatedUtc = now
        }).ToList();

        // Contrasting innocent explanation: IDENTICAL totals (21h learning, 90m building) but only 20% coverage (missing offline project work!)
        var sparseInnocent = Enumerable.Range(0, 7).Select(i => new DailySummary
        {
            LocalDate = start.AddDays(i),
            LearningSeconds = 3 * 3600,
            BuildingSeconds = 90 * 60 / 7.0,
            CoverageRatio = 0.20,
            UpdatedUtc = now
        }).ToList();

        return
        [
            new("MD01", "7-Day Learning-vs-Building Imbalance (85% coverage)", imbalanced, ExpectFinding: true,
                "High coverage shows 21h learning vs 90m observed building — ask a grounded question without inferring motives."),
            new("MD02", "Identical Totals, Low Coverage (20% coverage — innocent offline work)", sparseInnocent, ExpectFinding: false,
                "Same 21h/90m totals but 20% coverage means most work may be offline — must suppress broad conclusion.")
        ];
    }

    public static List<MultiDayReplayResult> ReplayMultiDay(IReadOnlyList<MultiDayScenario> scenarios)
    {
        var results = new List<MultiDayReplayResult>();
        var now = new DateTimeOffset(2026, 12, 29, 18, 0, 0, TimeSpan.Zero);
        foreach (var sc in scenarios)
        {
            var finding = ReflectionEngine.AnalyzeLearningVsBuilding(sc.Id, sc.Days, now);
            var produced = finding is not null;
            results.Add(new MultiDayReplayResult(sc.Id, sc.Title, produced, sc.ExpectFinding, finding?.Summary, finding?.EvidenceSummary, produced == sc.ExpectFinding));
        }

        return results;
    }
}
