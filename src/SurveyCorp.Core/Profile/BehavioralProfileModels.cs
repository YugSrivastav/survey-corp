namespace SurveyCorp.Core.Profile;

public sealed record ProfileEventFact(
    string Kind,   // "message" | "goal" | "setting" | "feedback"
    string Text);

public sealed record ProfileSampleObservation(
    string? LocalStart,
    double DurationMinutes,
    string? Browser,
    string? Title);

public sealed record ProfileDayPacket(
    int Day,
    string LocalDate,
    string? InitialGoal,
    int? DailyTargetMinutes,
    bool NoActivityData,
    bool Opportunity,
    double LearningSeconds,
    double BuildingSeconds,
    double EntertainmentSeconds,
    double OtherSeconds,
    double UnknownSeconds,
    double CoverageRatio,
    double LongestWorkMinutes,
    IReadOnlyList<ProfileEventFact> Events,
    IReadOnlyList<ProfileSampleObservation> Samples);

public sealed record ProfilePolicyState
{
    public string Cadence { get; init; } = "standard"; // "standard" | "reduced" | "mute"
    public string Timing { get; init; } = "default";   // "default" | "morning" | "evening"
    public string Tone { get; init; } = "gentle";      // "gentle" | "direct"
    public bool ExplicitMute { get; init; }
    public bool ExplicitReduced { get; init; }
    public bool BreaksEnabled { get; init; } = true;
    public int? ConfirmedTargetMinutes { get; init; }
    public int GoalId { get; init; } = 1;
    public int GoalRevision { get; init; } = 1;
    public string CurrentGoal { get; init; } = string.Empty;
    public string LastAdjustmentReason { get; init; } = "Default conservative starting policy.";
}

public sealed record ProfileDayMemory
{
    public int Day { get; init; }
    public int GoalId { get; init; }
    public bool NoActivityData { get; init; }
    public double LearningSeconds { get; init; }
    public double BuildingSeconds { get; init; }
    public double EntertainmentSeconds { get; init; }
    public double OtherSeconds { get; init; }
    public double UnknownSeconds { get; init; }
    public double CoverageRatio { get; init; }
    public double LongestWorkMinutes { get; init; }
    public bool HasOfflineProgress { get; init; }
    public bool HasTheoryIntent { get; init; }
    public bool IsDeliberateBreak { get; init; }
}

public sealed record ProfileState
{
    public ProfilePolicyState Policy { get; init; } = new();
    public List<ProfileDayMemory> History { get; init; } = [];
    public int ConsecutiveNegativeFeedback { get; init; }
    public int ConsecutivePositiveFeedback { get; init; }
    public int? LastNegativeFeedbackDay { get; init; }
    public int? LastPreferenceSourceDay { get; init; }
    public int? PendingFollowUpDay { get; init; }
    public bool FollowUpResolved { get; init; }
    public int? KnownObstacleDay { get; init; }
    public bool ObstacleAddressed { get; init; }
    public int? PendingMilestoneDay { get; init; }
    public bool MilestoneRecognized { get; init; }
    public bool TargetProposalSentForGoal { get; init; }
    public bool LearningGapAskedForGoal { get; init; }
    public int? LastProactiveDay { get; init; }
    public int? TheoryOrPrepUntilGoalChangeDay { get; init; }
    public int? DeliberateBreakDay { get; init; }
    public bool AllowAdaptiveFrequency { get; init; } = true;
    public bool AllowAdaptiveTiming { get; init; } = true;
    public bool AllowAdaptiveTone { get; init; } = true;
    public int? PreferredTimingSourceDay { get; init; }
    public int? PreferredToneSourceDay { get; init; }
    public int SchemaVersion { get; init; } = 1;
}

public sealed record ProfileDecision(
    string Action,      // "silence" | "ask" | "small_step" | "recognize" | "follow_up" | "break" | "propose_target"
    string Cadence,     // "standard" | "reduced" | "mute"
    string Timing,      // "default" | "morning" | "evening"
    string Tone,        // "gentle" | "direct"
    int? Target,
    int Goal,
    IReadOnlyList<int> Evidence,
    string Reason,
    string? Message = null);
