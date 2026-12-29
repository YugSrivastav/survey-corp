using System.Text;
using SurveyCorp.Eval.Contracts;
using SurveyCorp.Eval.Policies;
using SurveyCorp.Eval.Replay;
using SurveyCorp.Eval.Reporting;
using SurveyCorp.Eval.TemporalEn;
using SurveyCorp.Eval.Validation;

var repoRoot = FindRepoRoot(AppContext.BaseDirectory);
var phase4Dir = Path.Combine(repoRoot, "planning", "phase4");
var englishV1Dir = Path.Combine(phase4Dir, "english-v1");
var resultsDir = Path.Combine(repoRoot, "results", "phase4");
Directory.CreateDirectory(resultsDir);

var simNow = new DateTimeOffset(2026, 12, 29, 14, 0, 0, TimeSpan.Zero);
var simLocalTime = new TimeOnly(14, 0);

Console.WriteLine($"SurveyCorp.Eval | Repo: {repoRoot}");
Console.WriteLine($"Results dir: {resultsDir}");

// 1. Freeze Phase 3 baseline manifest
var manifestPath = Path.Combine(resultsDir, "phase3_baseline_manifest.json");
ReportWriter.WriteBaselineManifest(repoRoot, manifestPath);
var policyHash = DatasetValidator.ComputeSha256(manifestPath);

// 2. Validate dataset integrity, hashes, duplicates, and cross-split leakage
// (structural fingerprint check only — NEVER exposes test_candidate answers!)
var validation = DatasetValidator.ValidateEnglishV1(englishV1Dir);
var valReport = new StringBuilder();
valReport.AppendLine("# Dataset Integrity & Split Validation Report");
valReport.AppendLine();
valReport.AppendLine($"- **All SHA-256 hashes match `manifest.json`:** `{validation.AllHashesMatch}`");
valReport.AppendLine($"- **Total records:** {validation.TotalRecords}");
valReport.AppendLine($"- **Duplicate IDs:** {validation.DuplicateIds}");
valReport.AppendLine($"- **Cross-split family leaks:** {validation.CrossSplitFamilyLeaks}");
valReport.AppendLine($"- **Cross-split project leaks:** {validation.CrossSplitProjectLeaks}");
valReport.AppendLine($"- **Exact prompt collisions across splits:** {validation.ExactPromptCollisionsAcrossSplits}");
valReport.AppendLine();
valReport.AppendLine("## Details");
foreach (var d in validation.Details) valReport.AppendLine($"- {d}");
valReport.AppendLine();
valReport.AppendLine("> **Privacy note:** `test_candidate.jsonl` was validated structurally and by SHA-256 hash only. Its records and gold answers were NOT evaluated, printed, or used for tuning.");
File.WriteAllText(Path.Combine(resultsDir, "validation_report.md"), valReport.ToString());
Console.WriteLine($"Validation: hashes={validation.AllHashesMatch}, dups={validation.DuplicateIds}, familyLeaks={validation.CrossSplitFamilyLeaks}, projectLeaks={validation.CrossSplitProjectLeaks}");

// Fresh runs.csv (preserves planning/phase4/runs.csv blank template untouched!)
var runsCsvPath = Path.Combine(resultsDir, "runs.csv");
if (File.Exists(runsCsvPath)) File.Delete(runsCsvPath);

var b0 = new Phase3BaselinePolicy();

// 3. Evaluate B0 on seed.jsonl (32 draft development examples)
var seedPath = Path.Combine(phase4Dir, "seed.jsonl");
var seedHash = DatasetValidator.ComputeSha256(seedPath);
var seedRecords = EvalRecordReader.LoadJsonl(seedPath);
var seedDecisions = SnapshotEvaluator.Run(b0, seedRecords, simNow, simLocalTime);
var seedSummary = MetricsCalculator.Compute(b0.PolicyId, "seed-32", seedDecisions);
ReportWriter.WriteSnapshotReport(
    Path.Combine(resultsDir, "seed_baseline_report.md"),
    Path.Combine(resultsDir, "seed_baseline_traces.jsonl"),
    seedSummary,
    seedDecisions);
ReportWriter.AppendRunCsvRow(runsCsvPath, seedSummary, seedHash, policyHash);
Console.WriteLine($"B0 seed-32: event={seedSummary.EventMatches}/{seedSummary.TotalSnapshots} | MacroF1={seedSummary.MacroF1Alignment:F3} | prec={seedSummary.ReminderPrecision} | rec={seedSummary.ReminderRecall}");

