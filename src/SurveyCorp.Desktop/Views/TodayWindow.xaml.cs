using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using SurveyCorp.Core.Models;
using SurveyCorp.Core.TimeAccounting;
using SurveyCorp.Desktop.Platform;
using SurveyCorp.Desktop.ViewModels;

namespace SurveyCorp.Desktop.Views;

public partial class TodayWindow : System.Windows.Window
{
    private readonly TrackerCoordinator _coordinator;
    private readonly DispatcherTimer _refreshTimer;
    private TodayReport? _lastReport;
    private DateOnly _selectedDate;
    private int _rangeDays = 1;
    private long? _lastCorrectionId;
    private bool _allowClose;

    public TodayWindow(TrackerCoordinator coordinator)
    {
        InitializeComponent();
        _coordinator = coordinator;
        _selectedDate = DateOnly.FromDateTime(DateTime.Now);

        // Live 1-second tick ONLY while window is visible so active app timers never look frozen!
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _refreshTimer.Tick += (_, _) =>
        {
            if (_selectedDate == DateOnly.FromDateTime(DateTime.Now) && _rangeDays == 1)
            {
                RefreshNow();
            }
        };

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) { RefreshNow(); _refreshTimer.Start(); }
            else { _refreshTimer.Stop(); }
        };

        Closing += (_, e) =>
        {
            _refreshTimer.Stop();
            if (!_allowClose) { e.Cancel = true; Hide(); }
        };
    }

    public void AllowCloseAndClose()
    {
        _allowClose = true;
        _refreshTimer.Stop();
        Close();
    }

    public void RefreshIfVisible()
    {
        if (IsVisible) RefreshNow();
    }

    public void RefreshNow()
    {
        var report = _coordinator.BuildTodayReport(_selectedDate);
        _lastReport = report;
        RenderReport(report);
    }

    private void OnPrevDayClick(object sender, RoutedEventArgs e)
    {
        _selectedDate = _selectedDate.AddDays(-1);
        CorrectionStatusText.Text = string.Empty;
        RefreshNow();
    }

    private void OnNextDayClick(object sender, RoutedEventArgs e)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (_selectedDate < today)
        {
            _selectedDate = _selectedDate.AddDays(1);
            CorrectionStatusText.Text = string.Empty;
            RefreshNow();
        }
    }

    private void OnTodayClick(object sender, RoutedEventArgs e)
    {
        _selectedDate = DateOnly.FromDateTime(DateTime.Now);
        _rangeDays = 1;
        CorrectionStatusText.Text = string.Empty;
        UpdateRangeButtons();
        RefreshNow();
    }

    private void OnRange1dClick(object sender, RoutedEventArgs e) { _rangeDays = 1; UpdateRangeButtons(); RefreshNow(); }
    private void OnRange7dClick(object sender, RoutedEventArgs e) { _rangeDays = 7; UpdateRangeButtons(); RefreshNow(); }
    private void OnRange30dClick(object sender, RoutedEventArgs e) { _rangeDays = 30; UpdateRangeButtons(); RefreshNow(); }

    private void UpdateRangeButtons()
    {
        var a = (Style)FindResource("SegmentActiveButton");
        var i = (Style)FindResource("SegmentInactiveButton");
        Range1dBtn.Style = _rangeDays == 1 ? a : i;
        Range7dBtn.Style = _rangeDays == 7 ? a : i;
        Range30dBtn.Style = _rangeDays == 30 ? a : i;
    }

    private void OnBreakClick(object sender, RoutedEventArgs e)
    {
        if (_coordinator.IsInPlannedBreak)
        {
            _coordinator.EndPlannedBreak();
            RefreshNow();
            return;
        }

        // Ask the user how long they want to break — never assume 10 minutes!
        var dlg = new System.Windows.Window
        {
            Title = "Start a Planned Break",
            Width = 360,
            Height = 250,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (System.Windows.Media.Brush)FindResource("BgBrush"),
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
        };

        var sp = new StackPanel { Margin = new Thickness(20) };
        sp.Children.Add(new TextBlock { Text = "How long is your break?", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });

        var presets = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        var customBox = new System.Windows.Controls.TextBox
        {
            Width = 60, Height = 28, Text = "15", VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(17, 20, 27)),
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(44, 51, 68)),
            BorderThickness = new Thickness(1)
        };
        var labelBox = new System.Windows.Controls.TextBox
        {
            Height = 28, Text = "Break", Padding = new Thickness(8, 0, 8, 0), VerticalContentAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(17, 20, 27)),
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(44, 51, 68)),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 14)
        };

        void LaunchBreak(int mins)
        {
            _coordinator.StartPlannedBreak(mins, labelBox.Text);
            if (System.Windows.Application.Current is App app) app.ShowBreakTimerWidget();
            dlg.Close();
        }

        foreach (var m in new[] { 5, 10, 15, 25 })
        {
            var mins = m;
            var b = new System.Windows.Controls.Button { Content = $"{m}m", Style = (Style)FindResource("GhostButton"), Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(12, 5, 12, 5) };
            b.Click += (_, _) => LaunchBreak(mins);
            presets.Children.Add(b);
        }
        sp.Children.Add(presets);

        var row = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        row.Children.Add(new TextBlock { Text = "Custom (min): ", VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush") });
        row.Children.Add(customBox);
        sp.Children.Add(row);

        sp.Children.Add(labelBox);

        var actions = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var cancel = new System.Windows.Controls.Button { Content = "Cancel", Style = (Style)FindResource("GhostButton"), Margin = new Thickness(0, 0, 8, 0) };
        cancel.Click += (_, _) => dlg.Close();
        var start = new System.Windows.Controls.Button { Content = "Start timer", Style = (Style)FindResource("PrimaryButton") };
        start.Click += (_, _) =>
        {
            var mins = int.TryParse(customBox.Text, out var parsed) && parsed >= 1 ? Math.Clamp(parsed, 1, 240) : 10;
            LaunchBreak(mins);
        };
        actions.Children.Add(cancel);
        actions.Children.Add(start);
        sp.Children.Add(actions);

        dlg.Content = sp;
        dlg.ShowDialog();
        RefreshNow();
    }

    private void OnPauseResumeClick(object sender, RoutedEventArgs e) { _coordinator.TogglePause(); RefreshNow(); }
    private void OnGoalsClick(object sender, RoutedEventArgs e) { new GoalsWindow(_coordinator) { Owner = this }.ShowDialog(); RefreshNow(); }
    private void OnHealthClick(object sender, RoutedEventArgs e) { if (System.Windows.Application.Current is App app) app.ShowHealthWindow(); }
    private void OnInboxClick(object sender, RoutedEventArgs e) { new InboxWindow(_coordinator) { Owner = this }.ShowDialog(); RefreshNow(); }
    private void OnSettingsClick(object sender, RoutedEventArgs e) { new SettingsWindow(_coordinator) { Owner = this }.ShowDialog(); RefreshNow(); }

    private void OnCorrectClick(object sender, RoutedEventArgs e)
    {
        var (ds, de, _, _) = DayReportBuilder.GetLocalDayBounds(_selectedDate, TimeZoneInfo.Local);
        var active = _coordinator.Store.GetIntervalsOverlapping(ds, de)
            .Where(i => i.State == ActivityState.Active)
            .OrderByDescending(i => i.StartUtc)
            .Take(20)
            .ToList();

        if (active.Count == 0)
        {
            CorrectionStatusText.Text = "No active intervals on this date.";
            return;
        }

        var dlg = new System.Windows.Window
        {
            Title = "Correct Interval Category",
            Width = 420,
            Height = 290,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (System.Windows.Media.Brush)FindResource("BgBrush"),
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
        };

        var sp = new StackPanel { Margin = new Thickness(18) };
        sp.Children.Add(new TextBlock { Text = "Select interval:", FontSize = 12, Margin = new Thickness(0, 0, 0, 4) });
        var ivBox = new System.Windows.Controls.ComboBox { Height = 28, Margin = new Thickness(0, 0, 0, 10) };
        foreach (var iv in active)
        {
            ivBox.Items.Add(new ComboBoxItem { Content = $"{iv.StartUtc.ToLocalTime():HH:mm:ss}–{iv.EndUtc.ToLocalTime():HH:mm:ss} · {iv.AppName ?? "App"}", Tag = iv });
        }
        ivBox.SelectedIndex = 0;
        sp.Children.Add(ivBox);

        sp.Children.Add(new TextBlock { Text = "Category:", FontSize = 12, Margin = new Thickness(0, 0, 0, 4) });
        var catBox = new System.Windows.Controls.ComboBox { Height = 28, Margin = new Thickness(0, 0, 0, 10) };
        foreach (var c in new[] { ActivityCategory.Building, ActivityCategory.Learning, ActivityCategory.Research, ActivityCategory.Communication, ActivityCategory.Entertainment, ActivityCategory.Break, ActivityCategory.System })
        {
            catBox.Items.Add(c);
        }
        catBox.SelectedIndex = 0;
        sp.Children.Add(catBox);

        var remember = new System.Windows.Controls.CheckBox { Content = "Remember this preference", Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"), Margin = new Thickness(0, 0, 0, 14) };
        sp.Children.Add(remember);

        var btns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var cancel = new System.Windows.Controls.Button { Content = "Cancel", Style = (Style)FindResource("GhostButton"), Margin = new Thickness(0, 0, 8, 0) };
        cancel.Click += (_, _) => dlg.Close();
        var save = new System.Windows.Controls.Button { Content = "Save correction", Style = (Style)FindResource("PrimaryButton") };
        save.Click += (_, _) =>
        {
            if (ivBox.SelectedItem is ComboBoxItem ci && ci.Tag is ActivityInterval iv && catBox.SelectedItem is ActivityCategory cat)
            {
                _lastCorrectionId = _coordinator.AddManualCorrection(iv.Id, iv.StartUtc, iv.EndUtc, cat, null, remember.IsChecked == true);
                CorrectionStatusText.Text = $"Saved correction #{_lastCorrectionId} ({cat}).";
            }
            dlg.Close();
        };
        btns.Children.Add(cancel);
        btns.Children.Add(save);
        sp.Children.Add(btns);
        dlg.Content = sp;
        dlg.ShowDialog();
        RefreshNow();
    }

    private void OnUndoCorrectionClick(object sender, RoutedEventArgs e)
    {
        if (!_lastCorrectionId.HasValue)
        {
            CorrectionStatusText.Text = "No recent correction to undo.";
            return;
        }
        _coordinator.UndoCorrection(_lastCorrectionId.Value);
        CorrectionStatusText.Text = $"Undid correction #{_lastCorrectionId.Value}.";
        _lastCorrectionId = null;
        RefreshNow();
    }

    private void OnTimelineSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_lastReport is not null) RenderTimeline(_lastReport);
    }

    private void RenderReport(TodayReport report)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        DateHeading.Text = _rangeDays > 1
            ? $"{_rangeDays}D ending {report.LocalDate:MMM d}"
            : report.LocalDate == today
                ? $"Today · {report.LocalDate:MMM d}"
                : report.LocalDate.ToDateTime(TimeOnly.MinValue).ToString("ddd, MMM d");

        if (_coordinator.IsInPlannedBreak)
        {
            var ts = TimeSpan.FromSeconds(_coordinator.PlannedBreakRemainingSeconds);
            StatusText.Text = $"{_coordinator.PlannedBreakLabel} · {ts.Minutes:D2}:{ts.Seconds:D2}";
            StatusDot.Fill = (System.Windows.Media.Brush)FindResource("AccentAmberBrush");
            LiveAppPill.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(42, 35, 16));
            LiveAppPill.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(82, 68, 28));
            BreakButton.Content = "End break";
        }
        else if (_coordinator.CurrentLiveAppName is { } liveApp)
        {
            StatusText.Text = $"Live: {liveApp} · {TimeFormatter.FormatDuration(_coordinator.CurrentLiveAppElapsedSeconds)}";
            StatusDot.Fill = (System.Windows.Media.Brush)FindResource("AccentGreenBrush");
            LiveAppPill.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 35, 27));
            LiveAppPill.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(38, 71, 50));
            BreakButton.Content = "Break…";
        }
        else
        {
            StatusText.Text = report.TrackingStatus;
            StatusDot.Fill = (System.Windows.Media.Brush)FindResource("TextMutedBrush");
            LiveAppPill.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(25, 29, 39));
            LiveAppPill.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(42, 48, 62));
            BreakButton.Content = "Break…";
        }

        PauseResumeButton.Content = _coordinator.Settings.IsPaused ? "Resume" : "Pause";
        var inboxCount = _coordinator.PendingInboxCount;
        InboxButton.Content = inboxCount > 0 ? $"Inbox ({inboxCount})" : "Inbox";

        var rng = _coordinator.BuildRangeAccounting(_selectedDate, _rangeDays);
        var covText = rng.Coverage.HasValue ? $"{rng.Coverage.Value * 100:F1}%" : "N/A";
        CategoryHeading.Text = _rangeDays > 1 ? $"CATEGORIES ({_rangeDays}-DAY TOTAL)" : "CATEGORIES";

        ForegroundTotalText.Text = TimeFormatter.FormatDuration(_rangeDays > 1 ? rng.Eligible : report.ForegroundSeconds);
        CoverageSubText.Text = $"Coverage: {covText} (Classified / Eligible)";
        IdleTotalText.Text = TimeFormatter.FormatDuration(report.IdleEstimateSeconds);
        PassiveSubText.Text = $"Passive media: {TimeFormatter.FormatDuration(rng.Passive)}";

        var elapsed = TimeFormatter.FormatCompactDuration(report.ElapsedDaySeconds);
        var accounted = TimeFormatter.FormatCompactDuration(report.AccountedElapsedSeconds);
        ReconciliationText.Text = $"{accounted} / {elapsed}";
        var futureLabel = TimeFormatter.FormatCompactDuration(report.FutureSeconds);
        ReconciliationSubText.Text = report.FutureSeconds > 1
            ? $"Elapsed reconciled · {futureLabel} future blank"
            : "Full day reconciled";
        AsOfText.Text = report.LocalDate == today ? $"Live as of {report.AsOfLocal:HH:mm:ss}" : $"{report.LocalDate:MMM d, yyyy}";

        RenderTimeline(report);
        RenderApps(report);
        RenderCategories(rng);
        RenderBreakdown(report);
    }

    private void RenderCategories((double Eligible, double Classified, double Unknown, double Passive, double Learning, double Building, double Research, double Communication, double Entertainment, double Other, double? Coverage) c)
    {
        CategoriesPanel.Children.Clear();
        AddBreakdownRowTo(CategoriesPanel, "Building", c.Building, "AccentBlueBrush");
        AddBreakdownRowTo(CategoriesPanel, "Learning", c.Learning, "AccentGreenBrush");
        AddBreakdownRowTo(CategoriesPanel, "Research", c.Research, "AccentTealBrush");
        AddBreakdownRowTo(CategoriesPanel, "Communication", c.Communication, "AccentIndigoBrush");
        AddBreakdownRowTo(CategoriesPanel, "Entertainment", c.Entertainment, "AccentAmberBrush");
        AddBreakdownRowTo(CategoriesPanel, "Other", c.Other, "PausedBarBrush");
        AddBreakdownRowTo(CategoriesPanel, "Unknown", c.Unknown, "UntrackedBarBrush");
        AddBreakdownRowTo(CategoriesPanel, "Passive (subset)", c.Passive, null);
    }

    private void RenderTimeline(TodayReport report)
    {
        TimelineCanvas.Children.Clear();
        TimelineTicksCanvas.Children.Clear();
        var width = TimelineCanvas.ActualWidth > 1 ? TimelineCanvas.ActualWidth : 860;
        var height = TimelineCanvas.ActualHeight > 0 ? TimelineCanvas.ActualHeight : 32;
        var totalDaySeconds = Math.Max(1, (report.DayEndLocal - report.DayStartLocal).TotalSeconds);

        foreach (var seg in report.Segments)
        {
            var startOffset = (seg.StartLocal - report.DayStartLocal).TotalSeconds;
            var rect = new System.Windows.Shapes.Rectangle
            {
                Width = Math.Max(1.0, seg.DurationSeconds / totalDaySeconds * width),
                Height = height,
                Fill = GetStateBrush(seg.State),
                ToolTip = BuildSegmentTooltip(seg)
            };
            Canvas.SetLeft(rect, startOffset / totalDaySeconds * width);
            Canvas.SetTop(rect, 0);
            TimelineCanvas.Children.Add(rect);
        }

        var nowOffset = (report.AsOfLocal - report.DayStartLocal).TotalSeconds;
        if (nowOffset > 0 && nowOffset < totalDaySeconds)
        {
            var nowX = nowOffset / totalDaySeconds * width;
            TimelineCanvas.Children.Add(new Line
            {
                X1 = nowX, X2 = nowX, Y1 = 0, Y2 = height,
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(220, 244, 246, 250)),
                StrokeThickness = 1.5
            });
        }

        for (var hour = 0; hour <= 24; hour += 4)
        {
            var x = hour / 24.0 * width;
            var label = new TextBlock { Text = $"{hour:D2}:00", FontSize = 10, Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush") };
            Canvas.SetLeft(label, hour == 24 ? Math.Max(0, x - 30) : (hour == 0 ? 0 : Math.Max(0, x - 14)));
            Canvas.SetTop(label, 2);
            TimelineTicksCanvas.Children.Add(label);
        }
    }

    private void RenderApps(TodayReport report)
    {
        AppsListPanel.Children.Clear();
        if (report.AppDurations.Count == 0) { EmptyStatePanel.Visibility = Visibility.Visible; return; }
        EmptyStatePanel.Visibility = Visibility.Collapsed;
        var maxDuration = report.AppDurations[0].DurationSeconds;
        foreach (var app in report.AppDurations)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 11) };
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var header = new Grid { Margin = new Thickness(0, 0, 0, 5) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var isLive = string.Equals(app.AppName, _coordinator.CurrentLiveAppName, StringComparison.OrdinalIgnoreCase);
            var nameText = new TextBlock
            {
                Text = isLive ? $"●  {app.AppName}" : app.AppName,
                FontSize = 12.5,
                FontWeight = isLive ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = (System.Windows.Media.Brush)FindResource(isLive ? "TextPrimaryBrush" : "TextSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var durText = new TextBlock
            {
                Text = $"{TimeFormatter.FormatDuration(app.DurationSeconds)}  ·  {app.PercentageOfForeground:F0}%",
                FontSize = 11.5,
                Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush")
            };
            Grid.SetColumn(durText, 1);
            header.Children.Add(nameText);
            header.Children.Add(durText);
            var track = new Grid { Height = 6 };
            track.Children.Add(new Border { Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(26, 31, 43)), CornerRadius = new CornerRadius(3) });
            var frac = maxDuration > 0 ? Math.Clamp(app.DurationSeconds / maxDuration, 0.015, 1.0) : 0;
            var fillGrid = new Grid();
            fillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(frac, GridUnitType.Star) });
            fillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0 - frac, GridUnitType.Star) });
            fillGrid.Children.Add(new Border { Background = (System.Windows.Media.Brush)FindResource(isLive ? "AccentGreenBrush" : "AccentBlueBrush"), CornerRadius = new CornerRadius(3) });
            track.Children.Add(fillGrid);
            Grid.SetRow(track, 1);
            row.Children.Add(header);
            row.Children.Add(track);
            AppsListPanel.Children.Add(row);
        }
    }

    private void RenderBreakdown(TodayReport report)
    {
        BreakdownPanel.Children.Clear();
        AddBreakdownRowTo(BreakdownPanel, "Active", report.ForegroundSeconds, "ActiveBarBrush");
        AddBreakdownRowTo(BreakdownPanel, "Idle (est.)", report.IdleEstimateSeconds, "IdleBarBrush");
        AddBreakdownRowTo(BreakdownPanel, "Paused", report.PausedSeconds, "PausedBarBrush");
        AddBreakdownRowTo(BreakdownPanel, "Locked", report.LockedSeconds, "LockedBarBrush");
        AddBreakdownRowTo(BreakdownPanel, "Sleeping", report.SleepingSeconds, "SleepingBarBrush");
        AddBreakdownRowTo(BreakdownPanel, "Excluded", report.ExcludedSeconds, "ExcludedBarBrush");
        AddBreakdownRowTo(BreakdownPanel, "Untracked", report.UntrackedSeconds, "UntrackedBarBrush");
        AddBreakdownRowTo(BreakdownPanel, "Future", report.FutureSeconds, null);
    }

    private void AddBreakdownRowTo(StackPanel panel, string label, double seconds, string? brushKey)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new Ellipse
        {
            Width = 7, Height = 7, Margin = new Thickness(0, 0, 8, 0),
            Fill = brushKey is null ? System.Windows.Media.Brushes.Transparent : (System.Windows.Media.Brush)FindResource(brushKey),
            Stroke = brushKey is null ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(65, 74, 92)) : null,
            StrokeThickness = brushKey is null ? 1 : 0
        });
        var nameText = new TextBlock { Text = label, FontSize = 12, Foreground = (System.Windows.Media.Brush)FindResource(brushKey is null ? "TextMutedBrush" : "TextSecondaryBrush") };
        Grid.SetColumn(nameText, 1);
        var valText = new TextBlock { Text = TimeFormatter.FormatDuration(seconds), FontSize = 12, Foreground = (System.Windows.Media.Brush)FindResource(brushKey is null ? "TextMutedBrush" : "TextPrimaryBrush") };
        Grid.SetColumn(valText, 2);
        grid.Children.Add(nameText);
        grid.Children.Add(valText);
        panel.Children.Add(grid);
    }

    private System.Windows.Media.Brush GetStateBrush(ActivityState state) => state switch
    {
        ActivityState.Active => (System.Windows.Media.Brush)FindResource("ActiveBarBrush"),
        ActivityState.IdleEstimate => (System.Windows.Media.Brush)FindResource("IdleBarBrush"),
        ActivityState.Paused => (System.Windows.Media.Brush)FindResource("PausedBarBrush"),
        ActivityState.Locked => (System.Windows.Media.Brush)FindResource("LockedBarBrush"),
        ActivityState.Sleeping => (System.Windows.Media.Brush)FindResource("SleepingBarBrush"),
        ActivityState.Excluded => (System.Windows.Media.Brush)FindResource("ExcludedBarBrush"),
        _ => (System.Windows.Media.Brush)FindResource("UntrackedBarBrush")
    };

    private static string BuildSegmentTooltip(TimelineSegment seg)
    {
        var label = seg.State == ActivityState.Active ? (seg.AppName ?? "Active") : seg.State.ToString();
        return $"{label}\n{seg.StartLocal:HH:mm:ss} – {seg.EndLocal:HH:mm:ss}\n{TimeFormatter.FormatDuration(seg.DurationSeconds)}";
    }
}
