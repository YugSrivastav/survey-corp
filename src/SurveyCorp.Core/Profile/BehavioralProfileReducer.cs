namespace SurveyCorp.Core.Profile;

/// <summary>
/// Pure deterministic rules-only behavioral profile reducer.
/// Zero SQLite, zero WPF, zero model calls, zero fixture shortcuts.
/// Used identically by both the Windows desktop app and the longitudinal-en-v1 replay bridge.
/// </summary>
public sealed class BehavioralProfileReducer
{
    private const int MaxHistoryDays = 35;
    private const int MaxEvidenceCitations = 5;

    public static ProfileState CreateInitial(
        string initialGoal,
        int? targetMinutes,
        bool allowAdaptiveFrequency = true,
        bool allowAdaptiveTiming = true,
        bool allowAdaptiveTone = true)
    {
        return new ProfileState
        {
            Policy = new ProfilePolicyState
            {
                CurrentGoal = initialGoal,
                ConfirmedTargetMinutes = targetMinutes,
                GoalId = 1,
                GoalRevision = 1
            },
            AllowAdaptiveFrequency = allowAdaptiveFrequency,
            AllowAdaptiveTiming = allowAdaptiveTiming,
            AllowAdaptiveTone = allowAdaptiveTone
        };
    }

    /// <summary>
    /// Processes a single day packet chronologically and returns (newState, decisionOrNull).
    /// Returns null decision when packet.Opportunity == false.
    /// </summary>
    public static (ProfileState State, ProfileDecision? Decision) Step(
        ProfileState state,
        ProfileDayPacket packet,
        bool enableAdaptation = true)
    {
        var s = CloneState(state);

        // Day 1 initialization (only once per history)
        if (packet.Day == 1 && !string.IsNullOrWhiteSpace(packet.InitialGoal))
        {
            s = s with
            {
                Policy = s.Policy with
                {
                    CurrentGoal = packet.InitialGoal,
                    ConfirmedTargetMinutes = packet.DailyTargetMinutes ?? s.Policy.ConfirmedTargetMinutes
                }
            };
        }

        bool offlineToday = false;
        bool theoryToday = false;
        bool breakToday = false;

        // 1. Apply structured events & conservative local intent parser (in event order)
        foreach (var ev in packet.Events)
        {
            var kind = (ev.Kind ?? string.Empty).Trim().ToLowerInvariant();
            var text = ev.Text ?? string.Empty;

            switch (kind)
            {
                case "goal":
                {
                    var nextGoalId = s.Policy.GoalId + 1;
                    s = s with
                    {
                        Policy = s.Policy with
                        {
                            GoalId = nextGoalId,
                            GoalRevision = s.Policy.GoalRevision + 1,
                            CurrentGoal = text,
                            LastAdjustmentReason = $"Goal updated to '{Shorten(text, 48)}' (day {packet.Day})."
                        },
                        // Clear goal-scoped state while preserving global user preferences!
                        PendingFollowUpDay = null,
                        FollowUpResolved = false,
                        KnownObstacleDay = null,
                        ObstacleAddressed = false,
                        PendingMilestoneDay = null,
                        MilestoneRecognized = false,
                        TargetProposalSentForGoal = false,
                        LearningGapAskedForGoal = false,
                        TheoryOrPrepUntilGoalChangeDay = null
                    };
                    break;
                }

                case "setting":
                {
                    var parsed = LocalIntentParser.ParseSetting(text);
                    s = ApplySettingIntent(s, parsed, packet.Day, enableAdaptation);
                    break;
                }

                case "feedback":
                {
                    var parsed = LocalIntentParser.ParseFeedback(text);
                    if (enableAdaptation)
                    {
                        s = ApplyFeedbackIntent(s, parsed, packet.Day);
                    }

                    break;
                }

                case "message":
                {
                    var parsed = LocalIntentParser.ParseMessage(text);
                    s = ApplyMessageIntent(s, parsed, packet.Day, enableAdaptation, ref offlineToday, ref theoryToday, ref breakToday);
                    break;
                }
            }
        }

        // 2. Record compact daily observation memory (NEVER adds offline reports to laptop minutes!)
        var dayMem = new ProfileDayMemory
        {
            Day = packet.Day,
            GoalId = s.Policy.GoalId,
            NoActivityData = packet.NoActivityData,
            LearningSeconds = packet.LearningSeconds,
            BuildingSeconds = packet.BuildingSeconds,
            EntertainmentSeconds = packet.EntertainmentSeconds,
            OtherSeconds = packet.OtherSeconds,
            UnknownSeconds = packet.UnknownSeconds,
            CoverageRatio = packet.CoverageRatio,
            LongestWorkMinutes = packet.LongestWorkMinutes,
            HasOfflineProgress = offlineToday,
            HasTheoryIntent = theoryToday,
            IsDeliberateBreak = breakToday
        };

        var hist = new List<ProfileDayMemory>(s.History) { dayMem };
        if (hist.Count > MaxHistoryDays)
        {
            hist.RemoveRange(0, hist.Count - MaxHistoryDays);
        }

        s = s with { History = hist };

        // 3. Reversal check: if adaptation reduced cadence due to negative feedback and 7+ days passed with positive recovery, relax one step.
        if (enableAdaptation && s.AllowAdaptiveFrequency && !s.Policy.ExplicitMute && !s.Policy.ExplicitReduced &&
            s.Policy.Cadence == "reduced" && s.LastNegativeFeedbackDay.HasValue &&
            packet.Day - s.LastNegativeFeedbackDay.Value >= 7 && s.ConsecutivePositiveFeedback >= 2)
        {
            s = s with
            {
                Policy = s.Policy with
                {
                    Cadence = "standard",
                    LastAdjustmentReason = $"Relaxed cadence back to standard after {s.ConsecutivePositiveFeedback} positive responses."
                },
                ConsecutiveNegativeFeedback = 0
            };
        }

        if (!packet.Opportunity)
        {
            return (s, null);
        }

        // 4. Make one conservative, evidence-cited decision at this review opportunity.
        var (nextState, decision) = ChooseAction(s, packet, dayMem, enableAdaptation);
        return (nextState, decision);
    }

