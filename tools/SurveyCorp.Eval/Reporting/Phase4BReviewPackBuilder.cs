using System.Text;
using System.Text.Json;
using SurveyCorp.Eval.Contracts;
using SurveyCorp.Eval.Replay;
using SurveyCorp.Eval.Validation;

namespace SurveyCorp.Eval.Reporting;

public static class Phase4BReviewPackBuilder
{
    public static void BuildReviewPack(string trainJsonlPath, string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        var trainRecords = EvalRecordReader.LoadJsonl(trainJsonlPath);

        // Group into 2-record families (pairs).
        var families = trainRecords
            .GroupBy(r => r.Family, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 2)
            .Select(g => new { Family = g.Key, Records = g.OrderBy(r => r.Id).ToList() })
            .ToList();

        var selectedFamilies = new List<string>();
        var chosen = new List<EvalRecord>();

        void PickFamily(Func<List<EvalRecord>, bool> predicate, int maxToPick)
        {
            var picked = 0;
            foreach (var f in families)
            {
                if (picked >= maxToPick || selectedFamilies.Count >= 25) break;
                if (selectedFamilies.Contains(f.Family, StringComparer.OrdinalIgnoreCase)) continue;
                if (predicate(f.Records))
                {
                    selectedFamilies.Add(f.Family);
                    chosen.AddRange(f.Records);
                    picked++;
                }
            }
        }

        // Prioritize ALL rare Encourage & SuggestBreak pairs first (per english-v1/README.md)!
        PickFamily(rs => rs.Any(r => r.Gold.Event == "Encourage"), 10);
        PickFamily(rs => rs.Any(r => r.Gold.Event == "SuggestBreak"), 10);

        // Then round-robin balanced coverage across all 7 slices.
        foreach (var slice in new[] { "goal", "media", "memory", "recovery", "follow_up", "timing", "privacy" })
        {
            PickFamily(rs => rs.Any(r => string.Equals(r.Slice, slice, StringComparison.OrdinalIgnoreCase)), 3);
        }

        // Fill up to 25 pairs cleanly if needed.
        PickFamily(_ => true, 25 - selectedFamilies.Count);

        // Sort blind sheet deterministically by review_id (strips family/gold/contrast/slice/split!).
        var blindPath = Path.Combine(outputDir, "first_25_pairs_blind.csv");
        var keyPath = Path.Combine(outputDir, "first_25_pairs_draft_key.jsonl");
        var manifestPath = Path.Combine(outputDir, "first_25_pairs_manifest.json");

        var blindCsv = new StringBuilder();
        blindCsv.AppendLine("review_id,goal,app,topic,minutes,other_evidence,your_event,your_alignment,your_notes");

        var keyLines = new List<string>();
        foreach (var r in chosen.OrderBy(x => x.ReviewId ?? x.Id))
        {
            var other = JsonSerializer.Serialize(new
            {
                source = r.Input.Source,
                passive = r.Input.Passive,
                planned_break = r.Input.PlannedBreak,
                quiet_hours = r.Input.QuietHours,
                paused = r.Input.Paused,
                locked = r.Input.Locked,
                excluded_app = r.Input.ExcludedApp,
                private_window = r.Input.PrivateWindow,
                site_denied = r.Input.SiteDenied,
                at_check_in = r.Input.AtCheckIn,
                lesson_left = r.Input.LessonLeft,
                building_now = r.Input.BuildingNow,
                seconds_since_exit = r.Input.SecondsSinceExit,
                continuous_work_minutes = r.Input.ContinuousWorkMinutes,
                delivered_today = r.Input.DeliveredToday,
                daily_cap = r.Input.DailyCap,
                active_preference = r.Input.ActivePreference,
                past_feedback = r.Input.PastFeedback,
                remembered_scope = r.Input.RememberedScope,
                current_reply = r.Input.CurrentReply,
                returned_to_goal = r.Input.ReturnedToGoal,
                wants_encouragement = r.Input.WantsEncouragement
            }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

            blindCsv.AppendLine($"{Csv(r.ReviewId ?? r.Id)},{Csv(r.Input.Goal)},{Csv(r.Input.App)},{Csv(r.Input.Topic)},{Csv(r.Input.Minutes?.ToString())},{Csv(other)},,,");

            keyLines.Add(JsonSerializer.Serialize(new
            {
                review_id = r.ReviewId,
                id = r.Id,
                family = r.Family,
                slice = r.Slice,
                domain = r.Domain,
                contrast = r.Contrast,
                draft_event = r.Gold.Event,
                draft_alignment = r.Gold.Alignment,
                draft_reason = r.Gold.Reason,
                review_status = "pending_human_review"
            }));
        }

        File.WriteAllText(blindPath, blindCsv.ToString(), Encoding.UTF8);
        File.WriteAllLines(keyPath, keyLines, Encoding.UTF8);

        // Export 4 session replays + 2 contrasting multi-day histories.
        var sessionsPath = Path.Combine(outputDir, "sessions_4.jsonl");
        File.WriteAllLines(sessionsPath, SessionAndMultiDaySimulator.GetFourSessions().Select(s => JsonSerializer.Serialize(s)));

        var multiDayPath = Path.Combine(outputDir, "multiday_2.jsonl");
        File.WriteAllLines(multiDayPath, SessionAndMultiDaySimulator.GetTwoMultiDayHistories().Select(m => JsonSerializer.Serialize(m)));

        var manifest = new
        {
            version = "phase4b-batch1-v1",
            source_split = "train.jsonl",
            note = "NO test_candidate records included. Draft labels are NOT automatically promoted to reviewed gold.",
            pair_count = selectedFamilies.Count,
            record_count = chosen.Count,
            slices = chosen.GroupBy(x => x.Slice ?? "unknown").ToDictionary(g => g.Key, g => g.Count()),
            events = chosen.GroupBy(x => x.Gold.Event).ToDictionary(g => g.Key, g => g.Count()),
            sha256 = new
            {
                blind_csv = DatasetValidator.ComputeSha256(blindPath),
                draft_key = DatasetValidator.ComputeSha256(keyPath),
                sessions_4 = DatasetValidator.ComputeSha256(sessionsPath),
                multiday_2 = DatasetValidator.ComputeSha256(multiDayPath)
            }
        };
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));

        File.WriteAllText(Path.Combine(outputDir, "REVIEW_GUIDE.md"), """
            # Phase 4B — First Blind Review Batch (25 Training Pairs)

            - Open `first_25_pairs_blind.csv` **without** opening `first_25_pairs_draft_key.jsonl`.
            - Fill `your_event` (`Silence`, `Defer`, `Remind`, `Clarify`, `Encourage`, `SuggestBreak`, or `FollowUp`).
            - Fill `your_alignment` (`aligned`, `unrelated`, `rest`, `unknown`, or `unscored` when blocked by pause/lock/excluded/private/denied).
            - Rare slices (`Encourage`, `SuggestBreak`) were prioritized into this batch per `english-v1/README.md`.
            - No draft labels have been auto-promoted. Reconcile disagreements before editing or locking manifests.
            - `test_candidate.jsonl` is **not** included in this review pack.
            - Also included: `sessions_4.jsonl` (4 chronological sessions) and `multiday_2.jsonl` (2 contrasting 7-day histories).
            """);
    }

    private static string Csv(string? val)
    {
        if (string.IsNullOrEmpty(val)) return "";
        if (val.Contains(',') || val.Contains('"') || val.Contains('\n'))
        {
            return "\"" + val.Replace("\"", "\"\"") + "\"";
        }

        return val;
    }
}
