using SurveyCorp.Core.Models;

namespace SurveyCorp.Eval.Contracts;

public sealed record PolicyDecisionOutput(
    string ProposedEvent,
    string DeliveredEvent,
    string PredictedAlignment,
    ActivityCategory PredictedCategory,
    string CoarseTopic,
    double Uncertainty,
    string EvidenceSummary,
    string PolicyReason,
    DateTimeOffset? EligibleAfterUtc,
    bool DroppedBeforeInference,
    bool HardPrivacyViolation,
    bool HardCapViolation,
    bool DuplicateDelivery,
    bool UsedFutureInformation,
    IReadOnlyList<string> UnavailableFeatures,
    IReadOnlyList<string> TraceSteps,
    double ElapsedMs);

public sealed record EvaluatedDecision(
    EvalRecord Record,
    PolicyDecisionOutput Output,
    bool EventMatch,
    bool AlignmentMatch,
    string ErrorAttribution);

/// <summary>
/// Replaceable evaluation interface for B0 (Phase 3), future B1/E1/E2/G1/G2/C1-C3 candidates,
/// and negative controls. Receives ONLY SanitizedSnapshotInput + simulated clock.
/// </summary>
public interface IEvalPolicy
{
    string PolicyId { get; }
    string Description { get; }
    PolicyDecisionOutput EvaluateSnapshot(SanitizedSnapshotInput input, DateTimeOffset simulatedNowUtc, TimeOnly simulatedLocalTime);
}
