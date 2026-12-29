# Survey Corp — Windows Activity Tracker & Discipline Companion (Phases 1–3)

A lightweight, local-first, offline Windows companion that tracks laptop time accurately, understands optional approved context, remembers your goals and corrections, sends adaptive non-nagging follow-ups, and runs resource-gated multi-day reflections.

**Everything runs locally and offline.** Zero cloud uploads, zero telemetry, zero accounts, zero model downloads, and zero app blocking.

---

## Published Releases

| Release | Path | Notes |
|---|---|---|
| **Phases 2 & 3 (Current)** | `C:\Projects\Survey Corp\publish\phase-2-3\win-x64\SurveyCorp.exe` | Self-contained `win-x64` Release + `SurveyCorp.NativeHost.exe` (494 files, 180.3 MB) |
| **Phase 1 (Preserved)** | `C:\Projects\Survey Corp\publish\win-x64\SurveyCorp.exe` | Original Phase 1 standalone build (489 files, 180 MB) |

Keep the entire `win-x64\` directory together when copying or moving the app. No .NET SDK is required to launch.

---

## Toolchain & Verified Versions

- **.NET SDK:** `11.0.101` (workspace-local `.tools\dotnet`, pinned in `global.json`)
- **.NET Runtime:** `11.0.1` (`win-x64` self-contained)
- **Packages:** `Microsoft.Data.Sqlite 11.0.1`, `Microsoft.NET.Test.Sdk 18.13.0`, `xunit 2.9.3`, `xunit.runner.visualstudio 4.0.2`
- **Offline OCR:** Built-in `Windows.Media.Ocr.OcrEngine` (`en-GB`, `en-US` detected on this machine)

---

## Privacy & Separate Opt-Ins

Phase 1 elapsed-time tracking remains authoritative (`ActivitySessionEngine` + `DayReportBuilder`). All Phase 2 context sources start **OFF** and are reversible in **Settings**:

- **Richer app context (`EnableRichAppContext`):** Transient window title → coarse topic/category only. Sensitive windows (`password`, `bank`, `incognito`, `1password`, etc.) are skipped.
- **Browser extension bridge (`EnableBrowserContext`):** Focused window & active tab only, approved domains only, no history, no incognito, no query strings.
- **Selective offline OCR (`EnableScreenOcr`):** Explicitly allowed apps only, in-memory downscaled capture with 8×8 frame-diff skip, rate-limited, immediately disposed.

Raw titles, URLs, query strings, page text, screenshots, OCR text, keystrokes, and clipboard contents are **never** written to SQLite, JSON, or logs.

**Local data location (outside the repo):**
- Database: `%LOCALAPPDATA%\SurveyCorp\activity.db` (schema v2 with transactional v1 → v2 migrations)
- Settings: `%LOCALAPPDATA%\SurveyCorp\settings.json`
- Isolated profile override: set `SURVEYCORP_DATA_DIR` before launching.

---

## Optional Browser Extension Setup (Chrome & Edge)

The extension is **never** installed silently. To enable it:

1. Open `chrome://extensions` (or `edge://extensions`) and enable **Developer mode**.
2. Click **Load unpacked** and select `C:\Projects\Survey Corp\browser-extension`.
3. Copy the assigned **Extension ID**.
4. Register the per-user native messaging host restricted to your Extension ID:
   ```powershell
   .\browser-extension\setup.ps1 -ExtensionId <YOUR_EXTENSION_ID>
   ```
5. Enable **Browser extension bridge** and add approved sites (e.g. `youtube.com`, `github.com`, `developer.mozilla.org`) in both the extension popup and Survey Corp **Settings**.

To remove registration later:
```powershell
.\browser-extension\remove.ps1
```

---

## Build, Test & Publish

```powershell
$dotnet = ".\.tools\dotnet\dotnet.exe"
$feed = ".\.tools\nuget-feed"

& $dotnet restore .\SurveyCorp.slnx --source $feed
& $dotnet build .\SurveyCorp.slnx --no-restore -c Release
& $dotnet test .\tests\SurveyCorp.Core.Tests\SurveyCorp.Core.Tests.csproj --no-build -c Release
```

---

## Verification Summary

- **Build:** `0 Warning(s), 0 Error(s)` across all 4 projects (`TreatWarningsAsErrors=true`).
- **Tests:** `15 / 15 passed` (9 Phase 1 regression + 6 Phase 2–3 checkpoint & synthetic benchmark tests).
- **Synthetic Benchmark (`v1.0`):** Core `8/8` and Held-out `4/4` passed (`0` false reminders, `0` missed distractions, `0` unnecessary questions).
- **Real Offline OCR:** Verified `Windows.Media.Ocr.OcrEngine` recognized `'C# Async Await Tutorial'` from an in-memory PNG.
- **Release EXE Performance (AMD Ryzen 7 6800HS, 16 logical cores, 15.3 GB RAM):**

| Build & Mode | Duration | Working Set | Private Memory | Avg CPU |
|---|---:|---:|---:|---:|
| Phase 1 — Tray only | 15s | `68.89 MB` | `16.58 MB` | `0.0065%` |
| **Phase 2–3 — Tray only** | 30s | `71.87 MB` | **`17.61 MB`** (+1.03 MB) | **`0.0065%`** |
| **Phase 2–3 — Dashboard open** | 15s | `164.54 MB` | `94.10 MB` | `0.8198%` |

See [HANDOFF_PHASES_2_3.md](file:///c:/Projects/Survey%20Corp/HANDOFF_PHASES_2_3.md) for full checkpoint status, engineering decisions, and remaining owner manual checks.

---

## Quick Walkthrough

1. Launch `C:\Projects\Survey Corp\publish\phase-2-3\win-x64\SurveyCorp.exe`.
2. Open **Goals** to add an ambition (e.g., *Become a software engineer*) and a daily goal (e.g., *Ship my portfolio*, target 60m).
3. Open **Settings** to keep optional context sources off (Phase 1 mode) or selectively enable richer app context, approved browser sites, or allowed OCR apps.
4. Open **Inbox** to answer delayed follow-ups, clarifications, or weekly pattern reflections, and inspect/reset the adaptive reminder policy.
5. Close **Today** to keep tracking quietly in the tray; use the tray menu to **Pause / Resume** or **Quit**.
