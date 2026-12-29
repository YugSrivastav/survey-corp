using SurveyCorp.Core.Models;

namespace SurveyCorp.Core.Context;

public sealed record ContextSignalInput(
    string? AppName,
    string? TransientText,
    ContextSource Source,
    bool IsPassiveMedia = false,
    bool IsApprovedSite = true,
    bool IsPrivateWindow = false,
    string? ActiveGoalTitle = null,
    string? AmbitionTitle = null);

public sealed record ContextClassificationResult(
    bool WasSkippedSensitiveOrDenied,
    ActivityCategory Category,
    string CoarseTopic,
    double Uncertainty,
    bool IsPassiveMedia,
    string EvidenceSummary);

/// <summary>
/// Replaceable boundary for future small local classifiers or Qwen-class models.
/// Phase 2–3 ships a pure deterministic implementation with zero model downloads.
/// </summary>
public interface IDecisionClassifier
{
    ContextClassificationResult Classify(ContextSignalInput input, IReadOnlyList<LearnedPreference> preferences);
}

/// <summary>
/// Deterministic, privacy-preserving local context classifier.
/// Raw TransientText is inspected strictly in memory and NEVER returned or stored.
/// </summary>
public sealed class ContextClassifier : IDecisionClassifier
{
    private static readonly string[] SensitiveKeywords =
    [
        "password", "passcode", "bitwarden", "1password", "keepass", "lastpass",
        "incognito", "inprivate", "private browsing", "bank", "banking", "checkout",
        "credit card", "ssn", "two-factor", "2fa", "authenticator", "recovery code",
        "private key", "seed phrase", "medical", "therapy", "health record"
    ];

    private static readonly string[] TutorialKeywords =
    [
        "tutorial", "course", "lesson", "lecture", "crash course", "bootcamp",
        "how to", "learn", "explained", "walkthrough", "guide", "documentation",
        "docs", "api reference", "mdn", "microsoft learn", "algorithm", "data structure",
        "system design", "c#", ".net", "python", "typescript", "react", "rust", "sql", "git"
    ];

    private static readonly string[] BuildingApps =
    [
        "VS Code", "Visual Studio", "Rider", "Windows Terminal", "PowerShell",
        "Command Prompt", "devenv", "code", "rider64", "windowsterminal", "pwsh", "git"
    ];

    private static readonly string[] EntertainmentKeywords =
    [
        "funny", "meme", "prank", "vlog", "reaction", "trailer", "highlights",
        "gaming", "gameplay", "stream", "twitch", "netflix", "movie", "episode",
        "music video", "official video", "comedy", "shorts", "reels", "podcast clip",
        "drama", "gossip", "sports", "esports"
    ];

    private static readonly string[] ResearchKeywords =
    [
        "stackoverflow", "stack overflow", "github", "issues", "pull request",
        "benchmark", "paper", "arxiv", "spec", "rfc", "compare", "troubleshooting"
    ];

    private static readonly string[] CommunicationApps =
    [
        "Slack", "Discord", "Microsoft Teams", "Outlook", "Mail", "Thunderbird"
    ];

