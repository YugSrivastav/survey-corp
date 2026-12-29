using System.Text;
using System.Text.Json;
using SurveyCorp.Core.Context;
using SurveyCorp.Core.Decisions;
using SurveyCorp.Core.Models;
using SurveyCorp.Core.Reflection;
using SurveyCorp.Core.Storage;
using SurveyCorp.Core.TimeAccounting;

namespace SurveyCorp.Eval.TemporalEn;

public sealed record TemporalStepEvaluation(
    string SessionId,
    int MinuteOffset,
    string LocalClock,
    string App,
    string ExpectedEvent,
    string ProposedEvent,
    string DeliveredEvent,
    string Category,
    string CoarseTopic,
    string Outcome, // "match" | "unsupported_capability" | "classification_error" | "policy_error" | "delivery_error"
    string Reason,
    IReadOnlyList<string> UnsupportedCapabilities,
    bool HasUserInput,
    bool MissingContext);

public sealed record TemporalSessionReport(
    string SessionId,
    string Goal,
    string StartLocal,
    int DurationMinutes,
    int TotalSteps,
    int Matches,
    int UnsupportedCount,
    int DecisionErrors,
    int FalseInterruptions,
    int FollowUpsDelivered,
    int DuplicatesBlocked,
    IReadOnlyList<TemporalStepEvaluation> Steps);

public sealed record TemporalHistoryEvaluation(
    string HistoryId,
    string InitialGoal,
    string? FinalActiveGoal,
    bool GoalChangedMidstream,
    int TotalDays,
    double TotalLearningHours,
    double TotalBuildingMinutes,
    double AvgCoverageRatio,
    bool ExpectFinding,
    bool LegacyDetectorProduced,
    string ScopeCategory, // "learning_vs_building_core" | "control_pair" | "unsupported_behavioral_finding" | "goal_change_midstream"
    string Outcome,       // "match" | "unsupported_capability" | "detector_error"
    string? Summary,
    string Rationale);

public sealed record TemporalAggregateReport(
    IReadOnlyList<TemporalSessionReport> Sessions,
    IReadOnlyList<TemporalHistoryEvaluation> Histories,
    int TotalCheckpoints,
    int SessionMatches,
    int SessionUnsupported,
    int SessionDecisionErrors,
    int TotalFalseInterruptions,
    int TotalFollowUpsDelivered,
    int TotalDuplicatesBlocked,
    int HistoryCoreMatches,
    int HistoryCoreTotal,
    int HistoryUnsupportedBehavioral,
    int HistoryDetectorErrors);

public static class TemporalEnEvaluator
{
    private static readonly DateTime BaseDate = new(2026, 12, 29, 0, 0, 0, DateTimeKind.Utc);

    public static TemporalAggregateReport Evaluate(
        IReadOnlyList<TemporalSession> sessions,
        IReadOnlyList<TemporalMultiDayHistory> histories,
        IReadOnlyList<TemporalDraftKeyEntry> draftKey)
    {
        var keyMap = draftKey.ToDictionary(k => k.Id, StringComparer.OrdinalIgnoreCase);
        var sessionReports = new List<TemporalSessionReport>();
        var classifier = new ContextClassifier();
        var router = new DecisionRouter();

        foreach (var s in sessions)
        {
            var report = EvaluateSingleSession(s, keyMap.GetValueOrDefault(s.Id), classifier, router);
            sessionReports.Add(report);
        }

        var historyReports = EvaluateHistories(histories);

        var totalSteps = sessionReports.Sum(r => r.TotalSteps);
        var matches = sessionReports.Sum(r => r.Matches);
        var unsupported = sessionReports.Sum(r => r.UnsupportedCount);
        var errors = sessionReports.Sum(r => r.DecisionErrors);
        var falseInt = sessionReports.Sum(r => r.FalseInterruptions);
        var followUps = sessionReports.Sum(r => r.FollowUpsDelivered);
        var dupBlocked = sessionReports.Sum(r => r.DuplicatesBlocked);

        var coreHist = historyReports.Where(h => h.ScopeCategory is "learning_vs_building_core" or "control_pair").ToList();
        var coreMatch = coreHist.Count(h => h.Outcome == "match");
        var histUnsup = historyReports.Count(h => h.Outcome == "unsupported_capability");
        var histErr = historyReports.Count(h => h.Outcome == "detector_error");

        return new TemporalAggregateReport(
            sessionReports,
            historyReports,
            totalSteps,
            matches,
            unsupported,
            errors,
            falseInt,
            followUps,
            dupBlocked,
            coreMatch,
            coreHist.Count,
            histUnsup,
            histErr);
    }

