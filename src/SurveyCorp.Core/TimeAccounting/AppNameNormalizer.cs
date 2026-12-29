namespace SurveyCorp.Core.TimeAccounting;

public static class AppNameNormalizer
{
    private static readonly Dictionary<string, string> FriendlyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["code"] = "VS Code",
        ["devenv"] = "Visual Studio",
        ["rider64"] = "Rider",
        ["windowsterminal"] = "Windows Terminal",
        ["powershell"] = "PowerShell",
        ["pwsh"] = "PowerShell",
        ["cmd"] = "Command Prompt",
        ["chrome"] = "Google Chrome",
        ["msedge"] = "Microsoft Edge",
        ["firefox"] = "Firefox",
        ["brave"] = "Brave",
        ["explorer"] = "File Explorer",
        ["notepad"] = "Notepad",
        ["notepad++"] = "Notepad++",
        ["obsidian"] = "Obsidian",
        ["slack"] = "Slack",
        ["discord"] = "Discord",
        ["teams"] = "Microsoft Teams",
        ["ms-teams"] = "Microsoft Teams",
        ["spotify"] = "Spotify",
        ["winword"] = "Word",
        ["excel"] = "Excel",
        ["powerpnt"] = "PowerPoint",
        ["onenote"] = "OneNote"
    };

    /// <summary>
    /// Normalizes a process/executable name to a clean app identity.
    /// Strips directory paths and ".exe" extension so no full paths, titles, or URLs are stored.
    /// </summary>
    public static string? Normalize(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return null;
        }

        var trimmed = rawName.Trim();
        var fileName = Path.GetFileName(trimmed);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        if (fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            fileName = fileName[..^4];
        }

        fileName = fileName.Trim();
        if (fileName.Length == 0)
        {
            return null;
        }

        return FriendlyNames.TryGetValue(fileName, out var friendly) ? friendly : fileName;
    }
}
