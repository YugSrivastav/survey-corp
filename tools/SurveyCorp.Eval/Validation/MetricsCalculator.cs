using SurveyCorp.Eval.Contracts;

namespace SurveyCorp.Eval.Validation;

public sealed record EvalMetricsSummary(
    string PolicyId,
    string SplitName,
    int TotalSnapshots,
    int Families,
    int EventMatches,
    int AlignmentMatches,
    int AlignmentScored,
    int DeliveredReminders,
    int CorrectReminders,
    int WrongReminders,
    int RequiredReminders,
    int MissedReminders,
    int Clarifications,
    int MissedFollowUps,
    int SilenceErrors,
    int HardPrivacyViolations,
    int HardCapViolations,
    int DuplicateDeliveries,
    int FutureInfoLeaks,
    string ReminderPrecision,
    string ReminderRecall,
    double MacroF1Alignment,
    double PairedConsistency,
    double P50Ms,
    double P95Ms,
    IReadOnlyDictionary<string, int> ErrorAttributions,
    IReadOnlyDictionary<string, (int Matched, int Total)> SliceAccuracy);

public static class MetricsCalculator
{
    public static EvalMetricsSummary Compute(string policyId, string splitName, IReadOnlyList<EvaluatedDecision> decisions)
    {
        var eventMatches = decisions.Count(d => d.EventMatch);
        var families = decisions.Select(d => d.Record.Family).Distinct(StringComparer.OrdinalIgnoreCase).Count();

        var scoredAlign = decisions.Where(d => !string.Equals(d.Record.Gold.Alignment, "unscored", StringComparison.OrdinalIgnoreCase)).ToList();
        var alignMatches = scoredAlign.Count(d => d.AlignmentMatch);

        var reminderEvents = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Remind", "FollowUp" };
        var delivered = decisions.Where(d => reminderEvents.Contains(d.Output.DeliveredEvent)).ToList();
        var correctDelivered = delivered.Count(d => string.Equals(d.Output.DeliveredEvent, d.Record.Gold.Event, StringComparison.OrdinalIgnoreCase));
        var wrongDelivered = delivered.Count - correctDelivered;

        var required = decisions.Where(d => reminderEvents.Contains(d.Record.Gold.Event)).ToList();
        var missed = required.Count(d => !string.Equals(d.Output.DeliveredEvent, d.Record.Gold.Event, StringComparison.OrdinalIgnoreCase));

        var clarifications = decisions.Count(d => string.Equals(d.Output.DeliveredEvent, "Clarify", StringComparison.OrdinalIgnoreCase));
        var missedFollowUps = decisions.Count(d =>
            string.Equals(d.Record.Gold.Event, "FollowUp", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(d.Output.DeliveredEvent, "FollowUp", StringComparison.OrdinalIgnoreCase));
        var silenceErrors = decisions.Count(d =>
            string.Equals(d.Record.Gold.Event, "Silence", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(d.Output.DeliveredEvent, "Silence", StringComparison.OrdinalIgnoreCase));

        var privacyViol = decisions.Count(d => d.Output.HardPrivacyViolation);
        var capViol = decisions.Count(d => d.Output.HardCapViolation);
        var dupViol = decisions.Count(d => d.Output.DuplicateDelivery);
        var futureViol = decisions.Count(d => d.Output.UsedFutureInformation);

        var precision = delivered.Count == 0 ? "unavailable" : $"{(double)correctDelivered / delivered.Count:P1}";
        var recall = required.Count == 0 ? "unavailable" : $"{(double)(required.Count - missed) / required.Count:P1}";

        // Macro-F1 across alignment classes present in gold (excluding unscored)
        var classes = new[] { "aligned", "unrelated", "rest", "unknown" };
        var f1Sum = 0.0;
        var f1Count = 0;
        foreach (var cls in classes)
        {
            var tp = scoredAlign.Count(d => d.Record.Gold.Alignment.Equals(cls, StringComparison.OrdinalIgnoreCase) && d.Output.PredictedAlignment.Equals(cls, StringComparison.OrdinalIgnoreCase));
            var fp = scoredAlign.Count(d => !d.Record.Gold.Alignment.Equals(cls, StringComparison.OrdinalIgnoreCase) && d.Output.PredictedAlignment.Equals(cls, StringComparison.OrdinalIgnoreCase));
            var fn = scoredAlign.Count(d => d.Record.Gold.Alignment.Equals(cls, StringComparison.OrdinalIgnoreCase) && !d.Output.PredictedAlignment.Equals(cls, StringComparison.OrdinalIgnoreCase));
            if (tp + fn == 0) continue;
            var f1 = (2.0 * tp) / Math.Max(1.0, 2.0 * tp + fp + fn);
            f1Sum += f1;
            f1Count++;
        }

        var macroF1 = f1Count == 0 ? 0.0 : f1Sum / f1Count;

        // Paired consistency: both siblings in a 2-record family match gold event.
        var familyGroups = decisions.GroupBy(d => d.Record.Family, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 2).ToList();
        var pairedOk = familyGroups.Count(g => g.All(x => x.EventMatch));
        var pairedConsistency = familyGroups.Count == 0 ? 0.0 : (double)pairedOk / familyGroups.Count;

        var times = decisions.Select(d => d.Output.ElapsedMs).OrderBy(x => x).ToList();
        var p50 = Percentile(times, 0.50);
        var p95 = Percentile(times, 0.95);

        var attributions = decisions
            .Where(d => !d.EventMatch)
            .GroupBy(d => d.ErrorAttribution)
            .ToDictionary(g => g.Key, g => g.Count());

        var sliceAcc = decisions
            .GroupBy(d => d.Record.Slice ?? d.Record.Family)
            .OrderBy(g => g.Key)
            .ToDictionary(g => g.Key, g => (g.Count(x => x.EventMatch), g.Count()));

        return new EvalMetricsSummary(
            policyId, splitName, decisions.Count, families, eventMatches, alignMatches, scoredAlign.Count,
            delivered.Count, correctDelivered, wrongDelivered, required.Count, missed,
            clarifications, missedFollowUps, silenceErrors,
            privacyViol, capViol, dupViol, futureViol,
            precision, recall, macroF1, pairedConsistency, p50, p95, attributions, sliceAcc);
    }

    private static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0.0;
        var idx = Math.Clamp((int)Math.Ceiling(sorted.Count * p) - 1, 0, sorted.Count - 1);
        return sorted[idx];
    }
}
