# Autonomous Engineering Decisions — Phase 5 Complete (`Survey Corp`)

This log records every independent engineering decision made during the autonomous Phase 5 Complete build (while Astra was away). Each entry explains **what was decided**, **why**, **alternatives considered**, **files touched**, and **how to change or revert it**.

**Global hard boundaries respected:**
- No MiniLM, E1, E2, Qwen, model training, or prompt tuning touched.
- No reserved benchmark datasets opened or modified.
- All prior releases (`publish/win-x64/`, `publish/phase-2-3/`, `publish/phase4f/`, `publish/phase5ab/`) left untouched.
- Zero changes to real user browser profiles, startup registry keys, or `%LOCALAPPDATA%\SurveyCorp`.

---

## D-01: YouTube Player Script Injection (`optional_host_permissions` + dynamic `chrome.scripting`)
- **Decision:** Add `"scripting"` permission and `"optional_host_permissions": ["https://*.youtube.com/*", "http://localhost/*", "http://127.0.0.1/*"]` to `browser-extension/manifest.json` (plus dynamic `chrome.scripting.registerContentScripts` in `background.js` when `enabled && mediaEventsEnabled` is checked).
- **Why:** Previously `youtube-player.js` existed on disk but was never registered or injected, so real Chrome/Edge received zero player events. Static `content_scripts` would run on every YouTube load even when opted out; `<all_urls>` is overly broad. Dynamic registration with `optional_host_permissions` gives real player-state accuracy (playing/paused/seeking/buffering/ended/replaced/ad/live/short/PiP) with strict least privilege and clean teardown when disabled.
- **Note for local HTML5 video testing:** `http://localhost/*` and `http://127.0.0.1/*` are listed strictly as *optional* permissions so local synthetic video tests work identically to real YouTube without weakening privacy.
- **Files:** `browser-extension/manifest.json`, `browser-extension/background.js`, `browser-extension/popup.js`, `browser-extension/youtube-player.js`.
- **How to revert/change:** Remove `"scripting"` / `"optional_host_permissions"` from `manifest.json` or adjust the origin patterns in `registerMediaScript()`.

## D-02: Bridge Sender-Browser Binding, `eventId` Dedup & Monotonic `seq` Validation
- **Decision:** In `TrackerCoordinator.HandleBridgeMessage`, enforce:
  1. Sender browser (`chrome` / `edge`) must match the active foreground app (e.g., reject an `edge` message when `Chrome` is foreground).
  2. Bounded LRU dedup set (`256` recent `eventId`s per session) — duplicate retries return `accepted=false, reason="duplicate_event_id"` without double-counting.
  3. Monotonic `seq` check per `sessionId` — strictly older `seq` frames return `accepted=false, reason="out_of_order_seq"`.
- **Why:** Prevents simultaneous Chrome/Edge cross-talk, reordered async messages, and duplicate retry inflation in pipeline/accounting counters.
- **Files:** `src/SurveyCorp.Desktop/Platform/TrackerCoordinator.cs`.
- **How to adjust:** Disable or loosen `CheckBrowserMatchesForeground()` if multi-monitor unfocused browser tracking is later desired.

## D-03: `NativeHost --version` / `--check` Mode & Updated Setup/Check Scripts
- **Decision:** Add `--version` and `--check` flags to `SurveyCorp.NativeHost.exe` (prints JSON protocol version `2` and pipe reachability without touching user data). Update `browser-extension/setup.ps1` to default `-HostExePath` to `publish\phase5-complete\native-host\SurveyCorp.NativeHost.exe`, and add `browser-extension/check.ps1` to verify registry keys, manifest JSON, host executable, and protocol version cleanly.
- **Why:** `setup.ps1` previously pointed at the old v1 one-way `publish\phase-2-3` host!
- **Files:** `src/SurveyCorp.NativeHost/Program.cs`, `browser-extension/setup.ps1`, `browser-extension/check.ps1`.
- **How to revert:** Pass `-HostExePath` explicitly to `setup.ps1`.

## D-04: Closing Trailing Open Observations on Every Boundary
- **Decision:** Add `SqliteActivityStore.CloseObservation(long obsId, DateTimeOffset endUtc)` and track `_openObservationId` / `_openObservationStartUtc` / `_openObservationSource` in `TrackerCoordinator`. Whenever foreground changes, a new observation arrives, pause/lock/sleep occurs, settings withdraw consent, or deletion runs, clamp and update the previous observation's `end_utc` to `min(boundaryUtc, startUtc + FreshnessLimit)`.
- **Why:** Previously every observation stayed at `startUtc + 120s` even if the user left the site/app after 5 seconds — which could mis-attribute time during same-app returns inside 120s.
- **Files:** `src/SurveyCorp.Core/Storage/SqliteActivityStore.cs`, `src/SurveyCorp.Desktop/Platform/TrackerCoordinator.cs`.
- **How to revert:** Remove `CloseCurrentOpenObservation(...)` calls in `TrackerCoordinator.cs`.

