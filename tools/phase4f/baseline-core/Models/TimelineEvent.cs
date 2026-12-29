namespace SurveyCorp.Core.Models;

public enum TimelineEventKind
{
    TrackingStarted,
    ForegroundChanged,
    IdleStarted,
    IdleEnded,
    Paused,
    Resumed,
    SessionLocked,
    SessionUnlocked,
    SystemSuspended,
    SystemResumed,
    Checkpoint,
    Shutdown,
    ExclusionsChanged
}

public sealed record TimelineEvent(
    TimelineEventKind Kind,
    DateTimeOffset TimestampUtc,
    string? AppName = null,
    string? EvidenceSource = null);
