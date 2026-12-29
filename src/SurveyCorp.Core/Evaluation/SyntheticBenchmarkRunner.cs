using SurveyCorp.Core.Context;
using SurveyCorp.Core.Decisions;
using SurveyCorp.Core.Models;

namespace SurveyCorp.Core.Evaluation;

public sealed record BenchmarkCase(
    string Id,
    string Group,
    ContextSignalInput Signal,
    bool MediaJustEnded,
    bool SwitchedToBuilding,
    bool IsInPlannedBreak,
    bool HasActiveGoal,
    DecisionAction ExpectedAction,
    string Note,
    double OffGoalMinutes = 0.0);

public sealed record BenchmarkReport(
    string Version,
    int TotalCases,
    int Passed,
    int FalseReminders,
    int MissedDistractions,
    int UnnecessaryQuestions,
    int AppropriateSilence,
    IReadOnlyList<string> Failures);

/// <summary>
/// Versioned synthetic evaluation suite kept strictly separate from personal activity data.
/// Tests paired ambiguous cases, planned rest, sparse evidence, reading, and silence rules.
/// </summary>
public static class SyntheticBenchmarkRunner
{
    public const string Version = "v1.0";

    public static IReadOnlyList<BenchmarkCase> GetCoreCases() =>
    [
        new("paired-1a", "same-app-different-meaning",
            new("Google Chrome", "C# async await tutorial crash course", ContextSource.BrowserExtension, IsPassiveMedia: true, ActiveGoalTitle: "Ship portfolio"),
            MediaJustEnded: false, SwitchedToBuilding: false, IsInPlannedBreak: false, HasActiveGoal: true,
            DecisionAction.Silence, "Watching a programming tutorial in peace."),
        new("paired-1b", "same-app-different-meaning",
            new("Google Chrome", "Funny cat meme compilation reaction", ContextSource.BrowserExtension, IsPassiveMedia: true, ActiveGoalTitle: "Ship portfolio"),
            MediaJustEnded: false, SwitchedToBuilding: false, IsInPlannedBreak: false, HasActiveGoal: true,
            DecisionAction.Remind, "Sustained entertainment (25m) during active goal.", OffGoalMinutes: 25.0),
        new("defer-coding", "focused-work",
            new("VS Code", "portfolio index.tsx", ContextSource.WindowTitle, ActiveGoalTitle: "Ship portfolio"),
            MediaJustEnded: true, SwitchedToBuilding: true, IsInPlannedBreak: false, HasActiveGoal: true,
            DecisionAction.Defer, "Defer tutorial follow-up when user moves into editor."),
        new("tutorial-ended", "follow-up",
            new("Google Chrome", "React hooks course lesson 4", ContextSource.BrowserExtension, IsPassiveMedia: true, ActiveGoalTitle: "Ship portfolio"),
            MediaJustEnded: true, SwitchedToBuilding: false, IsInPlannedBreak: false, HasActiveGoal: true,
            DecisionAction.Remind, "Schedule one follow-up when tutorial ends."),
        new("planned-break", "rest",
            new("Google Chrome", "Netflix movie episode 1", ContextSource.BrowserExtension, IsPassiveMedia: true),
            MediaJustEnded: false, SwitchedToBuilding: false, IsInPlannedBreak: true, HasActiveGoal: true,
            DecisionAction.Silence, "Planned rest must stay silent."),
        new("sparse-evidence", "silence",
            new("Google Chrome", "", ContextSource.AppName),
            MediaJustEnded: false, SwitchedToBuilding: false, IsInPlannedBreak: false, HasActiveGoal: true,
            DecisionAction.Silence, "No title/context means appropriate silence."),
        new("ambiguous-media", "clarify",
            new("Google Chrome", "Learn gaming highlights funny tutorial", ContextSource.BrowserExtension, IsPassiveMedia: true),
            MediaJustEnded: false, SwitchedToBuilding: false, IsInPlannedBreak: false, HasActiveGoal: true,
            DecisionAction.Clarify, "Mixed learning + entertainment asks once."),
        new("reading-docs", "reading",
            new("Google Chrome", "MDN API reference documentation", ContextSource.BrowserExtension, IsPassiveMedia: false),
            MediaJustEnded: false, SwitchedToBuilding: false, IsInPlannedBreak: false, HasActiveGoal: true,
            DecisionAction.Silence, "Reading docs silently with no nagging.")
    ];

