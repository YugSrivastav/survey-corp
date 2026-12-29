using System.Security.Cryptography;
using System.Text;
using SurveyCorp.Core.Privacy;
using SurveyCorp.Desktop.Platform;
using SurveyCorp.Desktop.Views;

namespace SurveyCorp.Desktop;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _wakeEvent;
    private CancellationTokenSource? _wakeListenerCts;
    private TrackerCoordinator? _coordinator;
    private TrayIconController? _tray;
    private TodayWindow? _todayWindow;
    private TrackingHealthWindow? _healthWindow;
    private BreakTimerWidget? _breakWidget;
    private ConsentWindow? _consentWindow;
    private bool _isQuitting;

    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);

        var instanceScope = ComputeInstanceScope(DataPaths.GetDataDirectory());
        var mutexName = $"Local\\SurveyCorp.SingleInstance.{instanceScope}";
        var wakeEventName = $"Local\\SurveyCorp.Wake.{instanceScope}";

        _singleInstanceMutex = new Mutex(initiallyOwned: true, name: mutexName, out var createdNew);
        if (!createdNew)
        {
            // Another instance is already running for this data profile. Signal it to open Today.
            try
            {
                using var existingWake = EventWaitHandle.OpenExisting(wakeEventName);
                existingWake.Set();
            }
            catch
            {
                // Best effort wake signal.
            }

            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Shutdown(0);
            return;
        }

        _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, wakeEventName);
        StartWakeListener();

        var startInBackground = e.Args.Any(a =>
            string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase));

        _coordinator = new TrackerCoordinator();
        _coordinator.InitializeStorage();

        _tray = new TrayIconController();
        _tray.OpenTodayRequested += () => Dispatcher.BeginInvoke(ShowTodayOrConsent);
        _tray.OpenHealthRequested += () => Dispatcher.BeginInvoke(ShowHealthWindow);
        _tray.TogglePauseRequested += () => Dispatcher.BeginInvoke(() => _coordinator?.TogglePause());
        _tray.TimedPauseRequested += mins => Dispatcher.BeginInvoke(() => _coordinator?.StartTimedPause(mins));
        _tray.QuitRequested += () => Dispatcher.BeginInvoke(QuitApplication);

        _coordinator.StatusChanged += (status, isPaused) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _tray?.UpdateStatus(status, isPaused, awaitingConsent: !_coordinator.Settings.HasConsented);
                _todayWindow?.RefreshIfVisible();
            });
        };

        if (_coordinator.Settings.HasConsented)
        {
            _coordinator.StartTracking();
            _tray.UpdateStatus(_coordinator.CurrentStatusLabel, _coordinator.Settings.IsPaused, awaitingConsent: false);

            if (!startInBackground)
            {
                ShowTodayWindow();
            }
        }
        else
        {
            _tray.UpdateStatus("Waiting for opt-in", false, awaitingConsent: true);
            if (!startInBackground)
            {
                ShowConsentWindow();
            }
        }
    }

    private void StartWakeListener()
    {
        if (_wakeEvent is null)
        {
            return;
        }

        _wakeListenerCts = new CancellationTokenSource();
        var ct = _wakeListenerCts.Token;
        var wake = _wakeEvent;

        Task.Run(() =>
        {
            var handles = new[] { wake, ct.WaitHandle };
            while (!ct.IsCancellationRequested)
            {
                var signaled = WaitHandle.WaitAny(handles);
                if (signaled == 0 && !_isQuitting)
                {
                    Dispatcher.BeginInvoke(ShowTodayOrConsent);
                }
                else
                {
                    break;
                }
            }
        }, ct);
    }

    private void ShowTodayOrConsent()
    {
        if (_coordinator is null || _isQuitting)
        {
            return;
        }

        if (_coordinator.Settings.HasConsented)
        {
            ShowTodayWindow();
        }
        else
        {
            ShowConsentWindow();
        }
    }

    private void ShowConsentWindow()
    {
        if (_coordinator is null)
        {
            return;
        }

        if (_consentWindow is not null)
        {
            _consentWindow.Show();
            _consentWindow.Activate();
            return;
        }

        _consentWindow = new ConsentWindow(_coordinator.DataDirectory);
        _consentWindow.ConsentAccepted += startWithWindows =>
        {
            _coordinator.AcceptConsentAndStart(startWithWindows);
            _tray?.UpdateStatus(_coordinator.CurrentStatusLabel, _coordinator.Settings.IsPaused, awaitingConsent: false);
            _consentWindow?.Close();
            _consentWindow = null;
            ShowTodayWindow();
        };
        _consentWindow.QuitRequested += QuitApplication;
        _consentWindow.Closed += (_, _) => _consentWindow = null;
        _consentWindow.Show();
        _consentWindow.Activate();
    }

    private void ShowTodayWindow()
    {
        if (_coordinator is null)
        {
            return;
        }

        if (_todayWindow is null)
        {
            _todayWindow = new TodayWindow(_coordinator);
            _todayWindow.Closed += (_, _) => _todayWindow = null;
        }

        if (!_todayWindow.IsVisible)
        {
            _todayWindow.Show();
        }

        if (_todayWindow.WindowState == System.Windows.WindowState.Minimized)
        {
            _todayWindow.WindowState = System.Windows.WindowState.Normal;
        }

        _todayWindow.Activate();
        _todayWindow.RefreshNow();
    }

    public void ShowHealthWindow()
    {
        if (_coordinator is null || _isQuitting)
        {
            return;
        }

        if (_healthWindow is null)
        {
            _healthWindow = new TrackingHealthWindow(_coordinator);
            _healthWindow.Closed += (_, _) => _healthWindow = null;
        }

        if (!_healthWindow.IsVisible)
        {
            _healthWindow.Show();
        }

        if (_healthWindow.WindowState == System.Windows.WindowState.Minimized)
        {
            _healthWindow.WindowState = System.Windows.WindowState.Normal;
        }

        _healthWindow.Activate();
        _healthWindow.RefreshNow();
    }

    public void ShowBreakTimerWidget()
    {
        if (_coordinator is null || _isQuitting || !_coordinator.IsInPlannedBreak)
        {
            return;
        }

        if (_breakWidget is null)
        {
            _breakWidget = new BreakTimerWidget(_coordinator);
            _breakWidget.Closed += (_, _) => _breakWidget = null;
            _breakWidget.BreakEnded += () => _todayWindow?.RefreshIfVisible();
            _breakWidget.Show();
        }
        else
        {
            _breakWidget.UpdateCountdown();
            _breakWidget.Show();
        }
    }

    private void QuitApplication()
    {
        if (_isQuitting)
        {
            return;
        }

        _isQuitting = true;
        _wakeListenerCts?.Cancel();

        try
        {
            _breakWidget?.Close();
            _healthWindow?.AllowCloseAndClose();
            _todayWindow?.AllowCloseAndClose();
            _consentWindow?.Close();
        }
        catch
        {
            // Ignore shutdown window race.
        }

        _coordinator?.Shutdown();
        _tray?.Dispose();
        _coordinator?.Dispose();
        _wakeListenerCts?.Dispose();
        _wakeEvent?.Dispose();

        if (_singleInstanceMutex is not null)
        {
            try
            {
                _singleInstanceMutex.ReleaseMutex();
            }
            catch
            {
                // Ignore if not owned.
            }

            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }

        Shutdown(0);
    }

    private static string ComputeInstanceScope(string dataDirectory)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(dataDirectory.ToUpperInvariant()));
        return Convert.ToHexString(bytes)[..12];
    }
}
