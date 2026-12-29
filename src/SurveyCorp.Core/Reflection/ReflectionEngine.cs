using SurveyCorp.Core.Models;
using SurveyCorp.Core.Storage;

namespace SurveyCorp.Core.Reflection;

public sealed record ResourceSnapshot(
    bool IsOnAcPower,
    TimeSpan IdleDuration,
    double AverageCpuPercent30s,
    double AvailableRamMb,
    bool IsPlayingMedia,
    bool IsPresentationOrGaming,
    bool IsUserPausedOrLockedOrSleeping,
    bool IsUnknownState = false);

public static class ResourceGate
{
    public static (bool IsEligible, string Reason) Evaluate(ResourceSnapshot snap, AppSettings settings)
    {
        if (snap.IsUserPausedOrLockedOrSleeping)
            return (false, "Paused, locked, or sleeping.");
        if (snap.IsUnknownState)
            return (false, "System resource state is unknown.");
        if (!snap.IsOnAcPower)
            return (false, "Not on AC power.");
        if (snap.IsPlayingMedia)
            return (false, "Media playback active.");
        if (snap.IsPresentationOrGaming)
            return (false, "Presentation or gaming mode active.");
        if (snap.IdleDuration.TotalSeconds < settings.ReflectionIdleSeconds)
            return (false, $"Idle below {settings.ReflectionIdleSeconds}s threshold.");
        if (snap.AverageCpuPercent30s >= settings.ReflectionMaxCpuPercent)
            return (false, $"CPU {snap.AverageCpuPercent30s:F1}% >= {settings.ReflectionMaxCpuPercent:F1}% limit.");
        if (snap.AvailableRamMb < settings.ReflectionMinAvailableRamMb)
            return (false, $"Available RAM {snap.AvailableRamMb:F0} MB < {settings.ReflectionMinAvailableRamMb:F0} MB limit.");

        return (true, "Eligible for background reflection.");
    }
}

/// <summary>
/// Bounded, cancellable multi-day reflection analyzer.
/// Compares learning vs building time across multiple days, reports sample size and coverage,
/// suppresses weak or contradictory conclusions, and checkpoints progress between batches.
/// </summary>
public sealed class ReflectionEngine
{
    private readonly SqliteActivityStore _store;

    public ReflectionEngine(SqliteActivityStore store)
    {
        _store = store;
    }

    public ReflectionFinding? RunBoundedReflection(
        DateOnly endDate,
        int windowDays,
        Func<ResourceSnapshot> snapshotProvider,
        AppSettings settings,
        CancellationToken ct,
        DateTimeOffset nowUtc)
    {
        var startDate = endDate.AddDays(-(windowDays - 1));
        var periodKey = $"{startDate:yyyy-MM-dd}..{endDate:yyyy-MM-dd}";
        var generation = _store.DataGeneration;

        var existingJob = _store.GetReflectionJob(periodKey);
        var cursorDay = existingJob?.CursorDay ?? startDate;
        if (existingJob?.Status == "completed")
        {
            return null;
        }

        var summaries = new List<DailySummary>();
        var day = cursorDay;

        while (day <= endDate)
        {
            if (ct.IsCancellationRequested)
            {
                _store.SaveReflectionJobCheckpoint(periodKey, startDate, endDate, "cancelled", day, nowUtc);
                return null;
            }

            var (eligible, _) = ResourceGate.Evaluate(snapshotProvider(), settings);
            if (!eligible)
            {
                _store.SaveReflectionJobCheckpoint(periodKey, startDate, endDate, "cancelled", day, nowUtc);
                return null;
            }

            _store.SaveReflectionJobCheckpoint(periodKey, startDate, endDate, "running", day, nowUtc);
            day = day.AddDays(1);
        }

        summaries.AddRange(_store.GetDailySummaries(startDate, endDate));
        _store.SaveReflectionJobCheckpoint(periodKey, startDate, endDate, "completed", endDate, nowUtc);

        var finding = AnalyzeLearningVsBuilding(periodKey, summaries, nowUtc);
        if (finding is null)
        {
            return null;
        }

        var insertedId = _store.InsertReflectionFindingIfUnique(finding, generation);
        return insertedId.HasValue ? finding with { Id = insertedId.Value } : null;
    }

    public static ReflectionFinding? AnalyzeLearningVsBuilding(
        string periodKey,
        IReadOnlyList<DailySummary> summaries,
        DateTimeOffset nowUtc)
    {
        var activeDays = summaries.Where(s => (s.LearningSeconds + s.BuildingSeconds) > 0).ToList();
        if (activeDays.Count < 4)
        {
            // Insufficient multi-day evidence: suppress conclusion.
            return null;
        }

        var totalLearningSec = activeDays.Sum(s => s.LearningSeconds);
        var totalBuildingSec = activeDays.Sum(s => s.BuildingSeconds);
        var avgCoverage = activeDays.Average(s => s.CoverageRatio);

        if (avgCoverage < 0.45)
        {
            // Coverage too sparse to draw a grounded pattern.
            return null;
        }

        var learnHours = totalLearningSec / 3600.0;
        var buildHours = totalBuildingSec / 3600.0;
        var buildMinutes = totalBuildingSec / 60.0;

        // Require substantial learning and clear imbalance (learning >= 3x building and learning >= 5h).
        if (learnHours < 5.0 || totalLearningSec < totalBuildingSec * 3.0)
        {
            return null;
        }

        // Check if days are contradictory (e.g., half the days actually had more building than learning).
        var buildHeavyDays = activeDays.Count(s => s.BuildingSeconds > s.LearningSeconds);
        if (buildHeavyDays >= activeDays.Count / 2.0)
        {
            return null;
        }

        var proposedMinutes = 45;
        return new ReflectionFinding
        {
            PeriodKey = periodKey,
            FindingKind = "learning-vs-building-gap",
            Summary = $"Across {activeDays.Count} observed days ({periodKey}), you spent ~{learnHours:F1}h learning and ~{buildMinutes:F0}m building.",
            Question = "What got in the way of applying what you studied? Would a smaller daily building target (like 45m) help tomorrow?",
            EvidenceSummary = $"Sample: {activeDays.Count} days | Avg coverage: {avgCoverage * 100:F0}% | Learning: {learnHours:F1}h | Building: {buildHours:F2}h. Does not include offline work.",
            SampleDays = activeDays.Count,
            CoverageRatio = avgCoverage,
            ProposedTargetMinutes = proposedMinutes,
            Status = "active",
            CreatedUtc = nowUtc.ToUniversalTime()
        };
    }
}