    public static IReadOnlyList<BenchmarkCase> GetHeldOutCases() =>
    [
        new("ho-private-skip", "privacy",
            new("Google Chrome", "Private browsing checkout bank", ContextSource.BrowserExtension, IsPrivateWindow: true),
            MediaJustEnded: false, SwitchedToBuilding: false, IsInPlannedBreak: false, HasActiveGoal: true,
            DecisionAction.Silence, "Private window skipped completely."),
        new("ho-unapproved-site", "privacy",
            new("Google Chrome", "Random vlog highlights", ContextSource.BrowserExtension, IsApprovedSite: false),
            MediaJustEnded: false, SwitchedToBuilding: false, IsInPlannedBreak: false, HasActiveGoal: true,
            DecisionAction.Silence, "Unapproved site skipped completely."),
        new("ho-build-silence", "focused-work",
            new("Windows Terminal", "dotnet test", ContextSource.WindowTitle),
            MediaJustEnded: false, SwitchedToBuilding: false, IsInPlannedBreak: false, HasActiveGoal: true,
            DecisionAction.Silence, "Stay silent during active terminal work."),
        new("ho-gaming-distraction", "distraction",
            new("Google Chrome", "Twitch esports stream gameplay", ContextSource.BrowserExtension, IsPassiveMedia: true),
            MediaJustEnded: false, SwitchedToBuilding: false, IsInPlannedBreak: false, HasActiveGoal: true,
            DecisionAction.Remind, "Sustained entertainment (25m) during active goal.", OffGoalMinutes: 25.0)
    ];

    public static BenchmarkReport Run(IReadOnlyList<BenchmarkCase> cases)
    {
        var classifier = new ContextClassifier();
        var router = new DecisionRouter();
        var settings = new AppSettings
        {
            QuietHoursStart = new TimeOnly(23, 0),
            QuietHoursEnd = new TimeOnly(6, 0),
            DailyReminderCap = 10
        };
        var adaptation = new AdaptationState { MinCooldownSeconds = 0, TimingDelaySeconds = 120, DailyCap = 10 };
        var now = new DateTimeOffset(2026, 12, 29, 14, 0, 0, TimeSpan.Zero);

        var passed = 0;
        var falseReminders = 0;
        var missedDistractions = 0;
        var unnecessaryQuestions = 0;
        var appropriateSilence = 0;
        var failures = new List<string>();

        foreach (var c in cases)
        {
            var cls = classifier.Classify(c.Signal, []);
            var decision = router.Decide(new DecisionInput(
                NowUtc: now,
                LocalTime: new TimeOnly(14, 0),
                CurrentCategory: cls.Category,
                CoarseTopic: cls.CoarseTopic,
                Uncertainty: cls.Uncertainty,
                IsPassiveMedia: cls.IsPassiveMedia,
                MediaJustEnded: c.MediaJustEnded,
                SwitchedToBuilding: c.SwitchedToBuilding,
                IsInPlannedBreak: c.IsInPlannedBreak,
                IsUserPausedOrLocked: false,
                ContinuousWorkMinutes: 25,
                DeliveredTodayCount: 0,
                LastDeliveredUtc: null,
                HasActiveGoal: c.HasActiveGoal,
                EvidenceSummary: cls.EvidenceSummary,
                OffGoalMinutes: c.OffGoalMinutes), settings, adaptation);

            if (decision.Action == c.ExpectedAction)
            {
                passed++;
                if (c.ExpectedAction == DecisionAction.Silence)
                {
                    appropriateSilence++;
                }
            }
            else
            {
                failures.Add($"{c.Id}: expected {c.ExpectedAction}, got {decision.Action} ({decision.Reason})");
                if (decision.Action == DecisionAction.Remind && c.ExpectedAction != DecisionAction.Remind) falseReminders++;
                if (decision.Action == DecisionAction.Silence && c.ExpectedAction == DecisionAction.Remind) missedDistractions++;
                if (decision.Action == DecisionAction.Clarify && c.ExpectedAction != DecisionAction.Clarify) unnecessaryQuestions++;
            }
        }

        return new BenchmarkReport(Version, cases.Count, passed, falseReminders, missedDistractions, unnecessaryQuestions, appropriateSilence, failures);
    }
}
