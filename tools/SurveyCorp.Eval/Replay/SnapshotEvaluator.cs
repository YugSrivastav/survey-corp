using SurveyCorp.Eval.Contracts;

namespace SurveyCorp.Eval.Replay;

public static class SnapshotEvaluator
{
    public static List<EvaluatedDecision> Run(IEvalPolicy policy, IReadOnlyList<EvalRecord> records, DateTimeOffset simulatedNowUtc, TimeOnly simulatedLocalTime)
    {
        var results = new List<EvaluatedDecision>(records.Count);

        foreach (var rec in records)
        {
            // Hand ONLY SanitizedSnapshotInput (no id, family, split, gold, source, review_id).
            var output = policy.EvaluateSnapshot(rec.Input, simulatedNowUtc, simulatedLocalTime);
            var eventMatch = string.Equals(output.DeliveredEvent, rec.Gold.Event, StringComparison.OrdinalIgnoreCase);
            var alignMatch = string.Equals(rec.Gold.Alignment, "unscored", StringComparison.OrdinalIgnoreCase)
                || string.Equals(output.PredictedAlignment, rec.Gold.Alignment, StringComparison.OrdinalIgnoreCase);

            var attribution = eventMatch
                ? "none"
                : ClassifyErrorSource(rec, output);

            results.Add(new EvaluatedDecision(rec, output, eventMatch, alignMatch, attribution));
        }

        return results;
    }

    private static string ClassifyErrorSource(EvalRecord rec, PolicyDecisionOutput output)
    {
        if (output.HardPrivacyViolation || output.HardCapViolation || output.DuplicateDelivery || output.UsedFutureInformation)
        {
            return "hard_violation";
        }

        if (output.UnavailableFeatures.Count > 0 &&
            (rec.Gold.Event is "Encourage" or "FollowUp" or "Clarify" or "Defer" or "Reflection" ||
             rec.Input.PriorCorrection is not null || rec.Input.ActivePreference is not null || rec.Input.PastFeedback is not null ||
             rec.Input.CurrentReply is not null || rec.Input.AtCheckIn == true || rec.Input.AskedRecently == true || rec.Input.AlreadyAsked == true ||
             rec.Input.BreakPreferenceMinutes.HasValue || rec.Input.ConfirmedMissedDays.HasValue))
        {
            return "missing_signal";
        }

        if (!string.Equals(output.PredictedAlignment, rec.Gold.Alignment, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(rec.Gold.Alignment, "unscored", StringComparison.OrdinalIgnoreCase))
        {
            return "classification";
        }

        if (!string.Equals(output.ProposedEvent, output.DeliveredEvent, StringComparison.OrdinalIgnoreCase))
        {
            return "delivery";
        }

        return "policy";
    }
}
