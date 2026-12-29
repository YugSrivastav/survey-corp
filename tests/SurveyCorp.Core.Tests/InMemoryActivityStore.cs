using SurveyCorp.Core.Models;
using SurveyCorp.Core.Storage;
using SurveyCorp.Core.TimeAccounting;

namespace SurveyCorp.Core.Tests;

internal sealed class InMemoryActivityStore : IActivityStore
{
    private readonly List<ActivityInterval> _intervals = [];
    private readonly List<IntervalCorrection> _corrections = [];
    private long _nextId = 1;
    private long _nextCorrectionId = 1;

    public IReadOnlyList<ActivityInterval> AllIntervals => _intervals;

    public void Initialize() { }

    public long InsertInterval(ActivityInterval interval)
    {
        var id = _nextId++;
        _intervals.Add(interval with { Id = id });
        return id;
    }

    public void UpdateIntervalEnd(long id, DateTimeOffset endUtc, bool isClosed, string? evidenceSource = null)
    {
        var idx = _intervals.FindIndex(x => x.Id == id);
        if (idx < 0) return;
        var existing = _intervals[idx];
        _intervals[idx] = existing with
        {
            EndUtc = endUtc,
            IsClosed = isClosed,
            EvidenceSource = evidenceSource ?? existing.EvidenceSource
        };
    }

    public void UpdateIntervalStateAndEnd(long id, ActivityState state, string? appName, DateTimeOffset endUtc, bool isClosed, string? evidenceSource = null)
    {
        var idx = _intervals.FindIndex(x => x.Id == id);
        if (idx < 0) return;
        var existing = _intervals[idx];
        _intervals[idx] = existing with
        {
            State = state,
            AppName = appName,
            EndUtc = endUtc,
            IsClosed = isClosed,
            EvidenceSource = evidenceSource ?? existing.EvidenceSource
        };
    }

    public IReadOnlyList<ActivityInterval> GetOpenIntervals() =>
        _intervals.Where(x => !x.IsClosed).OrderBy(x => x.StartUtc).ThenBy(x => x.Id).ToList();

    public IReadOnlyList<ActivityInterval> GetIntervalsOverlapping(DateTimeOffset startUtc, DateTimeOffset endUtc) =>
        _intervals.Where(x => x.EndUtc > startUtc && x.StartUtc < endUtc).OrderBy(x => x.StartUtc).ThenBy(x => x.Id).ToList();

    public void DeleteAllActivityData()
    {
        _intervals.Clear();
        _corrections.Clear();
    }

    public void InsertCorrection(IntervalCorrection correction)
    {
        _corrections.Add(correction with { Id = _nextCorrectionId++ });
    }

    public IReadOnlyList<IntervalCorrection> GetCorrectionsForInterval(long intervalId) =>
        _corrections.Where(x => x.IntervalId == intervalId).ToList();
}
