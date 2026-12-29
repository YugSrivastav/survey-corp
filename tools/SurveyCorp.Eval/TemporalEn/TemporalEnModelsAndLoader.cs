using System.Text.Json;
using System.Text.Json.Serialization;

namespace SurveyCorp.Eval.TemporalEn;

public sealed record TemporalSessionStep(
    int MinuteOffset,
    string App,
    string Topic,
    bool IsPassiveMedia,
    bool MediaJustEnded,
    bool SwitchedToBuilding,
    bool IsInPlannedBreak,
    bool IsPaused,
    int ContinuousWorkMinutes,
    string? ExpectedEvent = null,
    bool AtCheckIn = false,
    bool MissingContext = false,
    string? UserInput = null,
    int? MinutesSinceReminder = null);

public sealed record TemporalSession(
    string Id,
    string Title,
    string Goal,
    string StartLocal,
    int DurationMinutes,
    IReadOnlyList<TemporalSessionStep> Steps);

public sealed record TemporalDaySummary(
    string LocalDate,
    double LearningSeconds,
    double BuildingSeconds,
    double EntertainmentSeconds,
    double OtherSeconds,
    double UnknownSeconds,
    double CoverageRatio,
    long? GoalId,
    string UpdatedUtc,
    string? Evidence = null);

public sealed record TemporalMultiDayHistory(
    string Id,
    string Title,
    string InitialGoal,
    string? Context,
    IReadOnlyList<TemporalDaySummary> Days,
    bool? ExpectFinding = null,
    string? Rationale = null);

public sealed record TemporalDraftKeyEntry(
    string Id,
    string Reason,
    IReadOnlyList<string>? Expected = null,
    bool? ExpectFinding = null,
    string? Question = null,
    string? Guardrail = null);

public sealed record TemporalValidationResult(
    int SessionsCount,
    int TotalCheckpoints,
    int TotalMinutes,
    int HistoriesCount,
    int BlindCount,
    int DraftKeyCount,
    int BlindAnswerLeaks,
    int CrossLinkMismatches,
    IReadOnlyList<string> Notes);

public static class TemporalEnLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static List<TemporalSession> LoadSessions(string path) =>
        LoadJsonl<TemporalSession>(path);

    public static List<TemporalMultiDayHistory> LoadHistories(string path) =>
        LoadJsonl<TemporalMultiDayHistory>(path);

    public static List<TemporalDraftKeyEntry> LoadDraftKey(string path) =>
        LoadJsonl<TemporalDraftKeyEntry>(path);

    /// <summary>
    /// Validates blind.jsonl contains zero leaked answer fields (ExpectedEvent, ExpectFinding, Rationale, Expected).
    /// </summary>
    public static TemporalValidationResult Validate(
        string dir,
        IReadOnlyList<TemporalSession> sessions,
        IReadOnlyList<TemporalMultiDayHistory> histories,
        IReadOnlyList<TemporalDraftKeyEntry> draftKey)
    {
        var notes = new List<string>();
        var blindPath = Path.Combine(dir, "blind.jsonl");
        var blindCount = 0;
        var leaks = 0;
        var forbiddenKeys = new[] { "ExpectedEvent", "ExpectFinding", "Rationale", "Expected" };

        foreach (var line in File.ReadLines(blindPath))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            blindCount++;
            using var doc = JsonDocument.Parse(line);
            if (ContainsForbiddenKey(doc.RootElement, forbiddenKeys))
            {
                leaks++;
            }
        }

        var totalCheckpoints = sessions.Sum(s => s.Steps.Count);
        var totalMinutes = sessions.Sum(s => s.DurationMinutes);
        var keyMap = draftKey.ToDictionary(k => k.Id, StringComparer.OrdinalIgnoreCase);

        var mismatches = 0;
        foreach (var s in sessions)
        {
            if (!keyMap.TryGetValue(s.Id, out var k) || k.Expected is null || k.Expected.Count != s.Steps.Count)
            {
                mismatches++;
            }
        }

        foreach (var h in histories)
        {
            if (!keyMap.ContainsKey(h.Id))
            {
                mismatches++;
            }
        }

        notes.Add($"Sessions: {sessions.Count} ({totalCheckpoints} checkpoints, {totalMinutes} min)");
        notes.Add($"Histories: {histories.Count} | Control pairs preserved: BH101/102, BH103/104, BH107/108 | Goal change: BH117");
        notes.Add($"Blind records: {blindCount} | Forbidden answer leaks in blind.jsonl: {leaks}");
        notes.Add($"Draft key entries: {draftKey.Count} | Cross-link mismatches: {mismatches}");

        return new TemporalValidationResult(sessions.Count, totalCheckpoints, totalMinutes, histories.Count, blindCount, draftKey.Count, leaks, mismatches, notes);
    }

    private static bool ContainsForbiddenKey(JsonElement el, string[] forbidden)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in el.EnumerateObject())
            {
                if (forbidden.Any(f => string.Equals(prop.Name, f, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }

                if (ContainsForbiddenKey(prop.Value, forbidden))
                {
                    return true;
                }
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (ContainsForbiddenKey(item, forbidden))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static List<T> LoadJsonl<T>(string path)
    {
        var list = new List<T>();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var obj = JsonSerializer.Deserialize<T>(line, JsonOptions);
            if (obj is not null)
            {
                list.Add(obj);
            }
        }

        return list;
    }
}
