namespace SurveyCorp.Core.Models;

/// <summary>
/// Immutable factual observation of a single time interval.
/// Timestamps are stored in UTC. App identity is intentionally null for non-foreground
/// states and for excluded intervals.
/// </summary>
public sealed record ActivityInterval
{
    public long Id { get; init; }
    public DateTimeOffset StartUtc { get; init; }
    public DateTimeOffset EndUtc { get; init; }
    public ActivityState State { get; init; }

    /// <summary>
    /// Normalized executable/application name (no window titles, URLs, or full paths).
    /// Null for Paused, Locked, Sleeping, Excluded, and Untracked intervals.
    /// </summary>
    public string? AppName { get; init; }

    /// <summary>
    /// Short factual source tag describing why the interval was created or closed
    /// (e.g., "foreground", "idle-check", "lock", "suspend", "resume", "pause", "checkpoint", "crash-recovery").
    /// </summary>
    public string EvidenceSource { get; init; } = "system";

    /// <summary>
    /// False while the interval is currently open and being checkpointed.
    /// </summary>
    public bool IsClosed { get; init; }

    public double DurationSeconds => Math.Max(0, (EndUtc - StartUtc).TotalSeconds);
}