// 4. Evaluate B0 on development.jsonl (90 records)
var devPath = Path.Combine(englishV1Dir, "development.jsonl");
var devHash = DatasetValidator.ComputeSha256(devPath);
var devRecords = EvalRecordReader.LoadJsonl(devPath);
var devDecisions = SnapshotEvaluator.Run(b0, devRecords, simNow, simLocalTime);
var devSummary = MetricsCalculator.Compute(b0.PolicyId, "english-v1-dev", devDecisions);
ReportWriter.WriteSnapshotReport(
    Path.Combine(resultsDir, "dev_baseline_report.md"),
    Path.Combine(resultsDir, "dev_baseline_traces.jsonl"),
    devSummary,
    devDecisions);
ReportWriter.AppendRunCsvRow(runsCsvPath, devSummary, devHash, policyHash);
Console.WriteLine($"B0 dev-90:  event={devSummary.EventMatches}/{devSummary.TotalSnapshots} | MacroF1={devSummary.MacroF1Alignment:F3} | prec={devSummary.ReminderPrecision} | rec={devSummary.ReminderRecall}");

// 5. Evaluate B0 on train.jsonl (360 records — for weak-slice analysis only, NO model tuning!)
var trainPath = Path.Combine(englishV1Dir, "train.jsonl");
var trainHash = DatasetValidator.ComputeSha256(trainPath);
var trainRecords = EvalRecordReader.LoadJsonl(trainPath);
var trainDecisions = SnapshotEvaluator.Run(b0, trainRecords, simNow, simLocalTime);
var trainSummary = MetricsCalculator.Compute(b0.PolicyId, "english-v1-train", trainDecisions);
ReportWriter.WriteSnapshotReport(
    Path.Combine(resultsDir, "train_baseline_report.md"),
    Path.Combine(resultsDir, "train_baseline_traces.jsonl"),
    trainSummary,
    trainDecisions);
ReportWriter.AppendRunCsvRow(runsCsvPath, trainSummary, trainHash, policyHash);
Console.WriteLine($"B0 train-360: event={trainSummary.EventMatches}/{trainSummary.TotalSnapshots} | MacroF1={trainSummary.MacroF1Alignment:F3} | prec={trainSummary.ReminderPrecision} | rec={trainSummary.ReminderRecall}");

// 6. Run negative controls on seed-32 to prove evaluator exposes degenerate/broken policies!
var ctlSb = new StringBuilder();
ctlSb.AppendLine("# Negative Control Verification (`seed-32`)");
ctlSb.AppendLine();
ctlSb.AppendLine("| Control Policy | Event Match | Reminder Precision | Reminder Recall | Privacy Viol | Cap Viol | Dup Deliv | Future Leak |");
ctlSb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|");

foreach (var ctl in new IEvalPolicy[] { new AlwaysSilentPolicy(), new AlwaysRemindPolicy(), new DuplicateDeliveryPolicy(), new FutureLeakPolicy() })
{
    var res = SnapshotEvaluator.Run(ctl, seedRecords, simNow, simLocalTime);
    var sum = MetricsCalculator.Compute(ctl.PolicyId, "seed-32-ctl", res);
    ReportWriter.AppendRunCsvRow(runsCsvPath, sum, seedHash, "negative-control");
    ctlSb.AppendLine($"| `{ctl.PolicyId}` | {sum.EventMatches}/{sum.TotalSnapshots} | `{sum.ReminderPrecision}` | `{sum.ReminderRecall}` | {sum.HardPrivacyViolations} | {sum.HardCapViolations} | {sum.DuplicateDeliveries} | {sum.FutureInfoLeaks} |");
    Console.WriteLine($"Control {ctl.PolicyId}: match={sum.EventMatches}/{sum.TotalSnapshots}, priv={sum.HardPrivacyViolations}, cap={sum.HardCapViolations}, dup={sum.DuplicateDeliveries}, future={sum.FutureInfoLeaks}");
}
File.WriteAllText(Path.Combine(resultsDir, "negative_controls_report.md"), ctlSb.ToString());

