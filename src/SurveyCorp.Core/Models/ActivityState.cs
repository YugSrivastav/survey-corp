namespace SurveyCorp.Core.Models;

/// <summary>
/// Observed state of a laptop time interval.
/// Kept strictly factual; productivity judgments belong in future correction/label records.
/// </summary>
public enum ActivityState
{
    Active = 0,
    IdleEstimate = 1,
    Paused = 2,
    Locked = 3,
    Sleeping = 4,
    Excluded = 5,
    Untracked = 6
}