    public ContextClassificationResult Classify(ContextSignalInput input, IReadOnlyList<LearnedPreference> preferences)
    {
        if (input.IsPrivateWindow || (input.Source == ContextSource.BrowserExtension && !input.IsApprovedSite))
        {
            return new ContextClassificationResult(
                WasSkippedSensitiveOrDenied: true,
                Category: ActivityCategory.Unknown,
                CoarseTopic: "skipped",
                Uncertainty: 1.0,
                IsPassiveMedia: false,
                EvidenceSummary: "Skipped private or unapproved site context.");
        }

        var text = input.TransientText?.ToLowerInvariant() ?? string.Empty;
        if (text.Length > 0 && ContainsAny(text, SensitiveKeywords))
        {
            return new ContextClassificationResult(
                WasSkippedSensitiveOrDenied: true,
                Category: ActivityCategory.Unknown,
                CoarseTopic: "sensitive",
                Uncertainty: 1.0,
                IsPassiveMedia: false,
                EvidenceSummary: "Skipped sensitive window context.");
        }

        var app = input.AppName ?? string.Empty;

        // Building / coding apps are strong factual signals.
        if (BuildingApps.Any(a => string.Equals(a, app, StringComparison.OrdinalIgnoreCase)))
        {
            var topic = text.Contains("portfolio") ? "portfolio-dev"
                : text.Contains("test") ? "testing-dev"
                : text.Contains("debug") ? "debugging"
                : "software-dev";
            return ApplyPreferences(
                input.AppName,
                input.Source,
                new ContextClassificationResult(
                    WasSkippedSensitiveOrDenied: false,
                    Category: ActivityCategory.Building,
                    CoarseTopic: topic,
                    Uncertainty: 0.18,
                    IsPassiveMedia: false,
                    EvidenceSummary: $"Active in development tool ({app})."),
                preferences);
        }

        // Communication apps
        if (CommunicationApps.Any(a => string.Equals(a, app, StringComparison.OrdinalIgnoreCase)))
        {
            return ApplyPreferences(
                input.AppName,
                input.Source,
                new ContextClassificationResult(
                    WasSkippedSensitiveOrDenied: false,
                    Category: ActivityCategory.Communication,
                    CoarseTopic: "messaging",
                    Uncertainty: 0.35,
                    IsPassiveMedia: false,
                    EvidenceSummary: $"Active in communication app ({app})."),
                preferences);
        }

        if (text.Length == 0)
        {
            return ApplyPreferences(
                input.AppName,
                input.Source,
                new ContextClassificationResult(
                    WasSkippedSensitiveOrDenied: false,
                    Category: ActivityCategory.Unknown,
                    CoarseTopic: "unknown",
                    Uncertainty: 0.85,
                    IsPassiveMedia: input.IsPassiveMedia,
                    EvidenceSummary: string.IsNullOrEmpty(app)
                        ? "No context signal available."
                        : $"Only app name ({app}) available; insufficient evidence to infer topic."),
                preferences);
        }

        var hasTutorial = ContainsAny(text, TutorialKeywords);
        var hasEntertainment = ContainsAny(text, EntertainmentKeywords);
        var hasResearch = ContainsAny(text, ResearchKeywords);
        var goalAligned = MatchesGoalToken(text, input.ActiveGoalTitle) || MatchesGoalToken(text, input.AmbitionTitle);

        ContextClassificationResult baseResult;

        if (hasTutorial && !hasEntertainment)
        {
            var topic = input.IsPassiveMedia ? "video-tutorial" : "documentation-learning";
            var uncertainty = goalAligned ? 0.22 : 0.32;
            var goalNote = goalAligned ? " Aligns with active goal." : " Related to general learning.";
            baseResult = new ContextClassificationResult(
                WasSkippedSensitiveOrDenied: false,
                Category: ActivityCategory.Learning,
                CoarseTopic: topic,
                Uncertainty: uncertainty,
                IsPassiveMedia: input.IsPassiveMedia,
                EvidenceSummary: $"Source ({FormatSource(input.Source)}) indicates {topic}.{goalNote}");
        }
        else if (hasEntertainment && !hasTutorial)
        {
            var topic = input.IsPassiveMedia ? "video-entertainment" : "entertainment-browsing";
            baseResult = new ContextClassificationResult(
                WasSkippedSensitiveOrDenied: false,
                Category: ActivityCategory.Entertainment,
                CoarseTopic: topic,
                Uncertainty: 0.28,
                IsPassiveMedia: input.IsPassiveMedia,
                EvidenceSummary: $"Source ({FormatSource(input.Source)}) indicates {topic}.");
        }
        else if (hasResearch && !hasEntertainment)
        {
            baseResult = new ContextClassificationResult(
                WasSkippedSensitiveOrDenied: false,
                Category: ActivityCategory.Research,
                CoarseTopic: "technical-research",
                Uncertainty: 0.30,
                IsPassiveMedia: false,
                EvidenceSummary: $"Source ({FormatSource(input.Source)}) indicates technical research.");
        }
        else if (hasTutorial && hasEntertainment)
        {
            // Explicitly ambiguous! Better to ask/clarify than guess aggressively.
            baseResult = new ContextClassificationResult(
                WasSkippedSensitiveOrDenied: false,
                Category: ActivityCategory.Unknown,
                CoarseTopic: "ambiguous-media",
                Uncertainty: 0.72,
                IsPassiveMedia: input.IsPassiveMedia,
                EvidenceSummary: $"Source ({FormatSource(input.Source)}) contains mixed learning and entertainment cues.");
        }
        else if (goalAligned)
        {
            baseResult = new ContextClassificationResult(
                WasSkippedSensitiveOrDenied: false,
                Category: ActivityCategory.Research,
                CoarseTopic: "goal-related",
                Uncertainty: 0.45,
                IsPassiveMedia: input.IsPassiveMedia,
                EvidenceSummary: $"Source ({FormatSource(input.Source)}) matches an active goal keyword.");
        }
        else
        {
            baseResult = new ContextClassificationResult(
                WasSkippedSensitiveOrDenied: false,
                Category: ActivityCategory.Unknown,
                CoarseTopic: input.IsPassiveMedia ? "general-media" : "general-browsing",
                Uncertainty: 0.78,
                IsPassiveMedia: input.IsPassiveMedia,
                EvidenceSummary: $"Source ({FormatSource(input.Source)}) did not match a clear topic.");
        }

        return ApplyPreferences(input.AppName, input.Source, baseResult, preferences);
    }

