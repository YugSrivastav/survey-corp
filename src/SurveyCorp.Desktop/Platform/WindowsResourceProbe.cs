using System.Runtime.InteropServices;
using SurveyCorp.Core.Reflection;

namespace SurveyCorp.Desktop.Platform;

/// <summary>
/// Lightweight Win32 resource probe for AC power, available RAM, and CPU usage.
/// Never reads user content.
/// </summary>
public sealed class WindowsResourceProbe
{
    private long _lastIdleTime;
    private long _lastKernelTime;
    private long _lastUserTime;
    private bool _hasBaseline;

    public ResourceSnapshot Capture(TimeSpan idleDuration, bool isPlayingMedia, bool isPausedOrLockedOrSleeping)
    {
        var onAc = IsOnAcPower(out var powerKnown);
        var availRamMb = GetAvailableRamMb(out var ramKnown);
        var cpuPct = SampleCpuPercent(out var cpuKnown);

        return new ResourceSnapshot(
            IsOnAcPower: onAc,
            IdleDuration: idleDuration,
            AverageCpuPercent30s: cpuPct,
            AvailableRamMb: availRamMb,
            IsPlayingMedia: isPlayingMedia,
            IsPresentationOrGaming: false,
            IsUserPausedOrLockedOrSleeping: isPausedOrLockedOrSleeping,
            IsUnknownState: !(powerKnown && ramKnown && cpuKnown));
    }

    private static bool IsOnAcPower(out bool known)
    {
        if (GetSystemPowerStatus(out var status) && status.ACLineStatus <= 1)
        {
            known = true;
            return status.ACLineStatus == 1;
        }

        known = false;
        return false;
    }

    private static double GetAvailableRamMb(out bool known)
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref mem))
        {
            known = true;
            return mem.ullAvailPhys / (1024.0 * 1024.0);
        }

        known = false;
        return 0;
    }

    private double SampleCpuPercent(out bool known)
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
        {
            known = false;
            return 100.0;
        }

        var i = ToInt64(idle);
        var k = ToInt64(kernel);
        var u = ToInt64(user);

        if (!_hasBaseline)
        {
            _lastIdleTime = i;
            _lastKernelTime = k;
            _lastUserTime = u;
            _hasBaseline = true;
            known = false;
            return 0.0;
        }

        var dIdle = i - _lastIdleTime;
        var dKernel = k - _lastKernelTime;
        var dUser = u - _lastUserTime;
        _lastIdleTime = i;
        _lastKernelTime = k;
        _lastUserTime = u;

        var total = dKernel + dUser;
        if (total <= 0)
        {
            known = false;
            return 0.0;
        }

        known = true;
        return Math.Clamp((1.0 - (double)dIdle / total) * 100.0, 0.0, 100.0);
    }

    private static long ToInt64(FILETIME ft) => ((long)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public int dwLowDateTime;
        public int dwHighDateTime;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);
}
