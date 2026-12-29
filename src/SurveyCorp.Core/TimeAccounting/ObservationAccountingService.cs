using SurveyCorp.Core.Models;

namespace SurveyCorp.Core.TimeAccounting;

public sealed record ReconciledContextSegment(
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    ActivityCategory Category,
    string CoarseTopic,
    ContextSource Source,
    long? IntervalId,
    long? GoalId,
    bool IsCorrected,
    bool IsPassiveMedia)
{
    public double DurationSeconds => Math.Max(0, (EndUtc - StartUtc).TotalSeconds);
}

public sealed record ReconciledDayAccounting(
    DateOnly LocalDate,
    double EligibleSeconds,
    double ClassifiedSeconds,
    double UnknownSeconds,
    double LearningSeconds,
    double BuildingSeconds,
    double ResearchSeconds,
    double CommunicationSeconds,
    double EntertainmentSeconds,
    double OtherSeconds,
    double? CoverageRatio,
    IReadOnlyList<ReconciledContextSegment> Segments,
    double PassiveMediaSeconds = 0);

/// <summary>
/// Authoritative Phase 4F time accounting for context observations and partial corrections.
/// Treats point observations as bounded, half-open UTC evidence segments intersected with
/// actual eligible Active foreground intervals.
/// Guarantees:
///   - Known (Classified) + Unknown == Eligible exactly
///   - CoverageRatio = Classified / Eligible (null when Eligible == 0; Unknown NEVER counts as covered!)
///   - Partial sub-interval corrections apply ONLY to their intersecting subspan (latest active wins)
///   - Repeated/stale samples never double-count or stretch past source freshness limits
///   - Excluded, paused, locked, sleeping, and untracked intervals are strictly excluded
/// </summary>
public static class ObservationAccountingService
{
    public static TimeSpan GetFreshnessLimit(ContextSource source) => source switch
    {
        ContextSource.WindowTitle => TimeSpan.FromSeconds(120),
        ContextSource.BrowserExtension => TimeSpan.FromSeconds(120),
        ContextSource.Ocr => TimeSpan.FromSeconds(60),
        ContextSource.UserCorrection => TimeSpan.MaxValue,
        _ => TimeSpan.Zero // AppName alone cannot attest topic continuity
    };