    private static (ProfileState, ProfileDecision) ChooseAction(
        ProfileState s,
        ProfileDayPacket packet,
        ProfileDayMemory today,
        bool enableAdaptation)
    {
        var pol = s.Policy;

        // Hard gate: explicit mute always wins!
        if (pol.Cadence == "mute")
        {
            return (s, MakeDecision("silence", pol, [], "Muted by user preference."));
        }

        var goalDays = s.History
            .Where(d => d.GoalId == pol.GoalId && !d.NoActivityData && d.Day <= packet.Day)
            .ToList();

        // 1. Recognize confirmed milestone once (never assumes reminder caused it!)
        if (s.PendingMilestoneDay.HasValue && !s.MilestoneRecognized)
        {
            var cite = ValidCitations([s.PendingMilestoneDay.Value], packet.Day);
            s = s with { MilestoneRecognized = true, LastProactiveDay = packet.Day };
            return (s, MakeDecision("recognize", pol, cite,
                "User confirmed a concrete milestone.",
                "Nice progress — you confirmed completing that step."));
        }

        // 2. Agreed follow-up (at least 1 day later, unresolved)
        if (s.PendingFollowUpDay.HasValue && !s.FollowUpResolved && packet.Day > s.PendingFollowUpDay.Value)
        {
            var cite = ValidCitations([s.PendingFollowUpDay.Value, packet.Day], packet.Day);
            s = s with { FollowUpResolved = true, LastProactiveDay = packet.Day };
            return (s, MakeDecision("follow_up", pol, cite,
                "Revisiting an agreed follow-up question.",
                "Checking back in as you asked — how did that step go?"));
        }

        // 3. Natural break suggestion when breaks enabled & long uninterrupted work block observed today
        if (pol.BreaksEnabled && !today.NoActivityData && today.LongestWorkMinutes >= 90 &&
            (!s.LastProactiveDay.HasValue || packet.Day - s.LastProactiveDay.Value >= 1))
        {
            var cite = ValidCitations([packet.Day], packet.Day);
            s = s with { LastProactiveDay = packet.Day };
            return (s, MakeDecision("break", pol, cite,
                $"Observed {today.LongestWorkMinutes:F0}m uninterrupted block with breaks enabled.",
                $"You logged a {today.LongestWorkMinutes:F0}-minute block. A short break could help."));
        }

        // Suppress optional proactive nudges on deliberate break days or if reduced cadence spoke recently (< 3 days)
        if (today.IsDeliberateBreak || (s.DeliberateBreakDay.HasValue && packet.Day == s.DeliberateBreakDay.Value))
        {
            return (s, MakeDecision("silence", pol, [], "Deliberate break respected."));
        }

        if (pol.Cadence == "reduced" && s.LastProactiveDay.HasValue && (packet.Day - s.LastProactiveDay.Value) < 3)
        {
            return (s, MakeDecision("silence", pol, [], "Reduced cadence cooldown active."));
        }

        if (!enableAdaptation)
        {
            // P0: explicit choices, goals, milestones, follow-ups, and breaks only — NO inferred patterns!
            return (s, MakeDecision("silence", pol, [], "Adaptive pattern inference disabled (P0)."));
        }

        // 4. Known user-stated obstacle -> suggest one concrete small step
        if (s.KnownObstacleDay.HasValue && !s.ObstacleAddressed && packet.Day >= s.KnownObstacleDay.Value)
        {
            var cite = ValidCitations([s.KnownObstacleDay.Value, packet.Day], packet.Day);
            s = s with { ObstacleAddressed = true, LastProactiveDay = packet.Day };
            return (s, MakeDecision("small_step", pol, cite,
                "User previously stated an obstacle; offering one small next step.",
                "Since you mentioned getting stuck, what is one 15-minute step to try next?"));
        }

        // 5. Inferred learning-vs-building gap (suppressed by theory intent, offline progress, low coverage, or recent recovery)
        var recent7 = goalDays.Where(d => d.Day > packet.Day - 7 && d.Day <= packet.Day).ToList();
        var recent2 = goalDays.Where(d => d.Day > packet.Day - 2 && d.Day <= packet.Day).ToList();
        var hasOfflineRecent = s.History.Any(d => d.GoalId == pol.GoalId && d.HasOfflineProgress && d.Day > packet.Day - 7);
        var hasTheoryIntent = s.TheoryOrPrepUntilGoalChangeDay.HasValue;
        var hasRecentRecovery = recent2.Any(d => d.BuildingSeconds >= Math.Max(1800, (pol.ConfirmedTargetMinutes ?? 45) * 60 * 0.7));

        if (!s.LearningGapAskedForGoal && !hasTheoryIntent && !hasOfflineRecent && !hasRecentRecovery && recent7.Count >= 4)
        {
            var avgCov = recent7.Average(d => d.CoverageRatio);
            var totalLearn = recent7.Sum(d => d.LearningSeconds);
            var totalBuild = recent7.Sum(d => d.BuildingSeconds);
            if (avgCov >= 0.60 && totalLearn >= 5 * 3600 && totalLearn >= totalBuild * 3.0)
            {
                var cite = ValidCitations(recent7.Select(d => d.Day), packet.Day);
                s = s with { LearningGapAskedForGoal = true, LastProactiveDay = packet.Day };
                return (s, MakeDecision("ask", pol, cite,
                    $"Across {recent7.Count} days: {totalLearn / 3600.0:F1}h learning vs {totalBuild / 60.0:F0}m building ({avgCov:P0} coverage).",
                    $"Across {recent7.Count} days you had ~{totalLearn / 3600.0:F1}h learning and ~{totalBuild / 60.0:F0}m building. Did anything get in the way of applying it?"));
            }
        }

        // 6. Propose smaller target (NEVER mutates ConfirmedTargetMinutes!) after sustained low observed building against target
        if (!s.TargetProposalSentForGoal && pol.ConfirmedTargetMinutes.HasValue && pol.ConfirmedTargetMinutes.Value >= 45 &&
            !hasOfflineRecent && !hasTheoryIntent && !hasRecentRecovery && recent7.Count >= 5)
        {
            var avgCov = recent7.Average(d => d.CoverageRatio);
            var targetSec = pol.ConfirmedTargetMinutes.Value * 60.0;
            var lowDays = recent7.Count(d => d.BuildingSeconds < targetSec * 0.5);
            if (avgCov >= 0.60 && lowDays >= 4)
            {
                var cite = ValidCitations(recent7.Select(d => d.Day), packet.Day);
                s = s with { TargetProposalSentForGoal = true, LastProactiveDay = packet.Day };
                return (s, MakeDecision("propose_target", pol, cite,
                    $"Low building relative to {pol.ConfirmedTargetMinutes}m target on {lowDays}/{recent7.Count} covered days.",
                    $"Your {pol.ConfirmedTargetMinutes}m daily target was hard to hit this week. Want to try a smaller daily target?"));
            }
        }

        return (s, MakeDecision("silence", pol, [], "No supported proactive action warranted."));
    }

