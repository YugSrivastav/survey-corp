using System.Runtime.InteropServices;
using System.Text;
using SurveyCorp.Core.TimeAccounting;

namespace SurveyCorp.Desktop.Platform;

/// <summary>
/// Event-driven Win32 foreground app observer and idle-time reader.
/// Privacy guarantee: NEVER reads window titles, URLs, screenshots, or raw input events.
/// Only resolves the foreground executable's basename and system last-input elapsed seconds.
/// </summary>
public sealed class ForegroundTracker : IDisposable
{
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0000;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    private delegate void WinEventDelegate(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    private readonly WinEventDelegate _winEventCallback;
    private nint _hookHandle;
    private bool _disposed;

    public event Action<string?>? ForegroundAppChanged;

    public ForegroundTracker()
    {
        // Keep delegate alive in a field so GC never collects it while hook is active.
        _winEventCallback = OnWinEvent;
    }

    public void Start()
    {
        if (_hookHandle != 0)
        {
            return;
        }

        _hookHandle = SetWinEventHook(
            EVENT_SYSTEM_FOREGROUND,
            EVENT_SYSTEM_FOREGROUND,
            0,
            _winEventCallback,
            0,
            0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    }

    public string? GetCurrentForegroundAppName()
    {
        var hwnd = GetForegroundWindow();
        return hwnd == 0 ? null : ResolveAppName(hwnd);
    }

    /// <summary>
    /// Reads the current foreground window title STRICTLY transiently in memory.
    /// Caller MUST gate on EnableRichAppContext opt-in and never persist or log the result.
    /// </summary>
    public string? GetTransientForegroundTitle()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0)
        {
            return null;
        }

        try
        {
            var buffer = new char[256];
            var len = GetWindowText(hwnd, buffer, buffer.Length);
            return len > 0 ? new string(buffer, 0, len) : null;
        }
        catch
        {
            return null;
        }
    }

    public TimeSpan GetSystemIdleDuration()
    {
        var (_, idle) = GetSystemIdleState();
        return idle;
    }

    public (uint RawLastInputTick, TimeSpan IdleDuration) GetSystemIdleState()
    {
        var info = new LASTINPUTINFO
        {
            cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>()
        };

        if (!GetLastInputInfo(ref info))
        {
            return (0, TimeSpan.Zero);
        }

        // Use low 32 bits of GetTickCount64 for wrap-safe unsigned subtraction against LASTINPUTINFO.dwTime.
        var nowTick = unchecked((uint)GetTickCount64());
        var elapsedMs = unchecked(nowTick - info.dwTime);
        return (info.dwTime, TimeSpan.FromMilliseconds(elapsedMs));
    }

    private void OnWinEvent(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (eventType != EVENT_SYSTEM_FOREGROUND || hwnd == 0)
        {
            return;
        }

        var appName = ResolveAppName(hwnd);
        ForegroundAppChanged?.Invoke(appName);
    }

    private static string? ResolveAppName(nint hwnd)
    {
        try
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0)
            {
                return null;
            }

            var processHandle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (processHandle == 0)
            {
                return null;
            }

            try
            {
                var buffer = new char[512];
                var size = (uint)buffer.Length;
                if (!QueryFullProcessImageName(processHandle, 0, buffer, ref size) || size == 0)
                {
                    return null;
                }

                // Immediately discard directory path; store only normalized app identity.
                var fullPath = new string(buffer, 0, (int)size);
                return AppNameNormalizer.Normalize(fullPath);
            }
            finally
            {
                CloseHandle(processHandle);
            }
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hookHandle != 0)
        {
            UnhookWinEvent(_hookHandle);
            _hookHandle = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(
        uint eventMin,
        uint eventMax,
        nint hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(nint hWinEventHook);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(nint hProcess, uint dwFlags, char[] lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll")]
    private static extern ulong GetTickCount64();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hWnd, char[] lpString, int nMaxCount);
}
