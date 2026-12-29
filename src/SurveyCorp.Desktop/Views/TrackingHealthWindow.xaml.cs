using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SurveyCorp.Core.Health;
using SurveyCorp.Desktop.Platform;
using SurveyCorp.Desktop.ViewModels;

namespace SurveyCorp.Desktop.Views;

public partial class TrackingHealthWindow : System.Windows.Window
{
    private readonly TrackerCoordinator _coordinator;
    private readonly DispatcherTimer _refreshTimer;
    private string _scope = "today";
    private bool _allowClose;

    private sealed record SourceRowVm(
        string DisplayName,
        string StateLabel,
        string Permission,
        string Connection,
        string LastSignalAge,
        string LastAcceptedAge,
        string FreshnessLimit,
        string Counts,
        string LastReason,
        string Remedy);

    public TrackingHealthWindow(TrackerCoordinator coordinator)
    {
        InitializeComponent();
        _coordinator = coordinator;

        // Refresh ~1s ONLY while this window is visible.
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _refreshTimer.Tick += (_, _) => RefreshNow();

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                RefreshNow();
                _refreshTimer.Start();
            }
            else
            {
                _refreshTimer.Stop();
            }
        };

        Closing += (_, e) =>
        {
            _refreshTimer.Stop();
            if (!_allowClose)
            {
                e.Cancel = true;
                Hide();
            }
        };
    }

    public bool IsPollingActive => _refreshTimer.IsEnabled;

    public void AllowCloseAndClose()
    {
        _allowClose = true;
        _refreshTimer.Stop();
        Close();
    }

    public void RefreshNow()
    {
        var snap = _coordinator.BuildHealthSnapshot(_scope);
        RenderSnapshot(snap);
    }

    private void OnScopeTodayClick(object sender, RoutedEventArgs e)
    {
        _scope = "today";
        ScopeTodayBtn.Style = (Style)FindResource("PrimaryButton");
        ScopeSessionBtn.Style = (Style)FindResource("GhostButton");
        RefreshNow();
    }

    private void OnScopeSessionClick(object sender, RoutedEventArgs e)
    {
        _scope = "session";
        ScopeSessionBtn.Style = (Style)FindResource("PrimaryButton");
        ScopeTodayBtn.Style = (Style)FindResource("GhostButton");
        RefreshNow();
    }

    private void RenderSnapshot(TrackingHealthSnapshot snap)
    {
        OverallStateTitle.Text = FormatStateLabel(snap.OverallState);
        OverallReasonText.Text = snap.OverallReason;
        OverallDot.Fill = GetStateBrush(snap.OverallState);

        EligibleText.Text = TimeFormatter.FormatDuration(snap.EligibleSeconds);
        ClassifiedText.Text = TimeFormatter.FormatDuration(snap.ClassifiedSeconds);
        PassiveText.Text = $"Passive media: {TimeFormatter.FormatDuration(snap.PassiveMediaSeconds)}";
        UnknownText.Text = TimeFormatter.FormatDuration(snap.UnknownSeconds);
        CoverageText.Text = snap.CoverageRatio.HasValue ? $"{snap.CoverageRatio.Value * 100:F1}%" : "N/A";
        LastVerifiedText.Text = snap.LastVerifiedEndToEndUtc.HasValue
            ? $"Last commit: {FormatAge(snap.CapturedUtc - snap.LastVerifiedEndToEndUtc.Value)} ago"
            : "Last commit: never";
        AlertsText.Text = $"{snap.StaleSourceCount} stale · {snap.UnresolvedErrorCount} err";
        ScopeText.Text = $"Scope: {(_scope == "today" ? "Today" : "Session")} · {snap.CapturedUtc.ToLocalTime():HH:mm:ss}";

        SourcesGrid.ItemsSource = snap.Sources.Select(s => new SourceRowVm(
            s.DisplayName,
            FormatStateLabel(s.State),
            s.Permission,
            s.Connection,
            s.LastSignalUtc.HasValue ? FormatAge(snap.CapturedUtc - s.LastSignalUtc.Value) : "never",
            s.LastAcceptedUtc.HasValue ? FormatAge(snap.CapturedUtc - s.LastAcceptedUtc.Value) : "never",
            s.FreshnessLimitSeconds.HasValue ? $"{s.FreshnessLimitSeconds}s" : "N/A",
            $"{s.AcceptedCount} / {s.RejectedCount}",
            s.LastReason,
            s.Remedy)).ToList();

        var p = snap.Pipeline;
        PipelineText.Text =
            $"Received: {p.Received}  Validated: {p.Validated}  Classified: {p.Classified}  Committed: {p.Committed}\n" +
            $"Reconciled: {p.Reconciled}  Decisions: {p.DecisionEvaluated}  Delivered: {p.Delivered}\n" +
            $"Pending: {p.Pending}  Filtered: {p.Filtered}  Superseded: {p.Superseded}  Unknown: {p.Unknown}\n" +
            $"Deduplicated: {p.Deduplicated}  Suppressed: {p.Suppressed}  Dropped: {p.Dropped}  Failed: {p.Failed}  Expired: {p.Expired}\n" +
            $"Queue: {p.QueueDepth} (high-water {p.QueueHighWater})  Latency: last {p.LastLatencyMs:F1} ms · p95 {p.P95LatencyMs:F1} ms";

        RecentReasonsText.Text = snap.RecentReasons.Count > 0
            ? string.Join("\n", snap.RecentReasons)
            : "No errors recorded.";
    }

    private void OnVerifyNowClick(object sender, RoutedEventArgs e)
    {
        var report = _coordinator.RunLocalSelfTest();
        SelfTestSummaryText.Text = report.OverallPassed
            ? $"Self-test passed at {report.RunUtc.ToLocalTime():HH:mm:ss} (passive checks + isolated temp DB)."
            : $"Self-test found failures at {report.RunUtc.ToLocalTime():HH:mm:ss}.";
        SelfTestPanel.Children.Clear();
        foreach (var st in report.Stages)
        {
            var icon = st.Outcome switch
            {
                SelfTestOutcome.Pass => "✓",
                SelfTestOutcome.Fail => "✕",
                SelfTestOutcome.Skipped => "–",
                _ => "!"
            };
            var row = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
            row.Children.Add(new TextBlock
            {
                Text = $"{icon} {st.StageName} [{st.Outcome}] ({st.ElapsedMs:F1} ms)",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource(st.Outcome == SelfTestOutcome.Fail ? "IdleBarBrush" : "TextPrimaryBrush")
            });
            row.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(st.Remedy) ? st.Detail : $"{st.Detail} — {st.Remedy}",
                FontSize = 11,
                Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap
            });
            SelfTestPanel.Children.Add(row);
        }
        RefreshNow();
    }

    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        var snap = _coordinator.BuildHealthSnapshot(_scope);
        var json = TrackingHealthTracker.BuildRedactedExportJson(snap);
        var preview = new System.Windows.Window
        {
            Title = "Redacted Tracking Health JSON Export Preview",
            Width = 720,
            Height = 540,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (System.Windows.Media.Brush)FindResource("BgBrush")
        };
        var dock = new DockPanel { Margin = new Thickness(12) };
        var bar = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), FontSize = 11.5, Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush") };
        var copyBtn = new System.Windows.Controls.Button { Content = "Copy JSON", Style = (Style)FindResource("GhostButton"), Margin = new Thickness(0, 0, 8, 0) };
        copyBtn.Click += (_, _) => { System.Windows.Clipboard.SetText(json); status.Text = "Copied redacted JSON."; };
        var saveBtn = new System.Windows.Controls.Button { Content = "Save JSON…", Style = (Style)FindResource("PrimaryButton") };
        saveBtn.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "JSON files (*.json)|*.json", FileName = $"surveycorp-health-{DateTime.Now:yyyyMMdd-HHmm}.json" };
            if (dlg.ShowDialog(preview) == true)
            {
                System.IO.File.WriteAllText(dlg.FileName, json);
                status.Text = "Saved redacted JSON.";
            }
        };
        bar.Children.Add(status);
        bar.Children.Add(copyBtn);
        bar.Children.Add(saveBtn);
        DockPanel.SetDock(bar, Dock.Bottom);
        dock.Children.Add(bar);
        dock.Children.Add(new System.Windows.Controls.TextBox
        {
            Text = json,
            IsReadOnly = true,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 11.5,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(14, 17, 22)),
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        preview.Content = dock;
        preview.ShowDialog();
    }

    private void OnResetDiagnosticsClick(object sender, RoutedEventArgs e)
    {
        _coordinator.ResetDiagnostics();
        SelfTestPanel.Children.Clear();
        SelfTestSummaryText.Text = "Diagnostics counters reset. Personal activity records were NOT changed.";
        RefreshNow();
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        var win = new SettingsWindow(_coordinator) { Owner = this };
        win.ShowDialog();
        RefreshNow();
    }

    private static string FormatAge(TimeSpan ts)
    {
        var s = Math.Max(0, ts.TotalSeconds);
        if (s < 60) return $"{s:F0}s";
        if (s < 3600) return $"{s / 60:F0}m";
        return $"{s / 3600:F1}h";
    }

    private static string FormatStateLabel(HealthSourceState s) => s switch
    {
        HealthSourceState.Active => "● Active",
        HealthSourceState.Waiting => "○ Waiting",
        HealthSourceState.Off => "– Off",
        HealthSourceState.Paused => "‖ Paused",
        HealthSourceState.Blocked => "⊘ Blocked",
        HealthSourceState.Stale => "⚠ Stale",
        HealthSourceState.Disconnected => "✕ Disconnected",
        HealthSourceState.Error => "✕ Error",
        HealthSourceState.Unsupported => "— Unsupported",
        _ => s.ToString()
    };

    private System.Windows.Media.Brush GetStateBrush(HealthSourceState s) => s switch
    {
        HealthSourceState.Active => (System.Windows.Media.Brush)FindResource("ActiveBarBrush"),
        HealthSourceState.Stale or HealthSourceState.Waiting => (System.Windows.Media.Brush)FindResource("IdleBarBrush"),
        HealthSourceState.Error or HealthSourceState.Disconnected => new SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 95, 95)),
        _ => (System.Windows.Media.Brush)FindResource("TextMutedBrush")
    };
}
