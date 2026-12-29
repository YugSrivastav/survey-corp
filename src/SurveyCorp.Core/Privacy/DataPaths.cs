namespace SurveyCorp.Core.Privacy;

public static class DataPaths
{
    public const string DataDirEnvironmentVariable = "SURVEYCORP_DATA_DIR";
    public const string AppFolderName = "SurveyCorp";

    public static string GetDataDirectory()
    {
        var overrideDir = Environment.GetEnvironmentVariable(DataDirEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            return Path.GetFullPath(overrideDir);
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, AppFolderName);
    }

    public static string GetDatabasePath() => Path.Combine(GetDataDirectory(), "activity.db");

    public static string GetSettingsPath() => Path.Combine(GetDataDirectory(), "settings.json");
}
