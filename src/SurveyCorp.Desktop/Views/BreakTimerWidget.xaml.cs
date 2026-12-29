using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using SurveyCorp.Desktop.Platform;

namespace SurveyCorp.Desktop.Views;

/// <summary>
/// Sleek macOS-style floating always-on-top mini pill timer docked just above the Windows taskbar
/// (bottom-right corner of WorkArea). Draggable, live MM:SS countdown, +5m, End.
/// </summary>
public partial class BreakTimerWidget : System.Windows.Window
{
    private readonly TrackerCoordinator _coordinator;
    private readonly DispatcherTimer _tick;
    public event Action? BreakEnded;

    public BreakTimerWidget(TrackerCoordinator coordinator)
    {
        InitializeComponent();
        _coordinator = coordinator;

        _tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _tick.Tick += (_, _) => UpdateCountdown();

        Loaded += (_, _) =>
        {
            DockAboveTaskbar();
            UpdateCountdown();
            _tick.Start();
        };

        Closed += (_, _) => _tick.Stop();
    }

    private void DockAboveTaskbar()
    {
        var wa = SystemParameters.WorkArea;
        Left = Math.Max(wa.Left + 8, wa.Right - Width - 16);
        Top = Math.Max(wa.Top + 8, wa.Bottom - Height - 12);
    }

    public void UpdateCountdown()
    {
        if (!_coordinator.IsInPlannedBreak)
        {
            _tick.Stop();
            BreakEnded?.Invoke();
            Close();
            return;
        }

        BreakTitleText.Text = _coordinator.PlannedBreakLabel;
        var secs = _coordinator.PlannedBreakRemainingSeconds;
        var ts = TimeSpan.FromSeconds(secs);
        CountdownText.Text = ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private void OnAddFiveClick(object sender, RoutedEventArgs e)
    {
        var remMin = Math.Max(1, (int)Math.Ceiling(_coordinator.PlannedBreakRemainingSeconds / 60.0));
        _coordinator.StartPlannedBreak(remMin + 5, _coordinator.PlannedBreakLabel);
        UpdateCountdown();
    }

    private void OnEndBreakClick(object sender, RoutedEventArgs e)
    {
        _coordinator.EndPlannedBreak();
        _tick.Stop();
        BreakEnded?.Invoke();
        Close();
    }

    private void OnDragWindow(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            try { DragMove(); } catch { }
        }
    }
}
