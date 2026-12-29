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
    /// Returns effective observations for a day, overlaying active sub-interval corrections
    /// without mutating raw observations or ActivityIntervals.
    /// </summary>
    public IReadOnlyList<ContextObservation> GetEffectiveObservationsForDay(DateOnly localDate, TimeZoneInfo timeZone)
    {
        var (startUtc, endUtc, _, _) = DayReportBuilder.GetLocalDayBounds(localDate, timeZone);
        var observations = _store.GetObservationsOverlapping(startUtc, endUtc);
        var corrections = _store.GetActiveCorrectionsOverlapping(startUtc, endUtc);

        if (corrections.Count == 0)
        {
            return observations;
        }

        var result = new List<ContextObservation>(observations.Count);
        foreach (var obs in observations)
        {
            // Find most recent non-undone correction matching this exact interval/span.
            var match = corrections.FirstOrDefault(c =>
                (obs.IntervalId.HasValue && c.IntervalId == obs.IntervalId.Value) &&
                (!c.StartUtc.HasValue || (c.StartUtc.Value <= obs.StartUtc && (!c.EndUtc.HasValue || c.EndUtc.Value >= obs.EndUtc))));

            if (match is not null && match.CorrectedCategory.HasValue)
            {
                result.Add(obs with
                {
                    Category = match.CorrectedCategory.Value,
                    CoarseTopic = match.CorrectedTopic ?? obs.CoarseTopic,
                    Source = ContextSource.UserCorrection,
                    Uncertainty = 0.05,
                    EvidenceSummary = $"Corrected by user to {match.CorrectedCategory.Value}."
                });
            }
            else
            {
                result.Add(obs);
            }
        }

        return result;
    }

    public DailySummary RecomputeDailySummary(DateOnly localDate, TimeZoneInfo timeZone, DateTimeOffset nowUtc, long? expectedGeneration = null)
    {
        var (startUtc, endUtc, _, _) = DayReportBuilder.GetLocalDayBounds(localDate, timeZone);
        var intervals = _store.GetIntervalsOverlapping(startUtc, endUtc);
        var report = DayReportBuilder.Build(localDate, intervals, nowUtc, timeZone);
        var effectiveObs = GetEffectiveObservationsForDay(localDate, timeZone);

        double learning = 0, building = 0, entertainment = 0, other = 0;
        var coveredSeconds = 0.0;

        foreach (var obs in effectiveObs)
        {
            var s = obs.StartUtc < startUtc ? startUtc : obs.StartUtc;
            var e = obs.EndUtc > endUtc ? endUtc : obs.EndUtc;
            var dur = Math.Max(0, (e - s).TotalSeconds);
            if (dur <= 0) continue;

            coveredSeconds += dur;
            switch (obs.Category)
            {
                case ActivityCategory.Learning:
                case ActivityCategory.Research:
                    learning += dur;
                    break;
                case ActivityCategory.Building:
                    building += dur;
                    break;
                case ActivityCategory.Entertainment:
                case ActivityCategory.Distraction:
                    entertainment += dur;
                    break;
                case ActivityCategory.Unknown:
                    break;
                default:
                    other += dur;
                    break;
            }
        }

        var foreground = Math.Max(0, report.ForegroundSeconds);
        var unknown = Math.Max(0, foreground - (learning + building + entertainment + other));
        var coverage = foreground > 0 ? Math.Clamp(coveredSeconds / foreground, 0.0, 1.0) : 0.0;

        var summary = new DailySummary
        {
            LocalDate = localDate,
            LearningSeconds = learning,
            BuildingSeconds = building,
            EntertainmentSeconds = entertainment,
            OtherSeconds = other,
            UnknownSeconds = unknown,
            CoverageRatio = coverage,
            GoalId = GetActiveDailyGoal(localDate)?.Id ?? GetActiveAmbition()?.Id,
            UpdatedUtc = nowUtc.ToUniversalTime()
        };

        _store.UpsertDailySummary(summary, expectedGeneration);
        return summary;
    }
}
