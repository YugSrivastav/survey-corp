namespace SurveyCorp.Core.Models;

/// <summary>
/// Reserved schema link for user corrections or goal-alignment labels.
/// Never rewrites the original ActivityInterval observation.
/// Extended in schema v2 to support optional sub-interval scope, undo, and remembered preferences.
/// </summary>
public sealed record IntervalCorrection
{
    public long Id { get; init; }
    public long IntervalId { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public string Label { get; init; } = string.Empty;
    public string? Note { get; init; }

    // v2 fields (nullable for backward compatibility with v1 rows)
    public DateTimeOffset? StartUtc { get; init; }
    public DateTimeOffset? EndUtc { get; init; }
    public ActivityCategory? PreviousCategory { get; init; }
    public ActivityCategory? CorrectedCategory { get; init; }
    public string? PreviousTopic { get; init; }
    public string? CorrectedTopic { get; init; }
    public bool RememberPreference { get; init; }
    public bool IsUndone { get; init; }
    public DateTimeOffset? UndoneUtc { get; init; }
}