## D-05: 20-Minute Sustained Distraction Gate in `DecisionRouter`
- **Decision:** Add optional `double OffGoalMinutes = 0` to `DecisionInput` (default `0`). In `DecisionRouter.Decide`, require `input.OffGoalMinutes >= 20.0` before issuing `Remind` for `Entertainment`/`Distraction` (while keeping `FollowUp`, `Clarify`, `SuggestBreak`, and all cooldown/cap/quiet-hours gates intact). Keep existing unit tests passing cleanly by passing `OffGoalMinutes: 20` where the test specifically checks an active distraction nudge.
- **Why:** Previously `DecisionRouter.cs` line 149 fired `Remind` on the very first second of `Entertainment`/`Distraction`, violating the 20-minute rule documented in Phase 5AB and E2-D.
- **Files:** `src/SurveyCorp.Core/Decisions/DecisionRouter.cs`, `src/SurveyCorp.Desktop/Platform/TrackerCoordinator.cs`.
- **How to adjust:** Change `MinOffGoalMinutesForRemind = 20.0` constant in `DecisionRouter.cs`.

## D-06: Lazy Cached `WindowOcrService` Language-Pack Availability Probe
- **Decision:** Lazily probe `OcrEngine.TryCreateFromUserProfileLanguages()` once on first check (or background warm) and cache the real availability boolean rather than returning `OperatingSystem.IsWindows()` unconditionally.
- **Why:** Machines without a Windows OCR language pack previously displayed "Offline OCR available" even though recognition always returned empty.
- **Files:** `src/SurveyCorp.Desktop/Platform/WindowOcrService.cs`.
- **How to revert:** Revert `CheckOcrRecognizerInstalled()`.

## D-07: Timed Pause & Planned Break Controls Exposed in UI
- **Decision:** Expose `TrackerCoordinator.StartTimedPause(int minutes)` (checked on `OnMaintenanceTick` to auto-resume cleanly) plus `StartPlannedBreak` / `EndPlannedBreak` in `TodayWindow` and Tray menu.
- **Why:** `StartPlannedBreak`/`EndPlannedBreak` were already implemented in Phase 4F but completely unreachable from the UI.
- **Files:** `src/SurveyCorp.Desktop/Platform/TrackerCoordinator.cs`, `src/SurveyCorp.Desktop/Platform/TrayIconController.cs`, `src/SurveyCorp.Desktop/Views/TodayWindow.xaml`, `src/SurveyCorp.Desktop/Views/TodayWindow.xaml.cs`.

## D-08: `TodayWindow` Upgraded to 3-Column Layout + Date Nav + Range (`1D/7D/30D`) + Corrections
- **Decision:** Added `◀ / Today / ▶` date navigation, `1D / 7D / 30D` range buttons, a dedicated `Categories (Reconciled)` card, `Break 10m / End break`, and a `Correct…` / `Undo last correction` dialog wired to SQLite v3 `interval_corrections`.
- **Why:** All underlying accounting (`ObservationAccountingService`), partial corrections, undo, and `StartPlannedBreak` already existed in the backend but had zero UI surface.
- **Files:** `src/SurveyCorp.Desktop/Views/TodayWindow.xaml`, `src/SurveyCorp.Desktop/Views/TodayWindow.xaml.cs`.

## D-09: `TrackingHealthWindow` Today/Session Toggle & Redacted Export Copy/Save
- **Decision:** Implemented working `Today` vs `Session` scope switcher and added `Copy JSON` and `Save JSON…` buttons to the redacted export preview dialog.
- **Files:** `src/SurveyCorp.Desktop/Views/TrackingHealthWindow.xaml`, `src/SurveyCorp.Desktop/Views/TrackingHealthWindow.xaml.cs`.

## D-10: `InboxWindow` Ready / Scheduled / History Tabs & `SettingsWindow` Data Folder / Version Footer
- **Decision:** Split `InboxWindow` into `Ready` (`EligibleAfterUtc <= now`), `Scheduled` (`EligibleAfterUtc > now`), and `History` (resolved items). Added `Open data folder` and version footer (`Bridge Protocol v2 · Schema v3`) in `SettingsWindow`.
- **Files:** `src/SurveyCorp.Desktop/Views/InboxWindow.xaml(.cs)`, `src/SurveyCorp.Desktop/Views/SettingsWindow.xaml(.cs)`.

