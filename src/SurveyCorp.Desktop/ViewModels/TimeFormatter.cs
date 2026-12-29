namespace SurveyCorp.Desktop.ViewModels;

public static class TimeFormatter
{
    public static string FormatDuration(double seconds)
    {
        var totalSeconds = (long)Math.Round(Math.Max(0, seconds));
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var secs = totalSeconds % 60;

        if (hours > 0)
        {
            return $"{hours}h {minutes:D2}m";
        }

        if (minutes > 0)
        {
            return $"{minutes}m {secs:D2}s";
        }

        return $"{secs}s";
    }

    public static string FormatCompactDuration(double seconds)
    {
        var totalSeconds = (long)Math.Round(Math.Max(0, seconds));
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;

        if (hours > 0)
        {
            return $"{hours}h {minutes:D2}m";
        }

        if (minutes > 0)
        {
            return $"{minutes}m";
        }

        return $"{totalSeconds}s";
    }
}
