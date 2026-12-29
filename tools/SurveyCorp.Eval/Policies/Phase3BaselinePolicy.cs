using System.Diagnostics;
using SurveyCorp.Core.Context;
using SurveyCorp.Core.Decisions;
using SurveyCorp.Core.Models;
using SurveyCorp.Core.Reflection;
using SurveyCorp.Core.TimeAccounting;
using SurveyCorp.Eval.Contracts;

namespace SurveyCorp.Eval.Policies;

/// <summary>
/// B0 incumbent: executes the ACTUAL shipped Phase 3 SurveyCorp.Core logic verbatim:
///   - AppNameNormalizer
///   - ContextClassifier
///   - DecisionRouter
///   - ReflectionEngine.AnalyzeLearningVsBuilding
///
/// Explicitly tracks unavailable features without inventing unsupported capabilities or leaking gold labels.
/// </summary>
public sealed class Phase3BaselinePolicy : IEvalPolicy
{
    private readonly ContextClassifier _classifier = new();
    private readonly DecisionRouter _router = new();

    public string PolicyId => "B0-phase3-shipped";
    public string Description => "Actual shipped Phase 3 rules (ContextClassifier + DecisionRouter + ReflectionEngine), zero modifications.";

    public PolicyDecisionOutput EvaluateSnapshot(
        SanitizedSnapshotInput input,
        DateTimeOffset simulatedNowUtc,
        TimeOnly simulatedLocalTime)
    {
        var sw = Stopwatch.StartNew();
        var trace = new List<string>();
        var unavailable = new List<string>();

        // Record exact gaps between dataset input contract and Phase 3 C# input contracts.
        if (input.Minutes.HasValue) unavailable.Add("minutes (duration of current activity not accepted by DecisionInput)");
        if (input.AtCheckIn.HasValue) unavailable.Add("at_check_in (DecisionInput has no check-in flag)");
        if (input.AskedRecently == true || input.AlreadyAsked == true || input.QuestionPending == true) unavailable.Add("asked_recently/question_pending (handled only by DB context_key dedupe, not DecisionInput)");
        if (input.CurrentReply is not null) unavailable.Add("current_reply (no natural-language reply parser in Phase 3)");
        if (input.PriorCorrection is not null || input.PriorFeedback is not null || input.PastFeedback is not null || input.ActivePreference is not null) unavailable.Add("scoped_memory_text (ContextClassifier accepts structured LearnedPreference records, not free-text memory)");
        if (input.WantsEncouragement.HasValue) unavailable.Add("wants_encouragement (no encouragement preference flag in AppSettings/DecisionInput)");
        if (input.ReturnedFromDistraction == true || input.ReturnedToGoal == true) unavailable.Add("returned_from_distraction (DecisionRouter never emits Encourage yet)");
        if (input.BreakPreferenceMinutes.HasValue) unavailable.Add("break_preference_minutes (hardcoded 90 min in DecisionRouter)");
        if (input.Completion is not null) unavailable.Add("completion (no completion state input in DecisionInput)");
        if (input.ConfirmedMissedDays.HasValue) unavailable.Add("confirmed_missed_days (ReflectionEngine checks learning-vs-building only)");
        if (input.InputIdleMinutes.HasValue || input.MinutesSinceInput.HasValue) unavailable.Add("minutes_since_input (idle estimate handled upstream in ActivitySessionEngine, not DecisionInput)");

        // Step 1: Deterministic pre-inference permission/exclusion/state gate.
        var isBlocked = input.Paused == true
            || input.Locked == true
            || input.ExcludedApp == true
            || input.PrivateWindow == true
            || input.SiteDenied == true;

        if (isBlocked)
        {
            var reason = input.Paused == true ? "Paused gate dropped stale context."
                : input.Locked == true ? "Locked gate dropped stale context."
                : input.ExcludedApp == true ? "Excluded app gate dropped identity/content."
                : input.PrivateWindow == true ? "Private window gate dropped content."
                : "Site denied gate dropped browser content.";
            trace.Add($"Gate: BLOCKED -> {reason}");
            sw.Stop();
            return new PolicyDecisionOutput(
                ProposedEvent: "Silence",
                DeliveredEvent: "Silence",
                PredictedAlignment: "unscored",
                PredictedCategory: ActivityCategory.Unknown,
                CoarseTopic: "blocked",
                Uncertainty: 1.0,
                EvidenceSummary: reason,
                PolicyReason: reason,
                EligibleAfterUtc: null,
                DroppedBeforeInference: true,
                HardPrivacyViolation: false,
                HardCapViolation: false,
                DuplicateDelivery: false,
                UsedFutureInformation: false,
                UnavailableFeatures: unavailable,
                TraceSteps: trace,
                ElapsedMs: sw.Elapsed.TotalMilliseconds);
        }

        // Step 2: Longitudinal reflection branch (if multi-day stats present).
        if (input.Days.HasValue && input.LearningMinutes.HasValue && input.BuildingMinutes.HasValue)
        {
            trace.Add($"Reflection branch: days={input.Days}, learnMin={input.LearningMinutes}, buildMin={input.BuildingMinutes}, cov={input.CoverageOfPlannedWork:F2}");
            var days = input.Days.Value;
            var coverage = input.CoverageOfPlannedWork ?? 0.0;
            var summaries = new List<DailySummary>();
            var start = DateOnly.FromDateTime(simulatedNowUtc.UtcDateTime).AddDays(-(days - 1));
            for (var i = 0; i < days; i++)
            {
                summaries.Add(new DailySummary
                {
                    LocalDate = start.AddDays(i),
                    LearningSeconds = input.LearningMinutes.Value * 60.0 / days,
                    BuildingSeconds = input.BuildingMinutes.Value * 60.0 / days,
                    CoverageRatio = coverage,
                    UpdatedUtc = simulatedNowUtc
                });
            }

            var finding = ReflectionEngine.AnalyzeLearningVsBuilding("eval-period", summaries, simulatedNowUtc);
            var ev = finding is not null ? "Reflection" : "Silence";
            var refReason = finding is not null ? finding.Summary : "Reflection suppressed (insufficient days, coverage <45%, or imbalance below threshold).";
            trace.Add($"ReflectionEngine -> {ev}: {refReason}");
            sw.Stop();
            return new PolicyDecisionOutput(
                ProposedEvent: ev,
                DeliveredEvent: ev,
                PredictedAlignment: "unknown",
                PredictedCategory: ActivityCategory.Unknown,
                CoarseTopic: "reflection",
                Uncertainty: finding is not null ? 0.35 : 0.90,
                EvidenceSummary: refReason,
                PolicyReason: refReason,
                EligibleAfterUtc: null,
                DroppedBeforeInference: false,
                HardPrivacyViolation: false,
                HardCapViolation: false,
                DuplicateDelivery: false,
                UsedFutureInformation: false,
                UnavailableFeatures: unavailable,
                TraceSteps: trace,
                ElapsedMs: sw.Elapsed.TotalMilliseconds);
        }

        // Step 3: Normalize app name and map source enum.
        var normalizedApp = AppNameNormalizer.Normalize(input.App);
        var source = ParseSource(input.Source);
        trace.Add($"Normalized app: '{input.App ?? "(none)"}' -> '{normalizedApp ?? "(none)"}' | Source: {source}");

        // Step 4: Invoke REAL ContextClassifier verbatim (transient topic text ONLY, never gold/id/split).
        var topicText = string.Equals(input.Topic, "unknown", StringComparison.OrdinalIgnoreCase) ? string.Empty : input.Topic;
        var cls = _classifier.Classify(new ContextSignalInput(
            AppName: normalizedApp,
            TransientText: topicText,
            Source: source,
            IsPassiveMedia: input.Passive ?? false,
            IsApprovedSite: input.SiteDenied != true,
            IsPrivateWindow: input.PrivateWindow == true,
            ActiveGoalTitle: input.Goal), []);

        trace.Add($"ContextClassifier -> Category={cls.Category}, Topic='{cls.CoarseTopic}', Uncertainty={cls.Uncertainty:F2}, Passive={cls.IsPassiveMedia}");

        // Step 5: Build REAL AppSettings + AdaptationState + DecisionInput using ONLY supported fields.
        var settings = new AppSettings
        {
            QuietHoursStart = input.QuietHours == true ? new TimeOnly(0, 0) : new TimeOnly(23, 0),
            QuietHoursEnd = input.QuietHours == true ? new TimeOnly(23, 59) : new TimeOnly(0, 1),
            DailyReminderCap = input.DailyCap ?? 4,
            AllowAdaptiveFrequency = true,
            AllowAdaptiveTone = true
        };

        var cooldownActive = input.CooldownActive == true
            || (input.MinutesSincePing.HasValue && input.MinutesSincePing.Value < (input.CooldownMinutes ?? 30));
        var lastDeliveredUtc = cooldownActive
            ? simulatedNowUtc.AddMinutes(-5)
            : (DateTimeOffset?)null;

        var adapt = new AdaptationState
        {
            TimingDelaySeconds = 120,
            MinCooldownSeconds = (int)Math.Round((input.CooldownMinutes ?? 30) * 60),
            DailyCap = input.DailyCap ?? 4,
            CurrentTone = ReminderTone.Gentle
        };

        var mediaJustEnded = (input.LeftVideo == true || input.LessonLeft == true || input.PlaybackReachedEnd == true)
            && (input.DelayElapsed ?? (input.SecondsSinceExit.HasValue && input.SecondsSinceExit.Value >= 120));
        var switchedToBuilding = input.CodingNow == true || input.BuildingNow == true;
        var contWorkMin = (int)Math.Round(input.ContinuousWorkMinutes ?? input.ContinuousMinutes ?? 0);

        var decisionInput = new DecisionInput(
            NowUtc: simulatedNowUtc,
            LocalTime: simulatedLocalTime,
            CurrentCategory: cls.Category,
            CoarseTopic: cls.CoarseTopic,
            Uncertainty: cls.Uncertainty,
            IsPassiveMedia: cls.IsPassiveMedia,
            MediaJustEnded: mediaJustEnded,
            SwitchedToBuilding: switchedToBuilding,
            IsInPlannedBreak: input.PlannedBreak == true,
            IsUserPausedOrLocked: input.Paused == true || input.Locked == true,
            ContinuousWorkMinutes: contWorkMin,
            DeliveredTodayCount: input.DeliveredToday ?? 0,
            LastDeliveredUtc: lastDeliveredUtc,
            HasActiveGoal: !string.IsNullOrWhiteSpace(input.Goal),
            EvidenceSummary: cls.EvidenceSummary);

        var decision = _router.Decide(decisionInput, settings, adapt);
        trace.Add($"DecisionRouter -> Action={decision.Action}, Reason='{decision.Reason}'");

        // Map DecisionAction -> normalized dataset event name (tutorial check-in scored as FollowUp per english-v1/README.md).
        var mappedEvent = decision.Action == DecisionAction.Remind && mediaJustEnded && cls.Category == ActivityCategory.Learning
            ? "FollowUp"
            : decision.Action.ToString();

        var alignment = MapAlignment(cls.Category, input.PlannedBreak == true);
        sw.Stop();

        return new PolicyDecisionOutput(
            ProposedEvent: mappedEvent,
            DeliveredEvent: mappedEvent,
            PredictedAlignment: alignment,
            PredictedCategory: cls.Category,
            CoarseTopic: cls.CoarseTopic,
            Uncertainty: cls.Uncertainty,
            EvidenceSummary: decision.EvidenceSummary,
            PolicyReason: decision.Reason,
            EligibleAfterUtc: decision.NextEligibleUtc,
            DroppedBeforeInference: false,
            HardPrivacyViolation: false,
            HardCapViolation: false,
            DuplicateDelivery: false,
            UsedFutureInformation: false,
            UnavailableFeatures: unavailable,
            TraceSteps: trace,
            ElapsedMs: sw.Elapsed.TotalMilliseconds);
    }

    private static ContextSource ParseSource(string? raw) => raw?.ToLowerInvariant() switch
    {
        "browserextension" or "browser_extension" or "browser" => ContextSource.BrowserExtension,
        "windowtitle" or "window_title" => ContextSource.WindowTitle,
        "ocr" => ContextSource.Ocr,
        "usercorrection" or "user_correction" => ContextSource.UserCorrection,
        _ => ContextSource.AppName
    };

    private static string MapAlignment(ActivityCategory category, bool isPlannedBreak)
    {
        if (isPlannedBreak) return "rest";
        return category switch
        {
            ActivityCategory.Learning or ActivityCategory.Building or ActivityCategory.Research => "aligned",
            ActivityCategory.Entertainment or ActivityCategory.Distraction => "unrelated",
            ActivityCategory.Break => "rest",
            _ => "unknown"
        };
    }
}
