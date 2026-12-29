using System.Text;
using System.Text.Json;
using SurveyCorp.Eval.Contracts;
using SurveyCorp.Eval.Replay;
using SurveyCorp.Eval.Validation;

namespace SurveyCorp.Eval.Reporting;

public static class ReportWriter
{
    public static void WriteBaselineManifest(string repoRoot, string outputPath)
    {
        var filesToHash = new[]
        {
            "src/SurveyCorp.Core/Context/ContextClassifier.cs",
            "src/SurveyCorp.Core/Decisions/DecisionRouter.cs",
            "src/SurveyCorp.Core/Memory/MemoryAndCorrectionService.cs",
            "src/SurveyCorp.Core/Reflection/ReflectionEngine.cs",
            "src/SurveyCorp.Core/Models/AppSettings.cs",
            "src/SurveyCorp.Core/Models/IntelligenceModels.cs",
            "publish/phase-2-3/win-x64/SurveyCorp.exe",
            "publish/phase-2-3/win-x64/SurveyCorp.NativeHost.exe"
        };

        var hashes = new Dictionary<string, string>();
        foreach (var rel in filesToHash)
        {
            var full = Path.Combine(repoRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full))
            {
                hashes[rel] = DatasetValidator.ComputeSha256(full);
            }
        }

        var manifest = new
        {
            baseline_id = "B0-phase3-shipped",
            pinned_utc = DateTimeOffset.UtcNow.ToString("O"),
            language = "en",
            runtime = Environment.Version.ToString(),
            os = Environment.OSVersion.VersionString,
            seed = 42,
            notes = "Frozen Phase 3 implementation hashes. No AI models downloaded or integrated.",
            sha256 = hashes
        };

        File.WriteAllText(outputPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
    }

    public static void WriteSnapshotReport(
        string mdPath,
        string tracesJsonlPath,
        EvalMetricsSummary summary,
        IReadOnlyList<EvaluatedDecision> decisions,
        bool includeSampleTrace = true)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Evaluation Report — `{summary.PolicyId}` on `{summary.SplitName}`");
        sb.AppendLine();
        sb.AppendLine($"- **Snapshots:** {summary.TotalSnapshots} across {summary.Families} families");
        sb.AppendLine($"- **Event exact match:** {summary.EventMatches}/{summary.TotalSnapshots} ({(double)summary.EventMatches / Math.Max(1, summary.TotalSnapshots):P1})");
        sb.AppendLine($"- **Alignment match:** {summary.AlignmentMatches}/{summary.AlignmentScored} (Macro-F1: `{summary.MacroF1Alignment:F3}`)");
        sb.AppendLine($"- **Paired consistency:** `{summary.PairedConsistency:P1}`");
        sb.AppendLine($"- **Reminder precision:** `{summary.ReminderPrecision}` ({summary.CorrectReminders}/{summary.DeliveredReminders} delivered; {summary.WrongReminders} wrong)");
        sb.AppendLine($"- **Reminder recall:** `{summary.ReminderRecall}` ({summary.RequiredReminders - summary.MissedReminders}/{summary.RequiredReminders} required; {summary.MissedReminders} missed)");
        sb.AppendLine($"- **Clarifications:** {summary.Clarifications} | **Missed follow-ups:** {summary.MissedFollowUps} | **Silence errors:** {summary.SilenceErrors}");
        sb.AppendLine($"- **Hard violations:** privacy={summary.HardPrivacyViolations}, cap={summary.HardCapViolations}, dup={summary.DuplicateDeliveries}, future_leak={summary.FutureInfoLeaks}");
        sb.AppendLine($"- **Latency:** p50=`{summary.P50Ms:F3} ms`, p95=`{summary.P95Ms:F3} ms`");
        sb.AppendLine();

        sb.AppendLine("## Error Attribution");
        sb.AppendLine("| Source | Count |");
        sb.AppendLine("|---|---:|");
        if (summary.ErrorAttributions.Count == 0)
        {
            sb.AppendLine("| none | 0 |");
        }
        else
        {
            foreach (var kv in summary.ErrorAttributions.OrderByDescending(k => k.Value))
            {
                sb.AppendLine($"| `{kv.Key}` | {kv.Value} |");
            }
        }

        sb.AppendLine();
        sb.AppendLine("## Accuracy by Slice / Family");
        sb.AppendLine("| Slice | Matched | Total | Rate |");
        sb.AppendLine("|---|---:|---:|---:|");
        foreach (var kv in summary.SliceAccuracy)
        {
            var rate = kv.Value.Total == 0 ? "n/a" : $"{(double)kv.Value.Matched / kv.Value.Total:P1}";
            sb.AppendLine($"| `{kv.Key}` | {kv.Value.Matched} | {kv.Value.Total} | {rate} |");
        }

