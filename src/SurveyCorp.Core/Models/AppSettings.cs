namespace SurveyCorp.Core.Models;

public sealed record AppSettings
{
    // Phase 1 settings (preserved verbatim on upgrade)
    public bool HasConsented { get; init; }
    public bool StartWithWindows { get; init; }
    public bool IsPaused { get; init; }
    public int IdleThresholdSeconds { get; init; } = 300;
    public int CheckpointIntervalSeconds { get; init; } = 30;
    public int IdlePollIntervalSeconds { get; init; } = 5;
    public List<string> ExcludedApps { get; init; } = [];
    public DateTimeOffset? ConsentedAtUtc { get; init; }
    public int SchemaVersion { get; init; } = 2;

    // Phase 2 separate, reversible opt-ins (ALL OFF on upgrade from Phase 1)
    public bool EnableRichAppContext { get; init; }
    public bool EnableBrowserContext { get; init; }
    public bool EnableScreenOcr { get; init; }
    // Phase 5A separate opt-in for narrow player-state events (defaults OFF)
    public bool EnableYouTubeMediaEvents { get; init; }
    public List<string> ApprovedBrowserSites { get; init; } = [];
    public List<string> AllowedOcrApps { get; init; } = [];
    public int OcrMinIntervalSeconds { get; init; } = 15;

    // Phase 3B quiet hours & reminder preferences
    public TimeOnly QuietHoursStart { get; init; } = new(22, 0);
    public TimeOnly QuietHoursEnd { get; init; } = new(7, 0);
    public int DailyReminderCap { get; init; } = 4;
    public bool AllowAdaptiveTone { get; init; } = true;
    public bool AllowAdaptiveTiming { get; init; } = true;
    public bool AllowAdaptiveFrequency { get; init; } = true;

    // Phase 5D personal compass (local-only, used by user & future AI for motivation)
    public string LifeAmbition { get; init; } = string.Empty;
    public string WhyItMatters { get; init; } = string.Empty;
    public string DistractionsToAvoid { get; init; } = string.Empty;

    // Phase 3C resource-aware reflection thresholds (tunable trial values)
    public int ReflectionIdleSeconds { get; init; } = 300;
    public int ReflectionLowCpuSeconds { get; init; } = 30;
    public double ReflectionMaxCpuPercent { get; init; } = 20.0;
    public double ReflectionMinAvailableRamMb { get; init; } = 2048.0;

    public bool IsAppExcluded(string? appName)
    {
        if (string.IsNullOrWhiteSpace(appName))
        {
            return false;
        }

        var normalized = TimeAccounting.AppNameNormalizer.Normalize(appName);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        return ExcludedApps.Any(x =>
            string.Equals(TimeAccounting.AppNameNormalizer.Normalize(x), normalized, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsBrowserSiteApproved(string? host)
    {
        if (!EnableBrowserContext || string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var cleaned = host.Trim().ToLowerInvariant();
        if (cleaned.StartsWith("www."))
        {
            cleaned = cleaned[4..];
        }

        return ApprovedBrowserSites.Any(s =>
        {
            var allowed = s.Trim().ToLowerInvariant();
            if (allowed.StartsWith("www."))
            {
                allowed = allowed[4..];
            }

            return !string.IsNullOrEmpty(allowed) &&
                   (cleaned.Equals(allowed, StringComparison.OrdinalIgnoreCase) ||
                    cleaned.EndsWith("." + allowed, StringComparison.OrdinalIgnoreCase));
        });
    }

    public bool IsOcrAllowedForApp(string? appName)
    {
        if (!EnableScreenOcr || string.IsNullOrWhiteSpace(appName) || IsAppExcluded(appName))
        {
            return false;
        }

        var normalized = TimeAccounting.AppNameNormalizer.Normalize(appName);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        return AllowedOcrApps.Any(a =>
            string.Equals(TimeAccounting.AppNameNormalizer.Normalize(a), normalized, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsInQuietHours(TimeOnly localTime)
    {
        if (QuietHoursStart == QuietHoursEnd)
        {
            return false;
        }

        if (QuietHoursStart < QuietHoursEnd)
        {
            return localTime >= QuietHoursStart && localTime < QuietHoursEnd;
        }

        // Crosses midnight (e.g., 22:00 -> 07:00)
        return localTime >= QuietHoursStart || localTime < QuietHoursEnd;
    }
}