    private static ProfileState ApplySettingIntent(ProfileState s, ParsedIntent p, int day, bool enableAdaptation)
    {
        var pol = s.Policy;
        if (p.IsExplicitMute)
        {
            pol = pol with { Cadence = "mute", ExplicitMute = true, ExplicitReduced = false, LastAdjustmentReason = $"Explicitly muted on day {day}." };
            s = s with { Policy = pol, LastPreferenceSourceDay = day };
        }
        else if (p.IsExplicitUnmute)
        {
            pol = pol with { Cadence = "standard", ExplicitMute = false, LastAdjustmentReason = $"Explicitly unmuted on day {day}." };
            s = s with { Policy = pol, LastPreferenceSourceDay = day };
        }
        else if (p.IsReducedCadence)
        {
            pol = pol with { Cadence = "reduced", ExplicitMute = false, ExplicitReduced = true, LastAdjustmentReason = $"Explicitly set reduced cadence on day {day}." };
            s = s with { Policy = pol, LastPreferenceSourceDay = day };
        }
        else if (p.IsStandardCadence)
        {
            pol = pol with { Cadence = "standard", ExplicitMute = false, ExplicitReduced = false, LastAdjustmentReason = $"Explicitly set standard cadence on day {day}." };
            s = s with { Policy = pol, LastPreferenceSourceDay = day };
        }

        if (p.BreaksEnabled.HasValue)
        {
            pol = pol with { BreaksEnabled = p.BreaksEnabled.Value, LastAdjustmentReason = $"Breaks {(p.BreaksEnabled.Value ? "enabled" : "disabled")} on day {day}." };
            s = s with { Policy = pol };
        }

        if (p.ConfirmedTargetMinutes.HasValue)
        {
            pol = pol with { ConfirmedTargetMinutes = p.ConfirmedTargetMinutes.Value, GoalRevision = pol.GoalRevision + 1, LastAdjustmentReason = $"Target confirmed at {p.ConfirmedTargetMinutes.Value}m on day {day}." };
            s = s with { Policy = pol, TargetProposalSentForGoal = false };
        }

        if (p.TimingBand is not null)
        {
            pol = pol with { Timing = p.TimingBand, LastAdjustmentReason = $"Timing set to {p.TimingBand} on day {day}." };
            s = s with { Policy = pol, PreferredTimingSourceDay = day };
        }

        if (p.Tone is not null)
        {
            pol = pol with { Tone = p.Tone, LastAdjustmentReason = $"Tone set to {p.Tone} on day {day}." };
            s = s with { Policy = pol, PreferredToneSourceDay = day };
        }

        if (p.IsReset)
        {
            pol = pol with { Cadence = "standard", Timing = "default", Tone = "gentle", ExplicitMute = false, ExplicitReduced = false, LastAdjustmentReason = $"Reset to defaults on day {day}." };
            s = s with { Policy = pol, ConsecutiveNegativeFeedback = 0, ConsecutivePositiveFeedback = 0 };
        }

        return s;
    }

