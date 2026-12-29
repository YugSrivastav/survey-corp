using SurveyCorp.Core.Models;

namespace SurveyCorp.Core.Storage;

public interface IActivityStore
{
    void Initialize();
    long InsertInterval(ActivityInterval interval);
    void UpdateIntervalEnd(long id, DateTimeOffset endUtc, bool isClosed, string? evidenceSource = null);
    void UpdateIntervalStateAndEnd(long id, ActivityState state, string? appName, DateTimeOffset endUtc, bool isClosed, string? evidenceSource = null);
    IReadOnlyList<ActivityInterval> GetOpenIntervals();
    IReadOnlyList<ActivityInterval> GetIntervalsOverlapping(DateTimeOffset startUtc, DateTimeOffset endUtc);
    void DeleteAllActivityData();
    void InsertCorrection(IntervalCorrection correction);
    IReadOnlyList<IntervalCorrection> GetCorrectionsForInterval(long intervalId);
}