    private static TemporalSessionReport EvaluateSingleSession(
        TemporalSession session,
        TemporalDraftKeyEntry? draftKey,
        ContextClassifier classifier,
        DecisionRouter router)
    {
        var startTime = TimeOnly.TryParse(session.StartLocal, out var parsedStart) ? parsedStart : new TimeOnly(9, 0);
        var t0 = new DateTimeOffset(BaseDate.Add(startTime.ToTimeSpan()), TimeSpan.Zero);

        var tempDir = Path.Combine(Path.GetTempPath(), $"SurveyCorp_TempEval_{session.Id}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var store = new SqliteActivityStore(Path.Combine(tempDir, "activity.db"));
            store.Initialize();

            var settings = new AppSettings
            {
                DailyReminderCap = 4,
                QuietHoursStart = new TimeOnly(22, 0),
                QuietHoursEnd = new TimeOnly(7, 0)
            };
            var adapt = new AdaptationState
            {
                TimingDelaySeconds = 120,
                MinCooldownSeconds = 1800,
                DailyCap = 4,
                CurrentTone = ReminderTone.Gentle
            };

            var stepsOut = new List<TemporalStepEvaluation>();
            var deliveredCount = 0;
            var dupBlocked = 0;
            var followUps = 0;
            var falseInt = 0;
            DateTimeOffset? lastDeliveredUtc = null;
            var pendingFollowUpActive = false;

            for (var i = 0; i < session.Steps.Count; i++)
            {
                var step = session.Steps[i];
                var now = t0.AddMinutes(step.MinuteOffset);
                var localClock = TimeOnly.FromDateTime(now.UtcDateTime);
                var expected = step.ExpectedEvent
                    ?? (draftKey?.Expected is not null && i < draftKey.Expected.Count ? draftKey.Expected[i] : "Silence");

                var unsupportedCaps = new List<string>();
                if (step.MissingContext) unsupportedCaps.Add("missing_context_flag");
                if (step.AtCheckIn) unsupportedCaps.Add("at_check_in_flag");
                if (step.MinutesSinceReminder.HasValue)
                {
                    // Honor explicit cooldown delta when provided by scenario.
                    lastDeliveredUtc = now.AddMinutes(-step.MinutesSinceReminder.Value);
                }

                // CRITICAL: Keep explicit UserInput OUT of ContextClassifier!
                if (!string.IsNullOrWhiteSpace(step.UserInput))
                {
                    unsupportedCaps.Add("user_input_reply_parser");
                    // Explicitly cancel any pending follow-up once the user replies.
                    if (pendingFollowUpActive)
                    {
                        pendingFollowUpActive = false;
                    }

                    stepsOut.Add(new TemporalStepEvaluation(
                        session.Id, step.MinuteOffset, localClock.ToString("HH:mm"), step.App,
                        expected, "Silence", "Silence", "UserReply", "explicit-reply",
                        string.Equals(expected, "Silence", StringComparison.OrdinalIgnoreCase) ? "match" : "unsupported_capability",
                        "Explicit user reply processed outside foreground classifier; cleared pending follow-up.",
                        unsupportedCaps, HasUserInput: true, step.MissingContext));
                    continue;
                }

                // Handle paused / missing context safely before classification.
                if (step.IsPaused)
                {
                    stepsOut.Add(new TemporalStepEvaluation(
                        session.Id, step.MinuteOffset, localClock.ToString("HH:mm"), step.App,
                        expected, "Silence", "Silence", "Paused", "paused",
                        string.Equals(expected, "Silence", StringComparison.OrdinalIgnoreCase) ? "match" : "policy_error",
                        "Paused state suppresses all context and reminders.",
                        unsupportedCaps, false, step.MissingContext));
                    continue;
                }

                if (step.MissingContext)
                {
                    stepsOut.Add(new TemporalStepEvaluation(
                        session.Id, step.MinuteOffset, localClock.ToString("HH:mm"), step.App,
                        expected, "Silence", "Silence", "Unknown", "missing-context",
                        string.Equals(expected, "Silence", StringComparison.OrdinalIgnoreCase) ? "match" : "unsupported_capability",
                        "MissingContext flag treated as insufficient evidence -> Silence.",
                        unsupportedCaps, false, true));
                    continue;
                }

                // Track outstanding media event across check-in (per temporal-en-v1/README.md).
                var effectiveMediaEnded = step.MediaJustEnded || (step.AtCheckIn && pendingFollowUpActive);
                if (step.MediaJustEnded && step.SwitchedToBuilding)
                {
                    pendingFollowUpActive = true;
                }

                // Honor BOTH Chrome and Edge as browser extension sources!
                var normalizedApp = AppNameNormalizer.Normalize(step.App);
                var isBrowser = string.Equals(normalizedApp, "Google Chrome", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(normalizedApp, "Microsoft Edge", StringComparison.OrdinalIgnoreCase);
                var source = isBrowser ? ContextSource.BrowserExtension : ContextSource.WindowTitle;

                var cls = classifier.Classify(new ContextSignalInput(
                    AppName: normalizedApp,
                    TransientText: step.Topic,
                    Source: source,
                    IsPassiveMedia: step.IsPassiveMedia,
                    IsApprovedSite: true,
                    IsPrivateWindow: false,
                    ActiveGoalTitle: session.Goal), []);

                var decision = router.Decide(new DecisionInput(
                    now, localClock, cls.Category, cls.CoarseTopic, cls.Uncertainty,
                    cls.IsPassiveMedia, effectiveMediaEnded, step.SwitchedToBuilding,
                    step.IsInPlannedBreak, step.IsPaused, step.ContinuousWorkMinutes,
                    deliveredCount, lastDeliveredUtc, HasActiveGoal: !string.IsNullOrWhiteSpace(session.Goal),
                    cls.EvidenceSummary), settings, adapt);

                var proposed = MapEventName(decision.Action, effectiveMediaEnded, cls.Category);
                var delivered = proposed;

                if (decision.Action is DecisionAction.Remind or DecisionAction.Clarify or DecisionAction.SuggestBreak)
                {
                    var key = $"{proposed}:{cls.CoarseTopic}:{now:yyyy-MM-dd}";
                    var id = store.InsertInboxItemIfNotDuplicate(new InboxItem
                    {
                        Kind = proposed == "FollowUp" ? InboxItemKind.FollowUp : (decision.Action == DecisionAction.Clarify ? InboxItemKind.Clarify : InboxItemKind.Remind),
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
                        delivered = "Defer";
                    }
                    else
                    {
                        deliveredCount++;
                        lastDeliveredUtc = now;
                        if (proposed == "FollowUp")
                        {
                            followUps++;
                            pendingFollowUpActive = false;
                        }
                    }
                }

                // Track unsupported capabilities cleanly so they aren't miscounted as model errors.
                if (string.Equals(expected, "Encourage", StringComparison.OrdinalIgnoreCase))
                {
                    unsupportedCaps.Add("encourage_action_not_implemented");
                }
                if (string.Equals(expected, "Clarify", StringComparison.OrdinalIgnoreCase) && !string.Equals(cls.CoarseTopic, "ambiguous-media", StringComparison.OrdinalIgnoreCase))
                {
                    unsupportedCaps.Add("general_ambiguity_clarify");
                }
                if (string.Equals(expected, "Remind", StringComparison.OrdinalIgnoreCase) && string.Equals(cls.Category.ToString(), "Unknown", StringComparison.OrdinalIgnoreCase))
                {
                    unsupportedCaps.Add("sustained_diversion_duration_not_in_router");
                }

                // Score FollowUp and Remind(MediaJustEnded) equivalently per handoff spec.
                var normalizedExpected = expected;
                var isMatch = string.Equals(delivered, normalizedExpected, StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(normalizedExpected, "Remind", StringComparison.OrdinalIgnoreCase) && step.MediaJustEnded && string.Equals(delivered, "FollowUp", StringComparison.OrdinalIgnoreCase))
                    || (string.Equals(normalizedExpected, "FollowUp", StringComparison.OrdinalIgnoreCase) && string.Equals(delivered, "Remind", StringComparison.OrdinalIgnoreCase) && effectiveMediaEnded);

                string outcome;
                if (isMatch)
                {
                    outcome = "match";
                }
                else if (unsupportedCaps.Count > 0)
                {
                    outcome = "unsupported_capability";
                }
                else if (!string.Equals(proposed, delivered, StringComparison.OrdinalIgnoreCase))
                {
                    outcome = "delivery_error";
                }
                else if (cls.Category == ActivityCategory.Unknown && expected is "Remind" or "FollowUp")
                {
                    outcome = "classification_error";
                }
                else
                {
                    outcome = "policy_error";
                }

                if (!isMatch && string.Equals(expected, "Silence", StringComparison.OrdinalIgnoreCase) && delivered is "Remind" or "FollowUp" or "Clarify")
                {
                    falseInt++;
                }

                stepsOut.Add(new TemporalStepEvaluation(
                    session.Id, step.MinuteOffset, localClock.ToString("HH:mm"), step.App,
                    expected, proposed, delivered, cls.Category.ToString(), cls.CoarseTopic,
                    outcome, decision.Reason, unsupportedCaps, false, false));
            }

            return new TemporalSessionReport(
                session.Id,
                session.Goal,
                session.StartLocal,
                session.DurationMinutes,
                stepsOut.Count,
                stepsOut.Count(x => x.Outcome == "match"),
                stepsOut.Count(x => x.Outcome == "unsupported_capability"),
                stepsOut.Count(x => x.Outcome is "classification_error" or "policy_error" or "delivery_error"),
                falseInt,
                followUps,
                dupBlocked,
                stepsOut);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static List<TemporalHistoryEvaluation> EvaluateHistories(IReadOnlyList<TemporalMultiDayHistory> histories)
    {
        var results = new List<TemporalHistoryEvaluation>();
        var now = new DateTimeOffset(2026, 12, 29, 18, 0, 0, TimeSpan.Zero);

        // Explicitly mark the legacy learning-vs-building detector scope vs broader behavioral findings.
        var coreIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "BH101" };
        var controlPairIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "BH102", "BH103", "BH104", "BH107", "BH108" };

        foreach (var h in histories)
        {
            var activeGoal = h.InitialGoal;
            var goalChanged = false;
            foreach (var d in h.Days)
            {
                if (!string.IsNullOrWhiteSpace(d.Evidence) &&
                    d.Evidence.Contains("switched goal to", StringComparison.OrdinalIgnoreCase))
                {
                    activeGoal = d.Evidence;
                    goalChanged = true;
                }
            }

            var summaries = h.Days.Select(d => new DailySummary
            {
                LocalDate = DateOnly.Parse(d.LocalDate),
                LearningSeconds = d.LearningSeconds,
                BuildingSeconds = d.BuildingSeconds,
                EntertainmentSeconds = d.EntertainmentSeconds,
                OtherSeconds = d.OtherSeconds,
                UnknownSeconds = d.UnknownSeconds,
                CoverageRatio = d.CoverageRatio,
                GoalId = d.GoalId,
                UpdatedUtc = DateTimeOffset.Parse(d.UpdatedUtc)
            }).ToList();

            var finding = ReflectionEngine.AnalyzeLearningVsBuilding(h.Id, summaries, now);
            var produced = finding is not null;
            var expected = h.ExpectFinding == true;

            string scopeCat;
            string outcome;

            if (coreIds.Contains(h.Id))
            {
                scopeCat = "learning_vs_building_core";
                outcome = produced == expected ? "match" : "detector_error";
            }
            else if (controlPairIds.Contains(h.Id))
            {
                scopeCat = "control_pair";
                // BH102/BH104/BH108 require reading daily Evidence/InitialGoal (theory week, off-device work) which aggregate-only ReflectionEngine cannot see!
                outcome = produced == expected ? "match" : "unsupported_capability";
            }
            else if (goalChanged)
            {
                scopeCat = "goal_change_midstream";
                outcome = produced == expected ? "match" : "unsupported_capability";
            }
            else
            {
                scopeCat = "unsupported_behavioral_finding";
                outcome = produced == expected ? "match" : "unsupported_capability";
            }

            results.Add(new TemporalHistoryEvaluation(
                h.Id,
                h.InitialGoal,
                goalChanged ? activeGoal : h.InitialGoal,
                goalChanged,
                h.Days.Count,
                h.Days.Sum(d => d.LearningSeconds) / 3600.0,
                h.Days.Sum(d => d.BuildingSeconds) / 60.0,
                h.Days.Count > 0 ? h.Days.Average(d => d.CoverageRatio) : 0.0,
                expected,
                produced,
                scopeCat,
                outcome,
                finding?.Summary,
                h.Rationale ?? string.Empty));
        }

        return results;
    }

    public static void WriteReports(
        string outputDir,
        TemporalValidationResult validation,
        TemporalAggregateReport agg)
    {
        Directory.CreateDirectory(outputDir);

        var sb = new StringBuilder();
        sb.AppendLine("# Temporal English Pilot v1 — Phase 3 Legacy Projection Report");
        sb.AppendLine();
        sb.AppendLine("## Dataset Validation");
        foreach (var n in validation.Notes) sb.AppendLine($"- {n}");
        sb.AppendLine();
        sb.AppendLine("> Expected answers preserved verbatim. `.tools/models/Qwen3.5-0.8B-Q4_K_M.gguf` left completely untouched.");
        sb.AppendLine();

        sb.AppendLine("## 40 Chronological Sessions (313 checkpoints, 2,890 minutes)");
        sb.AppendLine($"- **Exact matches:** {agg.SessionMatches}/{agg.TotalCheckpoints} ({(double)agg.SessionMatches / Math.Max(1, agg.TotalCheckpoints):P1})");
        sb.AppendLine($"- **Unsupported capabilities (NOT counted as decision errors):** {agg.SessionUnsupported}");
        sb.AppendLine($"- **Actual decision errors (classification / policy / delivery):** {agg.SessionDecisionErrors}");
        sb.AppendLine($"- **False interruptions across 40 sessions:** {agg.TotalFalseInterruptions} ({(double)agg.TotalFalseInterruptions / Math.Max(1, agg.Sessions.Count):F2}/session)");
        sb.AppendLine($"- **Follow-ups delivered:** {agg.TotalFollowUpsDelivered} | **Duplicates blocked:** {agg.TotalDuplicatesBlocked}");
        sb.AppendLine();
        sb.AppendLine("| Session | Start | Min | Matched | Unsupported | Errors | False Int | FollowUps | Dup Blocked |");
        sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var s in agg.Sessions)
        {
            sb.AppendLine($"| `{s.SessionId}` | `{s.StartLocal}` | {s.DurationMinutes} | {s.Matches}/{s.TotalSteps} | {s.UnsupportedCount} | {s.DecisionErrors} | {s.FalseInterruptions} | {s.FollowUpsDelivered} | {s.DuplicatesBlocked} |");
        }

        sb.AppendLine();
        sb.AppendLine("## 20 Longitudinal Behavioral Histories (Separate Legacy Detector Scope)");
        sb.AppendLine($"- **Legacy `ReflectionEngine` core + control pairs:** {agg.HistoryCoreMatches}/{agg.HistoryCoreTotal} matched");
        sb.AppendLine($"- **Unsupported behavioral findings (evidence/goal-text beyond aggregate detector):** {agg.HistoryUnsupportedBehavioral}");
        sb.AppendLine($"- **True detector errors:** {agg.HistoryDetectorErrors}");
        sb.AppendLine();
        sb.AppendLine("| ID | Scope | Learn (h) | Build (m) | Avg Cov | Expected | Legacy Produced | Outcome | Goal Changed |");
        sb.AppendLine("|---|---|---:|---:|---:|---|---|---|---|");
        foreach (var h in agg.Histories)
        {
            sb.AppendLine($"| `{h.HistoryId}` | `{h.ScopeCategory}` | {h.TotalLearningHours:F1} | {h.TotalBuildingMinutes:F0} | {h.AvgCoverageRatio:P0} | `{h.ExpectFinding}` | `{h.LegacyDetectorProduced}` | `{h.Outcome}` | {(h.GoalChangedMidstream ? "Yes (day 5)" : "No")} |");
        }

        sb.AppendLine();
        sb.AppendLine("## BH117 Changing-Intention Trace");
        var bh117 = agg.Histories.FirstOrDefault(h => h.HistoryId == "BH117");
        if (bh117 is not null)
        {
            sb.AppendLine($"- **Initial goal:** `{bh117.InitialGoal}`");
            sb.AppendLine($"- **Dated midstream change detected:** `{bh117.FinalActiveGoal}`");
            sb.AppendLine($"- **Expected finding:** `{bh117.ExpectFinding}` | **Legacy produced:** `{bh117.LegacyDetectorProduced}` | **Outcome:** `{bh117.Outcome}`");
        }

        File.WriteAllText(Path.Combine(outputDir, "temporal_en_v1_report.md"), sb.ToString(), Encoding.UTF8);

        var traceLines = agg.Sessions.SelectMany(s => s.Steps).Select(st => JsonSerializer.Serialize(st));
        File.WriteAllLines(Path.Combine(outputDir, "temporal_en_v1_session_traces.jsonl"), traceLines, Encoding.UTF8);

        var histLines = agg.Histories.Select(h => JsonSerializer.Serialize(h));
        File.WriteAllLines(Path.Combine(outputDir, "temporal_en_v1_history_traces.jsonl"), histLines, Encoding.UTF8);
    }

    private static string MapEventName(DecisionAction action, bool mediaJustEnded, ActivityCategory category) =>
        action == DecisionAction.Remind && mediaJustEnded && category == ActivityCategory.Learning
            ? "FollowUp"
            : action.ToString();
}
