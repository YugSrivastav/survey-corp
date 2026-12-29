using SurveyCorp.Core.Models;

namespace SurveyCorp.Core.Decisions;

public sealed record DecisionInput(
    DateTimeOffset NowUtc,
    TimeOnly LocalTime,
    ActivityCategory CurrentCategory,
    string CoarseTopic,
    double Uncertainty,
    bool IsPassiveMedia,
    bool MediaJustEnded,
    bool SwitchedToBuilding,
    bool IsInPlannedBreak,
    bool IsUserPausedOrLocked,
    int ContinuousWorkMinutes,
    int DeliveredTodayCount,
    DateTimeOffset? LastDeliveredUtc,
    bool HasActiveGoal,
    string EvidenceSummary,
    double OffGoalMinutes = 0.0);

public sealed record DecisionResult(
    DecisionAction Action,
    string Title,
    string Message,
    string EvidenceSummary,
    double Uncertainty,
    DateTimeOffset? NextEligibleUtc,
    ReminderTone Tone,
    string Reason);

/// <summary>
/// Routes a situation through:
///   1) Permission, pause, quiet-hours, break, cooldown, and daily-cap checks
///   2) Focused-work deferral
///   3) Deterministic rules for follow-ups, clarifications, breaks, and encouragement
/// Zero model downloads, zero fabricated ML confidence.
/// </summary>
public sealed class DecisionRouter
{
    public const double MinOffGoalMinutesForRemind = 20.0;

    public DecisionResult Decide(DecisionInput input, AppSettings settings, AdaptationState adaptation)
    {
        var tone = settings.AllowAdaptiveTone ? adaptation.CurrentTone : ReminderTone.Gentle;
        var cap = settings.AllowAdaptiveFrequency ? Math.Min(settings.DailyReminderCap, adaptation.DailyCap) : settings.DailyReminderCap;
        var cooldown = TimeSpan.FromSeconds(adaptation.MinCooldownSeconds);
        var delay = TimeSpan.FromSeconds(adaptation.TimingDelaySeconds);

        // 1. Permission & timing gates
        if (input.IsUserPausedOrLocked)
        {
            return Silence("Tracking is paused or locked.", input, tone);
        }

        if (input.IsInPlannedBreak)
        {
            return Silence("Planned break is active.", input, tone);
        }

        if (settings.IsInQuietHours(input.LocalTime))
        {
            return Defer("Quiet hours active.", input, tone, input.NowUtc.AddHours(1));
        }

        if (input.DeliveredTodayCount >= cap)
        {
            return Silence($"Daily reminder cap ({cap}) reached.", input, tone);
        }

        if (input.LastDeliveredUtc.HasValue && (input.NowUtc - input.LastDeliveredUtc.Value) < cooldown)
        {
            var next = input.LastDeliveredUtc.Value + cooldown;
            return Defer($"Cooldown active until {next:HH:mm}Z.", input, tone, next);
        }

        // 2. Focused-work protection: if user moved from tutorial into coding/building, DEFER follow-up!
        if (input.SwitchedToBuilding || (input.CurrentCategory == ActivityCategory.Building && !input.MediaJustEnded))
        {
            if (input.ContinuousWorkMinutes >= 90)
            {
                return new DecisionResult(
                    Action: DecisionAction.SuggestBreak,
                    Title: "Consider a short break",
                    Message: FormatMessage(tone,
                        $"You have been building for {input.ContinuousWorkMinutes} minutes. A 5-minute break may help keep momentum.",
                        $"{input.ContinuousWorkMinutes} min focused work. Take a 5-minute break.",
                        $"Observed {input.ContinuousWorkMinutes} min in building tools."),
                    EvidenceSummary: input.EvidenceSummary,
                    Uncertainty: input.Uncertainty,
                    NextEligibleUtc: input.NowUtc.AddMinutes(30),
                    Tone: tone,
                    Reason: "Sustained focused work exceeded 90 minutes.");
            }

            if (input.MediaJustEnded)
            {
                return Defer("User transitioned from tutorial into active building; deferring follow-up.", input, tone, input.NowUtc.Add(delay).AddMinutes(10));
            }

            return Silence("User is in focused building work.", input, tone);
        }

        // 3. Delayed follow-up when relevant tutorial playback ended or user left tutorial
        if (input.MediaJustEnded && input.CurrentCategory == ActivityCategory.Learning)
        {
            return new DecisionResult(
                Action: DecisionAction.Remind,
                Title: "Quick tutorial check-in",
                Message: FormatMessage(tone,
                    "Looks like your tutorial wrapped up. Did you finish what you needed, or leave part for later?",
                    "Tutorial ended — finished, partly, or stopped?",
                    "Observed tutorial playback end. Playback end does not confirm completion."),
                EvidenceSummary: input.EvidenceSummary,
                Uncertainty: input.Uncertainty,
                NextEligibleUtc: input.NowUtc.Add(delay),
                Tone: tone,
                Reason: "Relevant learning media ended; scheduling one delayed follow-up.");
        }

        // 4. High uncertainty → ask once instead of guessing
        if (input.Uncertainty >= 0.65 && input.CoarseTopic == "ambiguous-media")
        {
            return new DecisionResult(
                Action: DecisionAction.Clarify,
                Title: "Quick clarification",
                Message: FormatMessage(tone,
                    "I couldn't tell if that session supported your goal or was downtime. How should I count it?",
                    "Was that learning or entertainment?",
                    "Mixed topic cues; uncertainty is high."),
                EvidenceSummary: input.EvidenceSummary,
                Uncertainty: input.Uncertainty,
                NextEligibleUtc: input.NowUtc.Add(delay),
                Tone: tone,
                Reason: "High uncertainty with mixed topic cues.");
        }

        // 5. Passive video still playing → leave the user in peace
        if (input.IsPassiveMedia && input.CurrentCategory == ActivityCategory.Learning)
        {
            return Silence("Watching learning media; letting the user watch in peace.", input, tone);
        }

        // 6. Sparse / unknown evidence → appropriate silence
        if (input.CurrentCategory == ActivityCategory.Unknown || input.Uncertainty >= 0.7)
        {
            return Silence("Insufficient evidence to interrupt.", input, tone);
        }

        // 7. Gentle nudge for SUSTAINED entertainment/distraction (>=20m) during an active goal
        if (input.CurrentCategory is ActivityCategory.Entertainment or ActivityCategory.Distraction && input.HasActiveGoal)
        {
            if (input.OffGoalMinutes < MinOffGoalMinutesForRemind)
            {
                return Silence($"Off-goal duration ({input.OffGoalMinutes:F1}m) below {MinOffGoalMinutesForRemind:F0}m threshold.", input, tone);
            }

            return new DecisionResult(
                Action: DecisionAction.Remind,
                Title: "Back to your goal when ready",
                Message: FormatMessage(tone,
                    "You're in entertainment while a daily goal is active. Ready to step back to it?",
                    "Entertainment detected during active goal. Switch back?",
                    "Observed sustained entertainment category with an active daily goal."),
                EvidenceSummary: input.EvidenceSummary,
                Uncertainty: input.Uncertainty,
                NextEligibleUtc: input.NowUtc.Add(delay),
                Tone: tone,
                Reason: $"Sustained entertainment ({input.OffGoalMinutes:F0}m) observed while daily goal is active.");
        }

        return Silence("No interruption warranted.", input, tone);
    }

