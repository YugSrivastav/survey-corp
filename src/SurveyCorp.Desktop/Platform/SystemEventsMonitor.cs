using Microsoft.Win32;

namespace SurveyCorp.Desktop.Platform;

/// <summary>
/// Listens to Windows session lock/unlock and power suspend/resume events.
/// </summary>
public sealed class SystemEventsMonitor : IDisposable
{
    public event Action? SessionLocked;
    public event Action? SessionUnlocked;
    public event Action? SystemSuspended;
    public event Action? SystemResumed;

    private bool _started;
    private bool _disposed;

    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        switch (e.Reason)
        {
            case SessionSwitchReason.SessionLock:
                SessionLocked?.Invoke();
                break;
            case SessionSwitchReason.SessionUnlock:
                SessionUnlocked?.Invoke();
                break;
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        switch (e.Mode)
        {
            case PowerModes.Suspend:
                SystemSuspended?.Invoke();
                break;
            case PowerModes.Resume:
                SystemResumed?.Invoke();
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_started)
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        }
    }
}
