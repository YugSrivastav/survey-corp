using System.Text.Json;
using SurveyCorp.Core.Models;
using SurveyCorp.Core.Profile;
using SurveyCorp.Core.Reflection;

// Persistent line-delimited JSON stdin/stdout bridge for longitudinal-en-v1/replay.py.
// Supports variants: S0 (silent control), B0 (minimal Phase 3 aggregate baseline),
// P0 (new profile without adaptation/inferred patterns), P1 (full rules-only profile with adaptation).
// Zero access to keys, other histories, future packets, or models.

var variant = args.Length > 0 ? args[0].ToUpperInvariant() : "P1";
var state = BehavioralProfileReducer.CreateInitial("", null);
var b0Days = new List<DailySummary>();
var b0GoalId = 1;
var b0Target = (int?)null;
var b0Asked = false;

string? line;
while ((line = Console.ReadLine()) is not null)
{
    if (string.IsNullOrWhiteSpace(line)) continue;
    using var doc = JsonDocument.Parse(line);
    var root = doc.RootElement;

    if (root.TryGetProperty("cmd", out var cmdEl) && cmdEl.GetString() == "reset")
    {
        state = BehavioralProfileReducer.CreateInitial("", null);
        b0Days.Clear();
        b0GoalId = 1;
        b0Target = null;
        b0Asked = false;
        Console.WriteLine("""{"ok":true}""");
        Console.Out.Flush();
        continue;
    }

    var packet = ParsePacket(root);

    if (variant == "B0")
    {
        // Minimal authentic Phase 3 aggregate ReflectionEngine only (no P1 interpretation!)
        if (packet.Day == 1 && packet.DailyTargetMinutes.HasValue) b0Target = packet.DailyTargetMinutes;
        foreach (var ev in packet.Events)
        {
            if (ev.Kind == "goal") { b0GoalId++; b0Days.Clear(); b0Asked = false; }
            else if (ev.Kind == "setting")
            {
                var ps = LocalIntentParser.ParseSetting(ev.Text);
                if (ps.ConfirmedTargetMinutes.HasValue) b0Target = ps.ConfirmedTargetMinutes;
            }
        }

        if (!packet.NoActivityData && DateOnly.TryParse(packet.LocalDate, out var dt))
        {
            b0Days.Add(new DailySummary
            {
                LocalDate = dt,
                LearningSeconds = packet.LearningSeconds,
                BuildingSeconds = packet.BuildingSeconds,
                EntertainmentSeconds = packet.EntertainmentSeconds,
                OtherSeconds = packet.OtherSeconds,
                UnknownSeconds = packet.UnknownSeconds,
                CoverageRatio = packet.CoverageRatio,
                GoalId = b0GoalId,
                UpdatedUtc = DateTimeOffset.UtcNow
            });
        }

        if (!packet.Opportunity)
        {
            Console.WriteLine("null");
            Console.Out.Flush();
            continue;
        }

        var action = "silence";
        var evidence = Array.Empty<int>();
        if (!b0Asked && b0Days.Count >= 4)
        {
            var recent = b0Days.TakeLast(7).ToList();
            var f = ReflectionEngine.AnalyzeLearningVsBuilding($"b0-{b0GoalId}", recent, DateTimeOffset.UtcNow);
            if (f is not null)
            {
                action = "ask";
                b0Asked = true;
                evidence = Enumerable.Range(Math.Max(1, packet.Day - recent.Count + 1), Math.Min(5, recent.Count)).ToArray();
            }
        }

        WriteDecision(new ProfileDecision(action, "standard", "default", "gentle", b0Target, b0GoalId, evidence, "B0 legacy aggregate detector."));
        continue;
    }

    if (variant == "S0")
    {
        if (packet.Day == 1 && packet.DailyTargetMinutes.HasValue)
        {
            state = BehavioralProfileReducer.CreateInitial(packet.InitialGoal ?? "", packet.DailyTargetMinutes);
        }
        foreach (var ev in packet.Events)
        {
            if (ev.Kind == "goal") state = state with { Policy = state.Policy with { GoalId = state.Policy.GoalId + 1 } };
            else if (ev.Kind == "setting")
            {
                var ps = LocalIntentParser.ParseSetting(ev.Text);
                if (ps.ConfirmedTargetMinutes.HasValue)
                    state = state with { Policy = state.Policy with { ConfirmedTargetMinutes = ps.ConfirmedTargetMinutes } };
            }
        }

        if (!packet.Opportunity)
        {
            Console.WriteLine("null");
            Console.Out.Flush();
            continue;
        }

        WriteDecision(new ProfileDecision("silence", "standard", "default", "gentle", state.Policy.ConfirmedTargetMinutes, state.Policy.GoalId, [], "S0 silent control."));
        continue;
    }

    var enableAdaptation = variant == "P1";
    var (nextState, decision) = BehavioralProfileReducer.Step(state, packet, enableAdaptation);
    state = nextState;

    if (decision is null)
    {
        Console.WriteLine("null");
        Console.Out.Flush();
        continue;
    }

    WriteDecision(decision);
}

