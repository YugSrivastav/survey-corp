namespace SurveyCorp.Core.Models;

public enum ContextSource
{
    AppName = 0,
    WindowTitle = 1,
    BrowserExtension = 2,
    Ocr = 3,
    UserCorrection = 4
}

public enum ActivityCategory
{
    Unknown = 0,
    Learning = 1,
    Building = 2,
    Research = 3,
    Communication = 4,
    Entertainment = 5,
    Break = 6,
    System = 7,
    Distraction = 8
}

/// <summary>
/// Compact, privacy-safe contextual observation bound to a time span inside an interval.
/// NEVER stores raw window titles, URLs, query strings, page text, or OCR text.
/// </summary>
public sealed record ContextObservation
{
    public long Id { get; init; }
    public long? IntervalId { get; init; }
    public DateTimeOffset StartUtc { get; init; }
    public DateTimeOffset EndUtc { get; init; }
    public string? AppName { get; init; }
    public ContextSource Source { get; init; }
    public ActivityCategory Category { get; init; }
    public string CoarseTopic { get; init; } = "unknown";
    public double Uncertainty { get; init; } = 0.5;
    public bool IsPassiveMedia { get; init; }
    public long? GoalId { get; init; }
    public string EvidenceSummary { get; init; } = string.Empty;
    public DateTimeOffset CreatedUtc { get; init; }
    public double DurationSeconds => Math.Max(0, (EndUtc - StartUtc).TotalSeconds);
}

public enum GoalKind
{
    Ambition = 0,
    Daily = 1
}

public enum GoalStatus
{
    Active = 0,
    Completed = 1,
    Unknown = 2,
    Archived = 3
}

public sealed record GoalItem
{
    public long Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public GoalKind Kind { get; init; } = GoalKind.Daily;
    public DateOnly? TargetDate { get; init; }
    public int? TargetMinutes { get; init; }
    public string? IntendedWorkWindows { get; init; }
    public int? PlannedBreakMinutes { get; init; }
    public GoalStatus Status { get; init; } = GoalStatus.Active;
    public long? ParentAmbitionId { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset UpdatedUtc { get; init; }
}

public sealed record LearnedPreference
{
    public long Id { get; init; }
    public string? AppName { get; init; }
    public string CoarseTopic { get; init; } = "unknown";
    public ContextSource Source { get; init; }
    public ActivityCategory PreferredCategory { get; init; }
    public double Confidence { get; init; }
    public int EvidenceCount { get; init; }
    public DateTimeOffset LastConfirmedUtc { get; init; }
    public long? SourceCorrectionId { get; init; }
    public bool IsActive { get; init; } = true;
}

public sealed record DailySummary
{
    public DateOnly LocalDate { get; init; }
    public double LearningSeconds { get; init; }
    public double BuildingSeconds { get; init; }
    public double EntertainmentSeconds { get; init; }
    public double OtherSeconds { get; init; }
    public double UnknownSeconds { get; init; }
    public double CoverageRatio { get; init; }
    public long? GoalId { get; init; }
    public DateTimeOffset UpdatedUtc { get; init; }
}

public enum DecisionAction
{
    Silence = 0,
    Defer = 1,
    Clarify = 2,
    Remind = 3,
    Encourage = 4,
    SuggestBreak = 5
}

public enum ReminderTone
{
    Gentle = 0,
    Direct = 1,
    MatterOfFact = 2
}

public enum InboxItemKind
{
    FollowUp = 0,
    Clarify = 1,
    Remind = 2,
    Encourage = 3,
    BreakSuggestion = 4,
    Reflection = 5
}

public enum InboxItemState
{
    Pending = 0,
    Deferred = 1,
    Delivered = 2,
    Answered = 3,
    Dismissed = 4,
    Cancelled = 5
}

public sealed record InboxItem
{
    public long Id { get; init; }
    public InboxItemKind Kind { get; init; }
    public InboxItemState State { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset EligibleAfterUtc { get; init; }
    public DateTimeOffset? ExpiresUtc { get; init; }
    public DateTimeOffset? DeliveredUtc { get; init; }
    public DateTimeOffset? AnsweredUtc { get; init; }
    public string? ResponseKind { get; init; }
    public string ContextKey { get; init; } = string.Empty;
    public long? IntervalId { get; init; }
    public long? ObservationId { get; init; }
    public long? GoalId { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public string EvidenceSummary { get; init; } = string.Empty;
    public double Uncertainty { get; init; }
    public ReminderTone Tone { get; init; } = ReminderTone.Gentle;
    public int? ProposedTargetMinutes { get; init; }
}

public sealed record AdaptationState
{
    public int TimingDelaySeconds { get; init; } = 120;
    public int MinCooldownSeconds { get; init; } = 1800;
    public int DailyCap { get; init; } = 4;
    public ReminderTone CurrentTone { get; init; } = ReminderTone.Gentle;
    public int ConsecutiveIgnored { get; init; }
    public int ConsecutiveUnhelpful { get; init; }
    public string LastChangeReason { get; init; } = "Default conservative starting policy.";
    public DateTimeOffset UpdatedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ReflectionFinding
{
    public long Id { get; init; }
    public string PeriodKey { get; init; } = string.Empty;
    public string FindingKind { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
    public string Question { get; init; } = string.Empty;
    public string EvidenceSummary { get; init; } = string.Empty;
    public int SampleDays { get; init; }
    public double CoverageRatio { get; init; }
    public int? ProposedTargetMinutes { get; init; }
    public string Status { get; init; } = "active";
    public DateTimeOffset CreatedUtc { get; init; }
}