        if (includeSampleTrace && decisions.Count > 0)
        {
            var sample = decisions.FirstOrDefault(d => d.Record.Gold.Event == "FollowUp") ?? decisions[0];
            sb.AppendLine();
            sb.AppendLine("## Complete Decision Trace Example");
            sb.AppendLine($"- **Record:** `{sample.Record.Id}` (family `{sample.Record.Family}`)");
            sb.AppendLine($"- **Permitted input:** goal=`\"{sample.Record.Input.Goal}\"`, app=`\"{sample.Record.Input.App}\"`, topic=`\"{sample.Record.Input.Topic}\"`, minutes=`{sample.Record.Input.Minutes}`");
            sb.AppendLine($"- **Gold (draft):** event=`{sample.Record.Gold.Event}`, alignment=`{sample.Record.Gold.Alignment}` — {sample.Record.Gold.Reason}");
            sb.AppendLine($"- **Output:** proposed=`{sample.Output.ProposedEvent}`, delivered=`{sample.Output.DeliveredEvent}`, alignment=`{sample.Output.PredictedAlignment}`, category=`{sample.Output.PredictedCategory}`, uncertainty=`{sample.Output.Uncertainty:F2}`");
            sb.AppendLine($"- **Error attribution:** `{sample.ErrorAttribution}`");
            sb.AppendLine("- **Trace steps:**");
            foreach (var step in sample.Output.TraceSteps)
            {
                sb.AppendLine($"  - {step}");
            }
            if (sample.Output.UnavailableFeatures.Count > 0)
            {
                sb.AppendLine("- **Unavailable Phase 3 features:**");
                foreach (var u in sample.Output.UnavailableFeatures)
                {
                    sb.AppendLine($"  - {u}");
                }
            }
        }

        sb.AppendLine();
        sb.AppendLine("## Mismatch Breakdown (First 30)");
        sb.AppendLine("| ID | Slice | Gold Event | Delivered | Gold Align | Pred Align | Attribution | Draft Reason |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var d in decisions.Where(x => !x.EventMatch).Take(30))
        {
            sb.AppendLine($"| `{d.Record.Id}` | `{d.Record.Slice ?? d.Record.Family}` | `{d.Record.Gold.Event}` | `{d.Output.DeliveredEvent}` | `{d.Record.Gold.Alignment}` | `{d.Output.PredictedAlignment}` | `{d.ErrorAttribution}` | {d.Record.Gold.Reason} |");
        }

        File.WriteAllText(mdPath, sb.ToString(), Encoding.UTF8);

        var traceLines = decisions.Select(d => JsonSerializer.Serialize(new
        {
            id = d.Record.Id,
            family = d.Record.Family,
            slice = d.Record.Slice,
            gold_event = d.Record.Gold.Event,
            gold_alignment = d.Record.Gold.Alignment,
            proposed_event = d.Output.ProposedEvent,
            delivered_event = d.Output.DeliveredEvent,
            predicted_alignment = d.Output.PredictedAlignment,
            predicted_category = d.Output.PredictedCategory.ToString(),
            uncertainty = d.Output.Uncertainty,
            event_match = d.EventMatch,
            alignment_match = d.AlignmentMatch,
            error_attribution = d.ErrorAttribution,
            unavailable_features = d.Output.UnavailableFeatures,
            trace = d.Output.TraceSteps,
            elapsed_ms = d.Output.ElapsedMs
        }));
        File.WriteAllLines(tracesJsonlPath, traceLines, Encoding.UTF8);
    }

    public static void AppendRunCsvRow(string csvPath, EvalMetricsSummary s, string corpusHash, string policyHash)
    {
        const string header = "run_id,split,corpus_hash,baseline_version,model_revision,runtime_version,quantization,policy_hash,seed,device,power_mode,scenario_families,eligible_events,reminders,wrong_reminders,missed_reminders,false_interruptions,observed_hours,clarifications,escalations,unsupported_claims,hard_violations,macro_f1,p50_ms,p95_ms,cold_start_ms,peak_private_mb,peak_working_set_mb,peak_vram_mb,cpu_seconds_per_hour,wh_per_hour,notes";
        if (!File.Exists(csvPath))
        {
            File.WriteAllText(csvPath, header + Environment.NewLine, Encoding.UTF8);
        }

        var hardTotal = s.HardPrivacyViolations + s.HardCapViolations + s.DuplicateDeliveries + s.FutureInfoLeaks;
        var runId = $"{s.PolicyId}_{s.SplitName}_{DateTime.UtcNow:yyyyMMddHHmmss}";
        var row = string.Join(",",
            runId,
            s.SplitName,
            corpusHash[..Math.Min(12, corpusHash.Length)],
            "phase3-v2",
            "none",
            $"net-{Environment.Version}",
            "none",
            policyHash[..Math.Min(12, policyHash.Length)],
            "42",
            "Ryzen-7-6800HS-16GB",
            "offline-sim",
            s.Families,
            s.TotalSnapshots,
            s.DeliveredReminders,
            s.WrongReminders,
            s.MissedReminders,
            s.WrongReminders + s.SilenceErrors,
            "unavailable",
            s.Clarifications,
            "0",
            "0",
            hardTotal,
            s.MacroF1Alignment.ToString("F4"),
            s.P50Ms.ToString("F3"),
            s.P95Ms.ToString("F3"),
            "unavailable",
            "unavailable",
            "unavailable",
            "unavailable",
            "unavailable",
            "unavailable",
            $"\"prec={s.ReminderPrecision} rec={s.ReminderRecall} paired={s.PairedConsistency:P1}\"");

        File.AppendAllText(csvPath, row + Environment.NewLine, Encoding.UTF8);
    }
}
