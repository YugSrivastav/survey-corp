using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace SurveyCorp.Desktop.Platform;

/// <summary>
/// Selective, in-memory window capture &amp; offline OCR service using Windows.Media.Ocr
/// (via Windows PowerShell WinRT only when explicitly triggered on an allowed window, or
/// cleanly reports unavailable when no recognizer is present).
///
/// Privacy guarantees:
/// - Frames stay strictly in memory (downscaled, diff-checked, immediately disposed).
/// - Skips protected/minimized windows and respects rate limit.
/// - NEVER writes screenshots or OCR text to disk, database, or logs.
/// </summary>
public sealed class WindowOcrService
{
    private ulong _lastFrameHash;
    private DateTimeOffset _lastOcrUtc = DateTimeOffset.MinValue;
    private bool? _cachedAvailable;

    public WindowOcrService()
    {
    }

    public bool IsAvailable
    {
        get
        {
            if (_cachedAvailable.HasValue) return _cachedAvailable.Value;
            _cachedAvailable = OperatingSystem.IsWindows() && ProbeRecognizerInstalled();
            return _cachedAvailable.Value;
        }
    }

    private static bool ProbeRecognizerInstalled()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"Add-Type -AssemblyName System.Runtime.WindowsRuntime; [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime] | Out-Null; if ([Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()) { exit 0 } else { exit 2 }\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return false;
            if (!p.WaitForExit(4000)) { try { p.Kill(true); } catch { } return false; }
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public string? TryExtractTransientTextForActiveWindow(nint hwnd, int minIntervalSeconds, CancellationToken ct)
    {
        if (!IsAvailable || hwnd == 0 || ct.IsCancellationRequested)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        if ((now - _lastOcrUtc).TotalSeconds < Math.Max(5, minIntervalSeconds))
        {
            return null;
        }

        if (!GetWindowRect(hwnd, out var rect))
        {
            return null;
        }

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width < 64 || height < 64)
        {
            return null;
        }

        // Cap capture size to avoid excessive memory / CPU.
        var targetW = Math.Min(width, 960);
        var targetH = Math.Min(height, 540);

        using var rawBmp = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(rawBmp))
        {
            var hdc = g.GetHdc();
            try
            {
                // PW_RENDERFULLCONTENT = 2; returns false for protected/DRM windows.
                var ok = PrintWindow(hwnd, hdc, 2);
                if (!ok)
                {
                    return null;
                }
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }

        using var scaled = new Bitmap(rawBmp, new Size(targetW, targetH));
        var hash = ComputeQuickHash(scaled);
        if (hash == _lastFrameHash && _lastFrameHash != 0)
        {
            // Frame unchanged since last OCR burst; skip expensive recognition.
            return null;
        }

        _lastFrameHash = hash;
        _lastOcrUtc = now;

        // Encode in-memory PNG bytes only (never touches disk).
        using var ms = new MemoryStream();
        scaled.Save(ms, ImageFormat.Png);
        var base64 = Convert.ToBase64String(ms.ToArray());

        return RunOfflineWindowsOcr(base64, ct);
    }

    private static string? RunOfflineWindowsOcr(string base64Png, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return null;
        }

        // Invoke built-in offline Windows.Media.Ocr via a short-lived hidden PowerShell call
        // passing the PNG bytes via stdin (never written to disk, zero command-line exposure).
        // This preserves standalone EXE compatibility without requiring MSIX package identity.
        const string script = """
            $ErrorActionPreference = 'Stop'
            $b64 = [Console]::In.ReadToEnd().Trim()
            if (-not $b64) { exit 0 }
            $bytes = [Convert]::FromBase64String($b64)
            Add-Type -AssemblyName System.Runtime.WindowsRuntime
            [Windows.Storage.Streams.InMemoryRandomAccessStream, Windows.Storage.Streams, ContentType = WindowsRuntime] | Out-Null
            [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics.Imaging, ContentType = WindowsRuntime] | Out-Null
            [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime] | Out-Null
            $asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
                $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
            })[0]
            function Await($op, $t) { $task = $asTaskGeneric.MakeGenericMethod($t).Invoke($null, @($op)); $task.Wait(); return $task.Result }
            $ms = New-Object System.IO.MemoryStream(,$bytes)
            $ras = [System.IO.WindowsRuntimeStreamExtensions]::AsRandomAccessStream($ms)
            $decoder = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($ras)) ([Windows.Graphics.Imaging.BitmapDecoder])
            $sb = Await ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
            $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
            if ($null -eq $engine) { exit 0 }
            $res = Await ($engine.RecognizeAsync($sb)) ([Windows.Media.Ocr.OcrResult])
            [Console]::Out.Write($res.Text)
            $ras.Dispose(); $ms.Dispose()
            """;

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" + script.Replace("\"", "\\\"") + "\"",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null)
            {
                return null;
            }

            proc.StandardInput.Write(base64Png);
            proc.StandardInput.Close();

            var text = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(8000))
            {
                try { proc.Kill(true); } catch { }
                return null;
            }

            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    private static ulong ComputeQuickHash(Bitmap bmp)
    {
        // 8x8 grayscale average hash for ultra-cheap unchanged-frame skipping.
        using var tiny = new Bitmap(bmp, new Size(8, 8));
        var values = new int[64];
        var sum = 0;
        var idx = 0;
        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                var c = tiny.GetPixel(x, y);
                var lum = (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
                values[idx++] = lum;
                sum += lum;
            }
        }

        var avg = sum / 64;
        ulong hash = 0;
        for (var i = 0; i < 64; i++)
        {
            if (values[i] >= avg)
            {
                hash |= 1UL << i;
            }
        }

        return hash;
    }

    public static nint GetActiveWindowHandle() => GetForegroundWindow();

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);
}
