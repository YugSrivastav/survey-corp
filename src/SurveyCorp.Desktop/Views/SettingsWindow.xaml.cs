using System.Windows;
using SurveyCorp.Core.TimeAccounting;
using SurveyCorp.Desktop.Platform;

namespace SurveyCorp.Desktop.Views;

public partial class SettingsWindow : System.Windows.Window
{
    private readonly TrackerCoordinator _coordinator;
    private readonly List<string> _exclusions;

    public SettingsWindow(TrackerCoordinator coordinator)
    {
        InitializeComponent();
        _coordinator = coordinator;

        var settings = _coordinator.Settings;
        StartWithWindowsCheck.IsChecked = settings.StartWithWindows;
        IdleMinutesBox.Text = Math.Max(1, (int)Math.Round(settings.IdleThresholdSeconds / 60.0)).ToString();
        ReminderCapBox.Text = settings.DailyReminderCap.ToString();
        RichContextCheck.IsChecked = settings.EnableRichAppContext;
        BrowserContextCheck.IsChecked = settings.EnableBrowserContext;
        YouTubeMediaCheck.IsChecked = settings.EnableYouTubeMediaEvents;
        ApprovedSitesBox.Text = string.Join(Environment.NewLine, settings.ApprovedBrowserSites);
        ScreenOcrCheck.IsChecked = settings.EnableScreenOcr;
        AllowedOcrAppsBox.Text = string.Join(Environment.NewLine, settings.AllowedOcrApps);
        OcrStatusText.Text = _coordinator.IsOcrAvailable
            ? "Offline Windows.Media.Ocr available on this machine."
            : "Offline OCR unavailable on this system.";

        _exclusions = [.. settings.ExcludedApps];
        DataPathText.Text = _coordinator.DatabasePath;
        VersionText.Text = $"Survey Corp Desktop · Bridge Protocol v{BrowserBridgeServer.SupportedProtocolVersion} · Schema v{SurveyCorp.Core.Storage.SqliteSchemaMigrator.CurrentVersion} · Local-only offline build";

        RefreshExclusionsList();
    }

    private void OnOpenDataFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _coordinator.DataDirectory,
                UseShellExecute = true
            });
        }
        catch
        {
            DeleteStatusText.Text = "Could not open folder.";
        }
    }

    private void RefreshExclusionsList()
    {
        ExclusionsList.ItemsSource = null;
        ExclusionsList.ItemsSource = _exclusions;
    }

    private void OnAddExclusionClick(object sender, RoutedEventArgs e)
    {
        var normalized = AppNameNormalizer.Normalize(AddExclusionBox.Text);
        if (string.IsNullOrWhiteSpace(normalized)) return;

        if (!_exclusions.Any(x => string.Equals(x, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            _exclusions.Add(normalized);
            _exclusions.Sort(StringComparer.OrdinalIgnoreCase);
            RefreshExclusionsList();
        }

        AddExclusionBox.Text = string.Empty;
    }

    private void OnRemoveExclusionClick(object sender, RoutedEventArgs e)
    {
        if (ExclusionsList.SelectedItem is string selected)
        {
            _exclusions.Remove(selected);
            RefreshExclusionsList();
        }
    }

    private void OnForgetLearnedClick(object sender, RoutedEventArgs e)
    {
        _coordinator.DeleteLearnedAssociations();
        DeleteStatusText.Text = "Learned preferences forgotten.";
    }

    private void OnDeleteDataClick(object sender, RoutedEventArgs e)
    {
        var result = System.Windows.MessageBox.Show(
            this,
            "Delete all locally recorded activity intervals, observations, corrections, learned preferences, inbox items, and reflections? This cannot be undone.",
            "Delete All Local Data",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes) return;

        _coordinator.DeleteAllLocalActivityData();
        DeleteStatusText.Text = "All local data deleted.";
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (!double.TryParse(IdleMinutesBox.Text, out var minutes) || minutes < 0.5 || minutes > 60)
        {
            System.Windows.MessageBox.Show(this, "Enter an idle threshold between 0.5 and 60 minutes.", "Invalid Threshold", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!int.TryParse(ReminderCapBox.Text, out var cap) || cap < 0 || cap > 20)
        {
            System.Windows.MessageBox.Show(this, "Enter a daily reminder cap between 0 and 20.", "Invalid Cap", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var approvedSites = ApprovedSitesBox.Text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();

        var allowedOcr = AllowedOcrAppsBox.Text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();

        var updated = _coordinator.Settings with
        {
            StartWithWindows = StartWithWindowsCheck.IsChecked == true,
            IdleThresholdSeconds = (int)Math.Round(minutes * 60),
            DailyReminderCap = cap,
            EnableRichAppContext = RichContextCheck.IsChecked == true,
            EnableBrowserContext = BrowserContextCheck.IsChecked == true,
            EnableYouTubeMediaEvents = YouTubeMediaCheck.IsChecked == true,
            ApprovedBrowserSites = approvedSites,
            EnableScreenOcr = ScreenOcrCheck.IsChecked == true,
            AllowedOcrApps = allowedOcr,
            ExcludedApps = [.. _exclusions]
        };

        _coordinator.UpdateSettings(updated);
        DialogResult = true;
        Close();
    }
}