static void WriteDecision(ProfileDecision d)
{
    var obj = new
    {
        action = d.Action,
        cadence = d.Cadence,
        timing = d.Timing,
        tone = d.Tone,
        target = d.Target,
        goal = d.Goal,
        evidence = d.Evidence
    };
    Console.WriteLine(JsonSerializer.Serialize(obj));
    Console.Out.Flush();
}

static ProfileDayPacket ParsePacket(JsonElement root)
{
    var day = root.GetProperty("day").GetInt32();
    var initGoal = root.TryGetProperty("initial_goal", out var ig) && ig.ValueKind == JsonValueKind.String ? ig.GetString() : null;
    int? targetMin = root.TryGetProperty("target_minutes", out var tm) && tm.ValueKind == JsonValueKind.Number ? tm.GetInt32() : null;

    var obs = root.GetProperty("observation");
    var localDate = obs.TryGetProperty("LocalDate", out var ld) ? ld.GetString() ?? "" : "";
    var noAct = obs.TryGetProperty("NoActivityData", out var na) && na.GetBoolean();
    var opp = obs.TryGetProperty("Opportunity", out var op) && op.GetBoolean();
    double GetD(string name) => obs.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : 0.0;

    var events = new List<ProfileEventFact>();
    if (obs.TryGetProperty("Events", out var evArr) && evArr.ValueKind == JsonValueKind.Array)
    {
        foreach (var e in evArr.EnumerateArray())
        {
            var k = e.TryGetProperty("Kind", out var kp) ? kp.GetString() ?? ""
                : (e.TryGetProperty("kind", out var kp2) ? kp2.GetString() ?? ""
                : (e.TryGetProperty("type", out var kp3) ? kp3.GetString() ?? "" : ""));
            var tx = e.TryGetProperty("Text", out var tp) ? tp.GetString() ?? ""
                : (e.TryGetProperty("text", out var tp2) ? tp2.GetString() ?? ""
                : (e.TryGetProperty("value", out var tp3) ? tp3.GetString() ?? "" : ""));
            events.Add(new ProfileEventFact(k, tx));
        }
    }

    var samples = new List<ProfileSampleObservation>();
    if (obs.TryGetProperty("Samples", out var sArr) && sArr.ValueKind == JsonValueKind.Array)
    {
        foreach (var s in sArr.EnumerateArray())
        {
            samples.Add(new ProfileSampleObservation(
                s.TryGetProperty("LocalStart", out var ls) ? ls.GetString() : null,
                s.TryGetProperty("DurationMinutes", out var dm) && dm.ValueKind == JsonValueKind.Number ? dm.GetDouble() : 0.0,
                s.TryGetProperty("Browser", out var br) ? br.GetString() : null,
                s.TryGetProperty("Title", out var ti) ? ti.GetString() : null));
        }
    }

    return new ProfileDayPacket(
        day, localDate, initGoal, targetMin, noAct, opp,
        GetD("LearningSeconds"), GetD("BuildingSeconds"), GetD("EntertainmentSeconds"),
        GetD("OtherSeconds"), GetD("UnknownSeconds"), GetD("CoverageRatio"),
        GetD("LongestWorkMinutes"), events, samples);
}