    private static DecisionResult Silence(string reason, DecisionInput input, ReminderTone tone) =>
        new(DecisionAction.Silence, string.Empty, string.Empty, input.EvidenceSummary, input.Uncertainty, null, tone, reason);

    private static DecisionResult Defer(string reason, DecisionInput input, ReminderTone tone, DateTimeOffset next) =>
        new(DecisionAction.Defer, string.Empty, string.Empty, input.EvidenceSummary, input.Uncertainty, next, tone, reason);

    private static string FormatMessage(ReminderTone tone, string gentle, string direct, string matterOfFact) => tone switch
    {
        ReminderTone.Direct => direct,
        ReminderTone.MatterOfFact => matterOfFact,
        _ => gentle
    };
}

/// <summary>
/// Independently adapts reminder timing, frequency, and tone from user feedback.
/// Starts conservatively and backs off after ignored or unhelpful reminders.
/// </summary>
public static class AdaptiveReminderPolicy
{
    public static AdaptationState ApplyFeedback(AdaptationState current, string feedbackKind, DateTimeOffset nowUtc)
    {
        var utc = nowUtc.ToUniversalTime();
        return feedbackKind.ToLowerInvariant() switch
        {
            "ignored" => ApplyIgnored(current, utc),
            "unhelpful" or "dismiss" => ApplyUnhelpful(current, utc),
            "helpful" or "finished" or "partly" => ApplyHelpful(current, utc),
            _ => current
        };
    }

    public static AdaptationState ResetToDefaults(DateTimeOffset nowUtc) => new()
    {
        TimingDelaySeconds = 120,
        MinCooldownSeconds = 1800,
        DailyCap = 4,
        CurrentTone = ReminderTone.Gentle,
        ConsecutiveIgnored = 0,
        ConsecutiveUnhelpful = 0,
        LastChangeReason = "Reset to conservative default policy.",
        UpdatedUtc = nowUtc.ToUniversalTime()
    };

    private static AdaptationState ApplyIgnored(AdaptationState current, DateTimeOffset utc)
    {
        var ignored = current.ConsecutiveIgnored + 1;
        var cooldown = Math.Min(7200, current.MinCooldownSeconds + (ignored >= 2 ? 900 : 300));
        var delay = Math.Min(600, current.TimingDelaySeconds + 60);
        var cap = ignored >= 2 ? Math.Max(1, current.DailyCap - 1) : current.DailyCap;

        return current with
        {
            ConsecutiveIgnored = ignored,
            MinCooldownSeconds = cooldown,
            TimingDelaySeconds = delay,
            DailyCap = cap,
            LastChangeReason = $"Backed off after {ignored} ignored reminder(s): cooldown {cooldown / 60}m, cap {cap}/day.",
            UpdatedUtc = utc
        };
    }

    private static AdaptationState ApplyUnhelpful(AdaptationState current, DateTimeOffset utc)
    {
        var unhelpful = current.ConsecutiveUnhelpful + 1;
        var nextTone = current.CurrentTone == ReminderTone.Gentle
            ? ReminderTone.MatterOfFact
            : ReminderTone.Gentle;
        var cooldown = Math.Min(7200, current.MinCooldownSeconds + 600);
        var cap = unhelpful >= 2 ? Math.Max(1, current.DailyCap - 1) : current.DailyCap;

        return current with
        {
            ConsecutiveUnhelpful = unhelpful,
            CurrentTone = nextTone,
            MinCooldownSeconds = cooldown,
            DailyCap = cap,
            LastChangeReason = $"Adjusted after {unhelpful} unhelpful response(s): tone {nextTone}, cooldown {cooldown / 60}m, cap {cap}/day.",
            UpdatedUtc = utc
        };
    }

    private static AdaptationState ApplyHelpful(AdaptationState current, DateTimeOffset utc)
    {
        return current with
        {
            ConsecutiveIgnored = 0,
            ConsecutiveUnhelpful = 0,
            LastChangeReason = "Kept current settings after helpful response.",
            UpdatedUtc = utc
        };
    }
}
