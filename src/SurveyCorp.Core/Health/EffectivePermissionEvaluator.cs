using SurveyCorp.Core.Models;

namespace SurveyCorp.Core.Health;

/// <summary>
/// Single authoritative permission evaluator across desktop consent, pause, lock, sleep,
/// exclusions, browser opt-in, approved sites, private mode, OCR, and YouTube player events.
/// Guarantees that any denial or uncertainty on a browser context also blocks title &amp; OCR fallback.
/// </summary>
public static class EffectivePermissionEvaluator
{
    private static readonly HashSet<string> KnownBrowsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "Chrome", "Google Chrome", "chrome", "Edge", "Microsoft Edge", "msedge", "Firefox", "Brave"
    };

    public static bool IsBrowserApp(string? appName)
    {
        if (string.IsNullOrWhiteSpace(appName)) return false;
        var clean = appName.Trim();
        return KnownBrowsers.Contains(clean) ||
               clean.Contains("chrome", StringComparison.OrdinalIgnoreCase) ||
               clean.Contains("edge", StringComparison.OrdinalIgnoreCase) ||
               clean.Contains("msedge", StringComparison.OrdinalIgnoreCase);
    }

    public static EffectivePermissionDecision EvaluateForeground(
        AppSettings settings,
        bool isPaused,
        bool isLocked,
        bool isSleeping,
        string? appName)
    {
        if (!settings.HasConsented)
            return new(false, HealthSourceState.Blocked, "awaiting_consent", "Accept local tracking opt-in", false, false);
        if (isPaused || settings.IsPaused)
            return new(false, HealthSourceState.Paused, "user_paused", "Resume tracking", false, false);
        if (isLocked)
            return new(false, HealthSourceState.Paused, "session_locked", "Unlock Windows session", false, false);
        if (isSleeping)
            return new(false, HealthSourceState.Paused, "system_sleeping", "System is sleeping", false, false);
        if (settings.IsAppExcluded(appName))
            return new(false, HealthSourceState.Blocked, "app_excluded", "App is in Excluded Apps list", false, false);

        var isBrowser = IsBrowserApp(appName);
        if (isBrowser)
        {
            // Browser windows NEVER fall back to WindowTitle or OCR unless explicitly approved by extension & desktop.
            if (!settings.EnableBrowserContext)
                return new(true, HealthSourceState.Active, "app_only_browser_opt_out", "Enable Browser Context to inspect approved sites", false, false);
            return new(true, HealthSourceState.Waiting, "browser_awaiting_extension_approval", "Approve site in extension and desktop", false, false);
        }

        var allowTitle = settings.EnableRichAppContext;
        var allowOcr = settings.IsOcrAllowedForApp(appName);
        return new(true, HealthSourceState.Active, "allowed", string.Empty, allowTitle, allowOcr);
    }

    public static EffectivePermissionDecision EvaluateBrowserMessage(
        AppSettings settings,
        bool isPaused,
        bool isLocked,
        bool isSleeping,
        string? foregroundApp,
        bool extensionApproved,
        bool isPrivate,
        string? host)
    {
        var fg = EvaluateForeground(settings, isPaused, isLocked, isSleeping, foregroundApp);
        if (!fg.Allowed)
            return fg with { AllowTitleFallback = false, AllowOcrFallback = false };
        if (!settings.EnableBrowserContext)
            return new(false, HealthSourceState.Off, "browser_context_disabled", "Enable Browser Context in Settings", false, false);
        if (isPrivate)
            return new(false, HealthSourceState.Blocked, "private_window", "Private/incognito browsing is never collected", false, false);
        if (!extensionApproved)
            return new(false, HealthSourceState.Blocked, "extension_denied", "Enable site in extension popup", false, false);
        if (string.IsNullOrWhiteSpace(host) || !settings.IsBrowserSiteApproved(host))
            return new(false, HealthSourceState.Blocked, "site_not_approved", "Add site to Approved Browser Sites", false, false);

        return new(true, HealthSourceState.Active, "browser_approved", string.Empty, false, false);
    }

    public static EffectivePermissionDecision EvaluateMediaEvent(
        AppSettings settings,
        bool isPaused,
        bool isLocked,
        bool isSleeping,
        string? foregroundApp,
        bool extensionApproved,
        bool isPrivate,
        string? host)
    {
        if (!settings.EnableYouTubeMediaEvents)
            return new(false, HealthSourceState.Off, "media_events_disabled", "Enable YouTube player events in Settings", false, false);
        return EvaluateBrowserMessage(settings, isPaused, isLocked, isSleeping, foregroundApp, extensionApproved, isPrivate, host);
    }
}