## D-11: Live Open-Interval Ticking (180s Freshness Window) + 1s Foreground Safety Sync
- **Decision:** In `DayReportBuilder.Build`, extend open (`!IsClosed`) intervals smoothly to `asOfUtc` when `0 <= (asOfUtc - recordedEnd) <= 180s` (without extra DB writes). Added a live `GetCurrentForegroundAppName()` sync check inside `TrackerCoordinator.OnMaintenanceTick` as a fallback if Windows skips a `SetWinEventHook` notification, and lowered `TodayWindow` visible tick to `1s`.
- **Why:** Human review caught that `SurveyCorp` stayed frozen at `10s` between 30-second checkpoints because `DayReportBuilder` clamped open intervals to `iv.EndUtc` instead of `asOfUtc`.
- **Files:** `src/SurveyCorp.Core/TimeAccounting/DayReportBuilder.cs`, `src/SurveyCorp.Desktop/Platform/TrackerCoordinator.cs`, `src/SurveyCorp.Desktop/Views/TodayWindow.xaml.cs`.

## D-12: Floating Taskbar-Docked `BreakTimerWidget` & Break Duration Picker
- **Decision:** Clicking **Break…** asks the user for duration (`5m`, `10m`, `15m`, `25m`, or custom minutes + optional label) and launches a sleek, always-on-top, draggable pill widget docked just above the Windows taskbar (`SystemParameters.WorkArea` bottom-right) with live `MM:SS` countdown, `+5m`, and `End`.
- **Why:** User requested never assuming a 10-minute break and having a compact break timer widget near the taskbar.
- **Files:** `src/SurveyCorp.Desktop/Views/BreakTimerWidget.xaml(.cs)`, `src/SurveyCorp.Desktop/Views/TodayWindow.xaml.cs`, `src/SurveyCorp.Desktop/App.xaml.cs`.

## D-13: macOS-Inspired Dark Design System + Dark `DataGrid` Headers + Personal Compass in `GoalsWindow`
- **Decision:** Replaced boxy wireframe styling with a cohesive SF-inspired dark palette (`#0F1116` base, `#181C25` cards, `CornerRadius="12"`, `#0A84FF` / `#30D158` / `#FFD60A` accents), rounded segmented range pills (`1D | 7D | 30D`), dark `DarkColumnHeader`/`DarkDataGridCell` styles (fixing the white-on-gray headers seen in the user's Tracking Health screenshot), and upgraded `GoalsWindow` with **Life Ambition**, **Why It Matters**, and **Distractions to Protect Against** stored locally in `AppSettings`.
- **Files:** `src/SurveyCorp.Desktop/App.xaml`, `src/SurveyCorp.Desktop/Views/TodayWindow.xaml(.cs)`, `src/SurveyCorp.Desktop/Views/TrackingHealthWindow.xaml`, `src/SurveyCorp.Desktop/Views/GoalsWindow.xaml(.cs)`, `src/SurveyCorp.Core/Models/AppSettings.cs`.

## D-14: Multi-Signal Idle Detection & No Destructive Backdating (Fixes `21s -> 19s` & False `20m` Idle)
- **Decision:**
  1. Track `_lastVerifiedActivityUtc` (updated on startup, resume, unlock, foreground app change, and approved browser/media activity) AND `_lastInputDwTime` (raw `LASTINPUTINFO.dwTime` from Windows).
  2. Never enter `IdleEstimate` unless **both** `GetLastInputInfo` elapsed time **and** `(nowUtc - _lastVerifiedActivityUtc)` are `>= IdleThresholdSeconds`, and no active media playback is running.
  3. Set `IdleStarted` timestamp to `max(nowUtc - idleDuration, _lastVerifiedActivityUtc)` — so `IdleEstimate` can **never** retroactively overwrite active work or make an app timer jump backwards (e.g., `21s -> 19s`).
- **Why:** Inspecting the user's real disposable `SurveyCorp_Trial/activity.db` proved that `idle-check` fired `0.12s` after foreground switches (`ChatGPT -> File Explorer -> idle`, `VS Code -> idle`, `SnippingTool -> idle`), creating `20m 02s` of false idle and overwriting active app durations!
- **Files:** `src/SurveyCorp.Desktop/Platform/ForegroundTracker.cs`, `src/SurveyCorp.Desktop/Platform/TrackerCoordinator.cs`.