    public static ReconciledDayAccounting ReconcileDay(
        DateOnly localDate,
        TimeZoneInfo timeZone,
        IReadOnlyList<ActivityInterval> intervals,
        IReadOnlyList<ContextObservation> observations,
        IReadOnlyList<IntervalCorrection> corrections,
        DateTimeOffset asOfUtc)
    {
        var (dayStartUtc, dayEndUtc, _, _) = DayReportBuilder.GetLocalDayBounds(localDate, timeZone);
        var clampedAsOf = asOfUtc.ToUniversalTime();
        if (clampedAsOf < dayStartUtc) clampedAsOf = dayStartUtc;
        if (clampedAsOf > dayEndUtc) clampedAsOf = dayEndUtc;

        // 1. Derive authoritative eligible foreground Active spans via DayReportBuilder.
        var report = DayReportBuilder.Build(localDate, intervals, clampedAsOf, timeZone);
        var eligibleSpans = report.Segments
            .Where(s => s.State == ActivityState.Active && s.EndUtc > s.StartUtc)
            .Select(s => (Start: s.StartUtc, End: s.EndUtc))
            .OrderBy(s => s.Start)
            .ToList();

        if (eligibleSpans.Count == 0)
        {
            return new ReconciledDayAccounting(
                localDate, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                CoverageRatio: null,
                Segments: []);
        }

        // 2. Clamp observations to their valid bounded range + source freshness bound.
        var activeObs = new List<(DateTimeOffset Start, DateTimeOffset End, ContextObservation Obs)>();
        foreach (var o in observations)
        {
            var s = o.StartUtc.ToUniversalTime();
            var rawEnd = o.EndUtc.ToUniversalTime();
            if (rawEnd <= s) continue;

            var maxDur = GetFreshnessLimit(o.Source);
            var boundedEnd = maxDur == TimeSpan.MaxValue ? rawEnd : (rawEnd - s > maxDur ? s + maxDur : rawEnd);

            var cs = s < dayStartUtc ? dayStartUtc : s;
            var ce = boundedEnd > clampedAsOf ? clampedAsOf : boundedEnd;
            if (ce > cs)
            {
                activeObs.Add((cs, ce, o));
            }
        }

        // 3. Collect active (non-undone) span corrections.
        var activeCorrections = corrections
            .Where(c => !c.IsUndone && c.CorrectedCategory.HasValue)
            .OrderByDescending(c => c.CreatedUtc)
            .ThenByDescending(c => c.Id)
            .ToList();

        // 4. For each eligible span, build sweep-line partitions across all intersecting observations & corrections.
        var reconciledSegments = new List<ReconciledContextSegment>();

        foreach (var elig in eligibleSpans)
        {
            var boundaries = new SortedSet<DateTimeOffset> { elig.Start, elig.End };

            foreach (var o in activeObs)
            {
                if (o.End > elig.Start && o.Start < elig.End)
                {
                    if (o.Start > elig.Start && o.Start < elig.End) boundaries.Add(o.Start);
                    if (o.End > elig.Start && o.End < elig.End) boundaries.Add(o.End);
                }
            }

            foreach (var c in activeCorrections)
            {
                var cStart = c.StartUtc?.ToUniversalTime() ?? elig.Start;
                var cEnd = c.EndUtc?.ToUniversalTime() ?? elig.End;
                if (cEnd > elig.Start && cStart < elig.End)
                {
                    if (cStart > elig.Start && cStart < elig.End) boundaries.Add(cStart);
                    if (cEnd > elig.Start && cEnd < elig.End) boundaries.Add(cEnd);
                }
            }

            var pts = boundaries.ToArray();
            for (var i = 0; i < pts.Length - 1; i++)
            {
                var ps = pts[i];
                var pe = pts[i + 1];
                if (pe <= ps) continue;

                // Pick latest valid underlying observation covering [ps, pe].
                var obsHit = activeObs
                    .Where(o => o.Start <= ps && o.End >= pe)
                    .OrderByDescending(o => o.Obs.CreatedUtc)
                    .ThenByDescending(o => o.Obs.Id)
                    .FirstOrDefault();

                // Pick latest active explicit correction covering [ps, pe] (supports partial sub-interval overrides
                // AND corrections to eligible-but-unclassified spans!).
                var corrHit = activeCorrections.FirstOrDefault(c =>
                {
                    if (!c.StartUtc.HasValue || !c.EndUtc.HasValue)
                    {
                        return obsHit.Obs?.IntervalId.HasValue == true && c.IntervalId == obsHit.Obs.IntervalId.Value;
                    }

                    var cs = c.StartUtc.Value.ToUniversalTime();
                    var ce = c.EndUtc.Value.ToUniversalTime();
                    return cs <= ps && ce >= pe;
                });

                ActivityCategory cat;
                string topic;
                ContextSource src;
                bool isCorrected;
                bool isPassive = obsHit.Obs?.IsPassiveMedia ?? false;
                long? intervalId = obsHit.Obs?.IntervalId ?? corrHit?.IntervalId;
                long? goalId = obsHit.Obs?.GoalId;

                if (corrHit is not null && corrHit.CorrectedCategory.HasValue)
                {
                    cat = corrHit.CorrectedCategory.Value;
                    topic = corrHit.CorrectedTopic ?? obsHit.Obs?.CoarseTopic ?? "corrected";
                    src = ContextSource.UserCorrection;
                    isCorrected = true;
                }
                else if (obsHit.Obs is not null)
                {
                    cat = obsHit.Obs.Category;
                    topic = obsHit.Obs.CoarseTopic;
                    src = obsHit.Obs.Source;
                    isCorrected = false;
                }
                else
                {
                    cat = ActivityCategory.Unknown;
                    topic = "unclassified";
                    src = ContextSource.AppName;
                    isCorrected = false;
                }

                // Coalesce adjacent identical segments.
                if (reconciledSegments.Count > 0 &&
                    reconciledSegments[^1].EndUtc == ps &&
                    reconciledSegments[^1].Category == cat &&
                    reconciledSegments[^1].IsCorrected == isCorrected &&
                    string.Equals(reconciledSegments[^1].CoarseTopic, topic, StringComparison.OrdinalIgnoreCase) &&
                    reconciledSegments[^1].GoalId == goalId)
                {
                    reconciledSegments[^1] = reconciledSegments[^1] with { EndUtc = pe };
                }
                else
                {
                    reconciledSegments.Add(new ReconciledContextSegment(ps, pe, cat, topic, src, intervalId, goalId, isCorrected, isPassive));
                }
            }
        }

        double eligible = 0, classified = 0, unknown = 0, passive = 0;
        double learning = 0, building = 0, research = 0, comm = 0, ent = 0, other = 0;

        foreach (var seg in reconciledSegments)
        {
            var d = seg.DurationSeconds;
            eligible += d;
            if (seg.IsPassiveMedia)
            {
                passive += d;
            }
            if (seg.Category == ActivityCategory.Unknown)
            {
                unknown += d;
                continue;
            }

            classified += d;
            switch (seg.Category)
            {
                case ActivityCategory.Learning: learning += d; break;
                case ActivityCategory.Building: building += d; break;
                case ActivityCategory.Research: research += d; break;
                case ActivityCategory.Communication: comm += d; break;
                case ActivityCategory.Entertainment:
                case ActivityCategory.Distraction: ent += d; break;
                default: other += d; break;
            }
        }

        double? coverage = eligible > 0 ? Math.Clamp(classified / eligible, 0.0, 1.0) : null;

        return new ReconciledDayAccounting(
            localDate,
            eligible,
            classified,
            unknown,
            learning,
            building,
            research,
            comm,
            ent,
            other,
            coverage,
            reconciledSegments,
            passive);
    }
}