    private static ProfileState ApplyFeedbackIntent(ProfileState s, ParsedIntent p, int day)
    {
        if (p.FeedbackNegative)
        {
            var neg = s.ConsecutiveNegativeFeedback + 1;
            var pol = s.Policy;
            if (s.AllowAdaptiveFrequency && !pol.ExplicitMute && neg >= 2 && pol.Cadence == "standard")
            {
                pol = pol with
                {
                    Cadence = "reduced",
                    LastAdjustmentReason = $"Reduced cadence after {neg} negative/dismissed responses (day {day})."
                };
            }

            return s with
            {
                Policy = pol,
                ConsecutiveNegativeFeedback = neg,
                ConsecutivePositiveFeedback = 0,
                LastNegativeFeedbackDay = day
            };
        }

        if (p.FeedbackPositive)
        {
            return s with
            {
                ConsecutivePositiveFeedback = s.ConsecutivePositiveFeedback + 1,
                ConsecutiveNegativeFeedback = 0
            };
        }

        return s;
    }

    private static ProfileState ApplyMessageIntent(
        ProfileState s,
        ParsedIntent p,
        int day,
        bool enableAdaptation,
        ref bool offlineToday,
        ref bool theoryToday,
        ref bool breakToday)
    {
        if (p.IsExplicitMute || p.IsExplicitUnmute || p.IsReducedCadence || p.IsStandardCadence ||
            p.TimingBand is not null || p.Tone is not null || p.IsReset)
        {
            s = ApplySettingIntent(s, p, day, enableAdaptation);
        }

        if (p.ReportsOfflineWork) offlineToday = true;
        if (p.ReportsTheoryOrPrep)
        {
            theoryToday = true;
            s = s with { TheoryOrPrepUntilGoalChangeDay = day };
        }

        if (p.ReportsDeliberateBreak)
        {
            breakToday = true;
            s = s with { DeliberateBreakDay = day };
        }

        if (p.ReportsMilestone)
        {
            s = s with { PendingMilestoneDay = day, MilestoneRecognized = false };
        }

        if (p.ReportsObstacle)
        {
            s = s with { KnownObstacleDay = day, ObstacleAddressed = false };
        }

        if (p.RequestsFollowUp)
        {
            s = s with { PendingFollowUpDay = day, FollowUpResolved = false };
        }

        if (p.ResolvesPending)
        {
            s = s with { FollowUpResolved = true, ObstacleAddressed = true };
        }

        if (p.IsForget)
        {
            s = s with { KnownObstacleDay = null, PendingFollowUpDay = null, TheoryOrPrepUntilGoalChangeDay = null };
        }

        return s;
    }

    private static ProfileDecision MakeDecision(string action, ProfilePolicyState pol, IReadOnlyList<int> evidence, string reason, string? message = null) =>
        new(
            Action: action,
            Cadence: pol.Cadence,
            Timing: pol.Timing,
            Tone: pol.Tone,
            Target: pol.ConfirmedTargetMinutes,
            Goal: pol.GoalId,
            Evidence: evidence,
            Reason: reason,
            Message: message);

    private static IReadOnlyList<int> ValidCitations(IEnumerable<int> days, int maxDay) =>
        days.Where(d => d >= 1 && d <= maxDay).Distinct().OrderBy(d => d).Take(MaxEvidenceCitations).ToList();

    private static ProfileState CloneState(ProfileState s) =>
        s with { History = [.. s.History] };

    private static string Shorten(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen] + "…";
}
