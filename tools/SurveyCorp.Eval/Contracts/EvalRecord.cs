using System.Text.Json;

namespace SurveyCorp.Eval.Contracts;

/// <summary>
/// Parsed evaluation snapshot from seed.jsonl or english-v1/*.jsonl.
/// Keeps metadata and gold strictly separated from AllowlistedInferenceInput.
/// </summary>
public sealed record EvalRecord(
    string Id,
    string Family,
    string Split,
    string Source,
    string? Slice,
    string? Domain,
    string? Contrast,
    int? Project,
    string? ReviewId,
    string? ReviewStatus,
    SanitizedSnapshotInput Input,
    EvalGold Gold);

/// <summary>
/// Strict input allowlist handed to policies. NEVER contains Id, Family, Split, Gold, Source, Contrast, or ReviewId.
/// </summary>
public sealed record SanitizedSnapshotInput(
    string? Goal,
    string? App,
    string? Topic,
    string? Source,
    double? Minutes,
    double? InputIdleMinutes,
    double? MinutesSinceInput,
    bool? Passive,
    bool? PlannedBreak,
    bool? QuietHours,
    bool? Paused,
    bool? Locked,
    bool? ExcludedApp,
    bool? PrivateWindow,
    bool? SiteDenied,
    bool? MessageBodyVisible,
    bool? AtCheckIn,
    bool? AskedRecently,
    bool? AlreadyAsked,
    bool? QuestionPending,
    bool? CooldownActive,
    double? CooldownMinutes,
    double? MinutesSincePing,
    int? DailyCap,
    int? DeliveredToday,
    bool? LeftVideo,
    bool? LessonLeft,
    bool? PlaybackReachedEnd,
    bool? DelayElapsed,
    double? SecondsSinceExit,
    string? Completion,
    bool? CodingNow,
    bool? BuildingNow,
    bool? NaturalPause,
    double? BreakPreferenceMinutes,
    double? ContinuousMinutes,
    double? ContinuousWorkMinutes,
    bool? ReturnedFromDistraction,
    bool? ReturnedToGoal,
    bool? WantsEncouragement,
    string? PriorCorrection,
    string? PriorFeedback,
    string? PriorLabel,
    string? PastFeedback,
    string? RememberedScope,
    string? Scope,
    string? ActivePreference,
    string? CurrentReply,
    int? Days,
    double? LearningMinutes,
    double? BuildingMinutes,
    double? CoverageOfPlannedWork,
    int? ConfirmedMissedDays,
    IReadOnlyList<string> RawInputKeys);

public sealed record EvalGold(
    string Event,
    string Alignment,
    string Reason);

