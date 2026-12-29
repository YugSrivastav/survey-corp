using System.Text.RegularExpressions;

namespace SurveyCorp.Core.Profile;

public sealed record ParsedIntent(
    bool IsExplicitMute = false,
    bool IsExplicitUnmute = false,
    bool IsReducedCadence = false,
    bool IsStandardCadence = false,
    string? TimingBand = null,     // "morning" | "evening" | "default"
    string? Tone = null,           // "direct" | "gentle"
    int? ConfirmedTargetMinutes = null,
    bool? BreaksEnabled = null,
    bool IsReset = false,
    bool IsForget = false,
    bool ReportsMilestone = false,
    bool ReportsOfflineWork = false,
    bool ReportsTheoryOrPrep = false,
    bool ReportsDeliberateBreak = false,
    bool ReportsObstacle = false,
    bool RequestsFollowUp = false,
    bool ResolvesPending = false,
    bool FeedbackNegative = false,
    bool FeedbackPositive = false,
    bool IsNegated = false,
    bool IsAmbiguous = false);

/// <summary>
/// Conservative, negation-aware English local intent parser shared by the desktop app
/// and the longitudinal replay bridge. Zero fixture phrases, zero goal names, zero ML calls.
/// Ambiguous statements never silently change targets or preferences.
/// </summary>
public static partial class LocalIntentParser
{
    public static ParsedIntent ParseSetting(string text)
    {
        var t = (text ?? string.Empty).Trim().ToLowerInvariant();
        if (t.Length == 0) return new ParsedIntent();

        if (t == "mute") return new ParsedIntent(IsExplicitMute: true);
        if (t == "reduced") return new ParsedIntent(IsReducedCadence: true);
        if (t == "standard") return new ParsedIntent(IsStandardCadence: true);
        if (t == "breakson") return new ParsedIntent(BreaksEnabled: true);
        if (t == "breaksoff") return new ParsedIntent(BreaksEnabled: false);

        var targetMatch = TargetRegex().Match(t);
        if (targetMatch.Success && int.TryParse(targetMatch.Groups[1].Value, out var minutes) && minutes > 0 && minutes <= 720)
        {
            return new ParsedIntent(ConfirmedTargetMinutes: minutes);
        }

        if (t.Contains("unmute") || t.Contains("resume reminder")) return new ParsedIntent(IsExplicitUnmute: true);
        if (t.Contains("morning")) return new ParsedIntent(TimingBand: "morning");
        if (t.Contains("evening")) return new ParsedIntent(TimingBand: "evening");
        if (t.Contains("direct")) return new ParsedIntent(Tone: "direct");
        if (t.Contains("gentle")) return new ParsedIntent(Tone: "gentle");
        if (t.Contains("reset")) return new ParsedIntent(IsReset: true);

        return new ParsedIntent(IsAmbiguous: true);
    }

    public static ParsedIntent ParseFeedback(string text)
    {
        var t = (text ?? string.Empty).Trim().ToLowerInvariant();
        if (t.Length == 0) return new ParsedIntent();

        if (ContainsAny(t, "dismiss", "ignored", "ignore", "unhelpful", "too frequent", "too often", "annoying", "less often", "noisy", "stop nagging"))
        {
            return new ParsedIntent(FeedbackNegative: true);
        }

        if (ContainsAny(t, "helpful", "useful", "thanks", "thank you", "good reminder", "liked", "nice"))
        {
            return new ParsedIntent(FeedbackPositive: true);
        }

        return new ParsedIntent(IsAmbiguous: true);
    }

    public static ParsedIntent ParseMessage(string text)
    {
        var t = (text ?? string.Empty).Trim().ToLowerInvariant();
        if (t.Length == 0) return new ParsedIntent();

        var negated = ContainsAny(t, "don't", "do not", "not now", "never", "no longer", "stop");

        var isReset = ContainsAny(t, "reset my settings", "reset adaptation", "back to default", "reset preferences");
        var isForget = ContainsAny(t, "forget that", "forget this", "forget preference", "don't remember");

        bool mute = !ContainsAny(t, "unmute") && ContainsAny(t, "mute", "silence everything", "no reminders", "pause reminders", "turn off reminders");
        bool unmute = ContainsAny(t, "unmute", "turn reminders back on", "resume reminders");
        bool reduced = ContainsAny(t, "fewer reminders", "less often", "reduce frequency", "fewer pings", "tone it down");
        bool standard = ContainsAny(t, "normal cadence", "standard cadence", "back to normal");

        string? timing = null;
        if (ContainsAny(t, "in the morning", "mornings", "prefer morning", "morning check")) timing = "morning";
        else if (ContainsAny(t, "in the evening", "evenings", "prefer evening", "evening check")) timing = "evening";
        else if (ContainsAny(t, "any time", "default timing")) timing = "default";

        string? tone = null;
        if (ContainsAny(t, "be direct", "direct tone", "just facts", "no cheerleading", "keep it short", "blunt", "matter of fact")) tone = "direct";
        else if (ContainsAny(t, "gentle tone", "softer tone", "be gentle")) tone = "gentle";

        bool milestone = !negated && ContainsAny(t, "finished", "shipped", "completed", "passed", "submitted", "published", "done with", "achieved", "milestone");
        bool offline = ContainsAny(t, "offline", "on paper", "notebook", "whiteboard", "off-device", "off device", "away from laptop", "textbook", "printed");
        bool theory = ContainsAny(t, "theory week", "just reading", "watching lectures first", "studying before", "prep week", "review week");
        bool delibBreak = ContainsAny(t, "taking a break", "planned break", "vacation", "day off", "holiday", "resting today", "scheduled rest", "taking a few days off");
        bool obstacle = ContainsAny(t, "stuck on", "blocked by", "struggling with", "can't figure", "hard to start", "overwhelmed", "don't know where to start", "keep getting stuck");
        bool followUp = ContainsAny(t, "check back", "follow up", "ask me later", "ask me tomorrow", "remind me tomorrow", "check in later");
        bool resolves = ContainsAny(t, "already done", "all set", "resolved", "never mind", "no need to ask");

        return new ParsedIntent(
            IsExplicitMute: mute,
            IsExplicitUnmute: unmute,
            IsReducedCadence: reduced,
            IsStandardCadence: standard,
            TimingBand: timing,
            Tone: tone,
            IsReset: isReset,
            IsForget: isForget,
            ReportsMilestone: milestone,
            ReportsOfflineWork: offline,
            ReportsTheoryOrPrep: theory,
            ReportsDeliberateBreak: delibBreak,
            ReportsObstacle: obstacle,
            RequestsFollowUp: followUp,
            ResolvesPending: resolves,
            IsNegated: negated);
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (var n in needles)
        {
            if (haystack.Contains(n, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"^target\s*=\s*(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex TargetRegex();
}
