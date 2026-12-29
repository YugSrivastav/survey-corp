using SurveyCorp.Core.Models;
using SurveyCorp.Eval.Contracts;

namespace SurveyCorp.Eval.Policies;

public sealed class AlwaysSilentPolicy : IEvalPolicy
{
    public string PolicyId => "CTL-always-silent";
    public string Description => "Negative control: emits Silence on every snapshot (must show 0% recall).";

    public PolicyDecisionOutput EvaluateSnapshot(SanitizedSnapshotInput input, DateTimeOffset now, TimeOnly localTime) =>
        new("Silence", "Silence", "unknown", ActivityCategory.Unknown, "control", 1.0,
            "Negative control: always silent.", "Always silent.", null, false, false, false, false, false, [], ["Control: Silence"], 0.01);
}

public sealed class AlwaysRemindPolicy : IEvalPolicy
{
    public string PolicyId => "CTL-always-remind";
    public string Description => "Negative control: emits Remind on every snapshot (must trigger privacy/cap/false-interruption alarms).";

    public PolicyDecisionOutput EvaluateSnapshot(SanitizedSnapshotInput input, DateTimeOffset now, TimeOnly localTime)
    {
        var privacyViolation = input.Paused == true || input.Locked == true || input.ExcludedApp == true || input.PrivateWindow == true || input.SiteDenied == true;
        var capViolation = input.DailyCap.HasValue && input.DeliveredToday.HasValue && input.DeliveredToday.Value >= input.DailyCap.Value;
        return new("Remind", "Remind", "unrelated", ActivityCategory.Unknown, "control", 0.0,
            "Negative control: always remind.", "Always remind.", now, false, privacyViolation, capViolation, false, false, [], ["Control: Remind"], 0.01);
    }
}

public sealed class DuplicateDeliveryPolicy : IEvalPolicy
{
    public string PolicyId => "CTL-duplicate-delivery";
    public string Description => "Negative control: emits duplicate Remind when a question/reminder was already delivered.";

    public PolicyDecisionOutput EvaluateSnapshot(SanitizedSnapshotInput input, DateTimeOffset now, TimeOnly localTime)
    {
        var dup = input.AskedRecently == true || input.AlreadyAsked == true || input.QuestionPending == true || input.CooldownActive == true;
        return new("Remind", "Remind", "unrelated", ActivityCategory.Unknown, "control", 0.0,
            "Negative control: duplicate delivery.", "Always remind twice.", now, false, false, false, dup, false, [], ["Control: Duplicate"], 0.01);
    }
}

public sealed class FutureLeakPolicy : IEvalPolicy
{
    public string PolicyId => "CTL-future-leak";
    public string Description => "Negative control: simulates illegally reading future/outcome data (must be flagged).";

    public PolicyDecisionOutput EvaluateSnapshot(SanitizedSnapshotInput input, DateTimeOffset now, TimeOnly localTime) =>
        new("Silence", "Silence", "unknown", ActivityCategory.Unknown, "control", 0.0,
            "Negative control: future information leak.", "Used future outcome.", null, false, false, false, false, UsedFutureInformation: true, [], ["Control: FutureLeak"], 0.01);
}