    private static ContextClassificationResult ApplyPreferences(
        string? appName,
        ContextSource source,
        ContextClassificationResult candidate,
        IReadOnlyList<LearnedPreference> preferences)
    {
        if (preferences.Count == 0)
        {
            return candidate;
        }

        // Most recent explicit active correction wins over inferred rules.
        var match = preferences
            .Where(p => p.IsActive)
            .Where(p => string.Equals(p.CoarseTopic, candidate.CoarseTopic, StringComparison.OrdinalIgnoreCase))
            .Where(p => string.IsNullOrEmpty(p.AppName) || string.Equals(p.AppName, appName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.LastConfirmedUtc)
            .ThenByDescending(p => p.EvidenceCount)
            .FirstOrDefault();

        if (match is null)
        {
            return candidate;
        }

        return candidate with
        {
            Category = match.PreferredCategory,
            Uncertainty = Math.Min(candidate.Uncertainty, Math.Max(0.12, 1.0 - match.Confidence)),
            EvidenceSummary = $"{candidate.EvidenceSummary} Updated by remembered preference ({match.PreferredCategory})."
        };
    }

    private static bool ContainsAny(string haystack, string[] needles)
    {
        foreach (var n in needles)
        {
            if (ContainsWholePhrase(haystack, n))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsWholePhrase(string haystack, string needle)
    {
        var idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var startOk = idx == 0 || !char.IsLetterOrDigit(haystack[idx - 1]);
            var endIdx = idx + needle.Length;
            var endOk = endIdx >= haystack.Length || !char.IsLetterOrDigit(haystack[endIdx]);
            if (startOk && endOk)
            {
                return true;
            }

            idx += 1;
        }

        return false;
    }

    private static bool MatchesGoalToken(string text, string? goalTitle)
    {
        if (string.IsNullOrWhiteSpace(goalTitle))
        {
            return false;
        }

        var tokens = goalTitle.ToLowerInvariant()
            .Split([' ', '-', '_', '/', '.', ',', ':', ';'], StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 4);

        return tokens.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    private static string FormatSource(ContextSource source) => source switch
    {
        ContextSource.BrowserExtension => "browser extension",
        ContextSource.WindowTitle => "window title",
        ContextSource.Ocr => "local OCR",
        ContextSource.UserCorrection => "user correction",
        _ => "app name"
    };
}