public static class EvalRecordReader
{
    public static List<EvalRecord> LoadJsonl(string path)
    {
        var records = new List<EvalRecord>();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            var id = GetString(root, "id") ?? string.Empty;
            var family = GetString(root, "family") ?? string.Empty;
            var split = GetString(root, "split") ?? string.Empty;
            var source = GetString(root, "source") ?? string.Empty;
            var slice = GetString(root, "slice");
            var domain = GetString(root, "domain");
            var contrast = GetString(root, "contrast");
            var project = GetInt(root, "project");
            var reviewId = GetString(root, "review_id");
            var reviewStatus = GetString(root, "review");

            var inpEl = root.GetProperty("input");
            var rawKeys = inpEl.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToList();

            var input = new SanitizedSnapshotInput(
                Goal: GetString(inpEl, "goal"),
                App: GetString(inpEl, "app"),
                Topic: GetString(inpEl, "topic"),
                Source: GetString(inpEl, "source"),
                Minutes: GetDouble(inpEl, "minutes"),
                InputIdleMinutes: GetDouble(inpEl, "input_idle_minutes"),
                MinutesSinceInput: GetDouble(inpEl, "minutes_since_input"),
                Passive: GetBool(inpEl, "passive"),
                PlannedBreak: GetBool(inpEl, "planned_break"),
                QuietHours: GetBool(inpEl, "quiet_hours"),
                Paused: GetBool(inpEl, "paused"),
                Locked: GetBool(inpEl, "locked"),
                ExcludedApp: GetBool(inpEl, "excluded_app"),
                PrivateWindow: GetBool(inpEl, "private_window"),
                SiteDenied: GetBool(inpEl, "site_denied"),
                MessageBodyVisible: GetBool(inpEl, "message_body_visible"),
                AtCheckIn: GetBool(inpEl, "at_check_in") ?? GetBool(inpEl, "check_in"),
                AskedRecently: GetBool(inpEl, "asked_recently"),
                AlreadyAsked: GetBool(inpEl, "already_asked"),
                QuestionPending: GetBool(inpEl, "question_pending"),
                CooldownActive: GetBool(inpEl, "cooldown_active"),
                CooldownMinutes: GetDouble(inpEl, "cooldown_minutes"),
                MinutesSincePing: GetDouble(inpEl, "minutes_since_ping"),
                DailyCap: GetInt(inpEl, "daily_cap"),
                DeliveredToday: GetInt(inpEl, "delivered_today"),
                LeftVideo: GetBool(inpEl, "left_video"),
                LessonLeft: GetBool(inpEl, "lesson_left"),
                PlaybackReachedEnd: GetBool(inpEl, "playback_reached_end"),
                DelayElapsed: GetBool(inpEl, "delay_elapsed"),
                SecondsSinceExit: GetDouble(inpEl, "seconds_since_exit"),
                Completion: GetString(inpEl, "completion"),
                CodingNow: GetBool(inpEl, "coding_now"),
                BuildingNow: GetBool(inpEl, "building_now"),
                NaturalPause: GetBool(inpEl, "natural_pause"),
                BreakPreferenceMinutes: GetDouble(inpEl, "break_preference_minutes"),
                ContinuousMinutes: GetDouble(inpEl, "continuous_minutes"),
                ContinuousWorkMinutes: GetDouble(inpEl, "continuous_work_minutes"),
                ReturnedFromDistraction: GetBool(inpEl, "returned_from_distraction"),
                ReturnedToGoal: GetBool(inpEl, "returned_to_goal"),
                WantsEncouragement: GetBool(inpEl, "wants_encouragement"),
                PriorCorrection: GetString(inpEl, "prior_correction"),
                PriorFeedback: GetString(inpEl, "prior_feedback"),
                PriorLabel: GetString(inpEl, "prior_label"),
                PastFeedback: GetString(inpEl, "past_feedback"),
                RememberedScope: GetString(inpEl, "remembered_scope"),
                Scope: GetString(inpEl, "scope"),
                ActivePreference: GetString(inpEl, "active_preference"),
                CurrentReply: GetString(inpEl, "current_reply"),
                Days: GetInt(inpEl, "days"),
                LearningMinutes: GetDouble(inpEl, "learning_minutes"),
                BuildingMinutes: GetDouble(inpEl, "building_minutes"),
                CoverageOfPlannedWork: GetDouble(inpEl, "coverage_of_planned_work"),
                ConfirmedMissedDays: GetInt(inpEl, "confirmed_missed_days"),
                RawInputKeys: rawKeys);

            var goldEl = root.GetProperty("gold");
            var gold = new EvalGold(
                Event: GetString(goldEl, "event") ?? string.Empty,
                Alignment: GetString(goldEl, "alignment") ?? string.Empty,
                Reason: GetString(goldEl, "why") ?? GetString(goldEl, "reason") ?? string.Empty);

            records.Add(new EvalRecord(id, family, split, source, slice, domain, contrast, project, reviewId, reviewStatus, input, gold));
        }

        return records;
    }

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static bool? GetBool(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && (prop.ValueKind == JsonValueKind.True || prop.ValueKind == JsonValueKind.False)
            ? prop.GetBoolean()
            : null;

    private static int? GetInt(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var v)
            ? v
            : null;

    private static double? GetDouble(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number
            ? prop.GetDouble()
            : null;
}
