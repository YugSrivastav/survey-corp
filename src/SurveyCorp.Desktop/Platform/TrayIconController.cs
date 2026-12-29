using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SurveyCorp.Desktop.Platform;

/// <summary>
/// Lightweight system tray icon with programmatic minimalist monochrome status glyph.
/// </summary>
public sealed class TrayIconController : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _openTodayItem;
    private readonly ToolStripMenuItem _openHealthItem;
    private readonly ToolStripMenuItem _pauseResumeItem;
    private readonly ToolStripMenuItem _quitItem;
    private readonly Dictionary<string, Icon> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public event Action? OpenTodayRequested;
    public event Action? OpenHealthRequested;
    public event Action? TogglePauseRequested;
    public event Action<int>? TimedPauseRequested;
    public event Action? QuitRequested;

    public TrayIconController()
    {
        var menu = new ContextMenuStrip();

        _statusItem = new ToolStripMenuItem("Survey Corp — Starting")
        {
            Enabled = false
        };
        _openTodayItem = new ToolStripMenuItem("Open Today");
        _openTodayItem.Font = new Font(_openTodayItem.Font, FontStyle.Bold);
        _openTodayItem.Click += (_, _) => OpenTodayRequested?.Invoke();

        _openHealthItem = new ToolStripMenuItem("Tracking Health");
        _openHealthItem.Click += (_, _) => OpenHealthRequested?.Invoke();

        _pauseResumeItem = new ToolStripMenuItem("Pause");
        _pauseResumeItem.Click += (_, _) => TogglePauseRequested?.Invoke();

        var timedPauseMenu = new ToolStripMenuItem("Pause for…");
        foreach (var mins in new[] { 15, 30, 60 })
        {
            var m = mins;
            var item = new ToolStripMenuItem($"{m} minutes");
            item.Click += (_, _) => TimedPauseRequested?.Invoke(m);
            timedPauseMenu.DropDownItems.Add(item);
        }

        _quitItem = new ToolStripMenuItem("Quit");
        _quitItem.Click += (_, _) => QuitRequested?.Invoke();

        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_openTodayItem);
        menu.Items.Add(_openHealthItem);
        menu.Items.Add(_pauseResumeItem);
        menu.Items.Add(timedPauseMenu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_quitItem);

        _notifyIcon = new NotifyIcon
        {
            Text = "Survey Corp",
            Icon = GetOrCreateIcon("Active"),
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => OpenTodayRequested?.Invoke();
    }

    public void UpdateStatus(string status, bool isPaused, bool awaitingConsent = false)
    {
        if (_disposed)
        {
            return;
        }

        _statusItem.Text = awaitingConsent
            ? "Status: Waiting for opt-in"
            : $"Status: {status}";

        var tooltip = awaitingConsent
            ? "Survey Corp — Waiting for opt-in"
            : $"Survey Corp — {status}";
        _notifyIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;

        _pauseResumeItem.Enabled = !awaitingConsent;
        _pauseResumeItem.Text = isPaused ? "Resume" : "Pause";

        var iconKey = awaitingConsent ? "Waiting" : status;
        _notifyIcon.Icon = GetOrCreateIcon(iconKey);
    }

    private Icon GetOrCreateIcon(string statusKey)
    {
        if (_iconCache.TryGetValue(statusKey, out var cached))
        {
            return cached;
        }

        var color = statusKey switch
        {
            "Active" => Color.FromArgb(255, 224, 228, 232),
            "Idle (estimate)" => Color.FromArgb(255, 198, 166, 100),
            "Paused" => Color.FromArgb(255, 130, 138, 148),
            "Locked" => Color.FromArgb(255, 110, 118, 130),
            "Sleeping" => Color.FromArgb(255, 92, 104, 128),
            _ => Color.FromArgb(255, 150, 156, 164)
        };

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(Color.FromArgb(255, 14, 17, 22));
            g.FillEllipse(bgBrush, 1, 1, 30, 30);

            using var ringPen = new Pen(color, 2.5f);
            g.DrawEllipse(ringPen, 5, 5, 22, 22);

            if (string.Equals(statusKey, "Paused", StringComparison.OrdinalIgnoreCase))
            {
                using var barBrush = new SolidBrush(color);
                g.FillRectangle(barBrush, 11, 10, 3.5f, 12);
                g.FillRectangle(barBrush, 17.5f, 10, 3.5f, 12);
            }
            else
            {
                using var dotBrush = new SolidBrush(color);
                g.FillEllipse(dotBrush, 12, 12, 8, 8);
            }
        }

        var hIcon = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(hIcon).Clone();
        DestroyIcon(hIcon);
        _iconCache[statusKey] = icon;
        return icon;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        foreach (var icon in _iconCache.Values)
        {
            icon.Dispose();
        }

        _iconCache.Clear();
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);
}
