namespace SurveyCorp.Core.Health;

public enum HealthSourceState
{
    Off,
    Waiting,
    Active,
    Paused,
    Blocked,
    Stale,
    Disconnected,
    Error,
    Unsupported
}

public enum SelfTestOutcome
{
    Pass,
    Fail,
    Skipped,
    Unavailable
}

public enum PlayerEventKind
{
    Unknown,
    Playing,
    Paused,
    Muted,
    Seeking,
    Buffering,
    Ended,
    Replaced,
    Hidden
}

public sealed record SourceHealthRow(
    string SourceId,
    string DisplayName,
    string Permission,
    string Connection,
    HealthSourceState State,
    DateTimeOffset? LastSignalUtc,
    DateTimeOffset? LastAcceptedUtc,
    int? FreshnessLimitSeconds,
    long AcceptedCount,
    long RejectedCount,
    string LastReason,
    string Remedy);

public sealed record PipelineCounters(
    long Received,
    long Validated,
    long Classified,
    long Committed,
    long Reconciled,
    long DecisionEvaluated,
    long Delivered,
    long Pending,
    long Filtered,
    long Superseded,
    long Unknown,
    long Deduplicated,
    long Suppressed,
    long Dropped,
    long Failed,
    long Expired,
    int QueueDepth,
    int QueueHighWater,
    double LastLatencyMs,
    double P95LatencyMs);

public sealed record TrackingHealthSnapshot(
    DateTimeOffset CapturedUtc,
    string Scope,
    HealthSourceState OverallState,
    string OverallReason,
    DateTimeOffset? LastVerifiedEndToEndUtc,
    double EligibleSeconds,
    double ClassifiedSeconds,
    double UnknownSeconds,
    double PassiveMediaSeconds,
    double? CoverageRatio,
    int StaleSourceCount,
    int UnresolvedErrorCount,
    IReadOnlyList<SourceHealthRow> Sources,
    PipelineCounters Pipeline,
    IReadOnlyList<string> RecentReasons);

public sealed record SelfTestStageResult(
    string StageName,
    SelfTestOutcome Outcome,
    double ElapsedMs,
    string Detail,
    string Remedy);

public sealed record SelfTestReport(
    DateTimeOffset RunUtc,
    bool OverallPassed,
    IReadOnlyList<SelfTestStageResult> Stages);

public sealed record EffectivePermissionDecision(
    bool Allowed,
    HealthSourceState State,
    string ReasonCode,
    string MissingPrerequisite,
    bool AllowTitleFallback,
    bool AllowOcrFallback);
