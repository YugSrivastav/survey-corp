using SurveyCorp.Core.Models;
using SurveyCorp.Core.Storage;
using SurveyCorp.Core.TimeAccounting;

namespace SurveyCorp.Core.Memory;

/// <summary>
/// Manages Goals, sub-interval / full-interval corrections, undo, remembered preferences,
/// and recomputation of compact daily summaries without rewriting factual ActivityIntervals.
/// </summary>
public sealed class MemoryAndCorrectionService
{
    private readonly SqliteActivityStore _store;

    public MemoryAndCorrectionService(SqliteActivityStore store)
    {
        _store = store;
    }

    public GoalItem? GetActiveDailyGoal(DateOnly localDate)
    {
        var goals = _store.GetGoals(includeArchived: false);
        return goals
            .Where(g => g.Kind == GoalKind.Daily && g.Status == GoalStatus.Active)
            .Where(g => g.TargetDate is null || g.TargetDate == localDate)
            .OrderByDescending(g => g.TargetDate.HasValue)
            .ThenByDescending(g => g.UpdatedUtc)
            .FirstOrDefault();
    }

    public GoalItem? GetActiveAmbition()
    {
        return _store.GetGoals(includeArchived: false)
            .Where(g => g.Kind == GoalKind.Ambition && g.Status == GoalStatus.Active)
            .OrderByDescending(g => g.UpdatedUtc)
            .FirstOrDefault();
    }

    public long ApplyCorrection(
        long intervalId,
        ContextObservation? observation,
        ActivityCategory correctedCategory,
        string? correctedTopic,
        bool rememberPreference,
        string? note,
        DateTimeOffset nowUtc)
    {
        var utc = nowUtc.ToUniversalTime();
        var corr = new IntervalCorrection
        {
            IntervalId = intervalId,
            CreatedUtc = utc,
            Label = $"{correctedCategory}:{correctedTopic ?? observation?.CoarseTopic ?? "unknown"}",
            Note = note,
            StartUtc = observation?.StartUtc,
            EndUtc = observation?.EndUtc,
            PreviousCategory = observation?.Category,
            CorrectedCategory = correctedCategory,
            PreviousTopic = observation?.CoarseTopic,
            CorrectedTopic = correctedTopic ?? observation?.CoarseTopic,
            RememberPreference = rememberPreference,
            IsUndone = false
        };

        var corrId = _store.InsertCorrectionReturningId(corr);

        if (rememberPreference)
        {
            var topic = correctedTopic ?? observation?.CoarseTopic ?? "unknown";
            _store.InsertPreference(new LearnedPreference
            {
                AppName = observation?.AppName,
                CoarseTopic = topic,
                Source = ContextSource.UserCorrection,
                PreferredCategory = correctedCategory,
                Confidence = 0.90,
                EvidenceCount = 1,
                LastConfirmedUtc = utc,
                SourceCorrectionId = corrId,
                IsActive = true
            });
        }

        // Recompute affected day summary immediately.
        var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(observation?.StartUtc ?? utc, TimeZoneInfo.Local).DateTime);
        RecomputeDailySummary(localDate, TimeZoneInfo.Local, utc);

        return corrId;
    }

    public void UndoCorrection(long correctionId, DateOnly affectedLocalDate, DateTimeOffset nowUtc)
    {
        _store.UndoCorrection(correctionId, nowUtc.ToUniversalTime());
        RecomputeDailySummary(affectedLocalDate, TimeZoneInfo.Local, nowUtc.ToUniversalTime());
    }

    /// <summary>
    /// Returns effective context observations for a day, properly splitting partial sub-interval
    /// corrections via ObservationAccountingService without mutating factual observations.
    /// </summary>
    public IReadOnlyList<ContextObservation> GetEffectiveObservationsForDay(DateOnly localDate, TimeZoneInfo timeZone)
    {
        var (startUtc, endUtc, _, _) = DayReportBuilder.GetLocalDayBounds(localDate, timeZone);
        var intervals = _store.GetIntervalsOverlapping(startUtc, endUtc);
        var observations = _store.GetObservationsOverlapping(startUtc, endUtc);
        var corrections = _store.GetActiveCorrectionsOverlapping(startUtc, endUtc);

        if (corrections.Count == 0)
        {
            return observations;
        }

        if (intervals.Count == 0)
        {
            return observations;
        }

        var acct = ObservationAccountingService.ReconcileDay(localDate, timeZone, intervals, observations, corrections, endUtc);
        return acct.Segments.Select((seg, idx) => new ContextObservation
        {
            Id = -(idx + 1),
            IntervalId = seg.IntervalId,
            StartUtc = seg.StartUtc,
            EndUtc = seg.EndUtc,
            Source = seg.Source,
            Category = seg.Category,
            CoarseTopic = seg.CoarseTopic,
            Uncertainty = seg.IsCorrected ? 0.05 : (seg.Category == ActivityCategory.Unknown ? 0.90 : 0.30),
            IsPassiveMedia = seg.IsPassiveMedia,
            GoalId = seg.GoalId,
            EvidenceSummary = seg.IsCorrected
                ? $"Corrected by user to {seg.Category}."
                : $"Observed via {seg.Source}.",
            CreatedUtc = seg.StartUtc
        }).ToList();
    }

    public DailySummary RecomputeDailySummary(DateOnly localDate, TimeZoneInfo timeZone, DateTimeOffset nowUtc, long? expectedGeneration = null)
    {
        var (startUtc, endUtc, _, _) = DayReportBuilder.GetLocalDayBounds(localDate, timeZone);
        var intervals = _store.GetIntervalsOverlapping(startUtc, endUtc);
        var observations = _store.GetObservationsOverlapping(startUtc, endUtc);
        var corrections = _store.GetActiveCorrectionsOverlapping(startUtc, endUtc);

        var acct = ObservationAccountingService.ReconcileDay(localDate, timeZone, intervals, observations, corrections, nowUtc);
        var activeGoal = GetActiveDailyGoal(localDate) ?? GetActiveAmbition();

        var summary = new DailySummary
        {
            LocalDate = localDate,
            LearningSeconds = acct.LearningSeconds + acct.ResearchSeconds,
            BuildingSeconds = acct.BuildingSeconds,
            EntertainmentSeconds = acct.EntertainmentSeconds,
            OtherSeconds = acct.CommunicationSeconds + acct.OtherSeconds,
            UnknownSeconds = acct.UnknownSeconds,
            CoverageRatio = acct.CoverageRatio ?? 0.0,
            GoalId = activeGoal?.Id,
            UpdatedUtc = nowUtc.ToUniversalTime()
        };

        _store.UpsertDailySummary(summary, expectedGeneration);
        return summary;
    }
}