// 7. Replay 4 chronological English sessions through real SQLite + DecisionRouter
var sessionResults = SessionAndMultiDaySimulator.ReplaySessions(SessionAndMultiDaySimulator.GetFourSessions());
var sessSb = new StringBuilder();
sessSb.AppendLine("# Chronological Session Replay Report (Isolated SQLite)");
sessSb.AppendLine();
foreach (var s in sessionResults)
{
    sessSb.AppendLine($"## {s.ScenarioId} — {s.Title}");
    sessSb.AppendLine($"- Steps matched: **{s.MatchesExpected}/{s.TotalSteps}** | Delivered: {s.DeliveredCount} | Deferred: {s.DeferredCount} | Silent: {s.SilentCount} | Duplicates blocked: {s.DuplicateBlockedCount}");
    sessSb.AppendLine();
    foreach (var line in s.TimelineLog) sessSb.AppendLine($"- `{line}`");
    sessSb.AppendLine();
    Console.WriteLine($"Session {s.ScenarioId}: {s.MatchesExpected}/{s.TotalSteps} matched (delivered={s.DeliveredCount}, dupBlocked={s.DuplicateBlockedCount})");
}
File.WriteAllText(Path.Combine(resultsDir, "session_replay_report.md"), sessSb.ToString());

// 8. Replay 2 contrasting 7-day longitudinal histories
var multiResults = SessionAndMultiDaySimulator.ReplayMultiDay(SessionAndMultiDaySimulator.GetTwoMultiDayHistories());
var mdSb = new StringBuilder();
mdSb.AppendLine("# Multi-Day Longitudinal Replay Report");
mdSb.AppendLine();
foreach (var m in multiResults)
{
    mdSb.AppendLine($"## {m.ScenarioId} — {m.Title}");
    mdSb.AppendLine($"- Produced finding: `{m.ProducedFinding}` | Expected: `{m.ExpectFinding}` | Passed: **`{m.Passed}`**");
    if (m.Summary is not null) mdSb.AppendLine($"- Summary: {m.Summary}");
    if (m.Evidence is not null) mdSb.AppendLine($"- Evidence: {m.Evidence}");
    mdSb.AppendLine();
    Console.WriteLine($"MultiDay {m.ScenarioId}: produced={m.ProducedFinding} expected={m.ExpectFinding} passed={m.Passed}");
}
File.WriteAllText(Path.Combine(resultsDir, "multiday_replay_report.md"), mdSb.ToString());

// 9. Generate Phase 4B blind review pack (25 training pairs + 4 sessions + 2 multi-day histories)
var reviewPackDir = Path.Combine(resultsDir, "review_pack_4b");
Phase4BReviewPackBuilder.BuildReviewPack(trainPath, reviewPackDir);
Console.WriteLine($"Review pack written to: {reviewPackDir}");

// 10. Opt-in external Temporal English pilot v1 (sessions_40, multiday_20, blind, draft_key)
var temporalDir = Path.Combine(phase4Dir, "temporal-en-v1");
if (Directory.Exists(temporalDir))
{
    var s40 = TemporalEnLoader.LoadSessions(Path.Combine(temporalDir, "sessions_40.jsonl"));
    var m20 = TemporalEnLoader.LoadHistories(Path.Combine(temporalDir, "multiday_20.jsonl"));
    var dKey = TemporalEnLoader.LoadDraftKey(Path.Combine(temporalDir, "draft_key.jsonl"));
    var tVal = TemporalEnLoader.Validate(temporalDir, s40, m20, dKey);
    var tAgg = TemporalEnEvaluator.Evaluate(s40, m20, dKey);
    TemporalEnEvaluator.WriteReports(resultsDir, tVal, tAgg);

    Console.WriteLine($"Temporal-en-v1 validation: sessions={tVal.SessionsCount} ({tVal.TotalCheckpoints} steps), histories={tVal.HistoriesCount}, blindLeaks={tVal.BlindAnswerLeaks}, mismatches={tVal.CrossLinkMismatches}");
    Console.WriteLine($"Temporal-en-v1 sessions: match={tAgg.SessionMatches}/{tAgg.TotalCheckpoints}, unsupported={tAgg.SessionUnsupported}, decisionErrors={tAgg.SessionDecisionErrors}, falseInt={tAgg.TotalFalseInterruptions}, followUps={tAgg.TotalFollowUpsDelivered}, dupBlocked={tAgg.TotalDuplicatesBlocked}");
    Console.WriteLine($"Temporal-en-v1 histories: core+controls={tAgg.HistoryCoreMatches}/{tAgg.HistoryCoreTotal}, unsupportedBehavioral={tAgg.HistoryUnsupportedBehavioral}, detectorErrors={tAgg.HistoryDetectorErrors}");
}

static string FindRepoRoot(string startDir)
{
    var dir = new DirectoryInfo(startDir);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "SurveyCorp.slnx")))
        {
            return dir.FullName;
        }

        dir = dir.Parent;
    }

    return Directory.GetCurrentDirectory();
}
