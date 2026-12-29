# Survey Corp — Phases 2 & 3 Progress & Handoff

Independent engineering log tracking all six checkpoints of `ANTIGRAVITY_PHASES_2_3.md`.
Phase 1 baseline build preserved untouched at `publish/win-x64/SurveyCorp.exe`.

## Checkpoint Status

| # | Checkpoint | Status | Verification |
|---|---|---|---|
| 1 | Baseline & data boundaries (v1 → v2 migrations, privacy opt-ins) | **Done** | 9/9 baseline tests + `Checkpoint1_V1ToV2Migration_PreservesDataAndIsIdempotent` passed |
| 2 | Phase 2 — Context understanding (titles/topics, MV3 extension + native host, real offline OCR) | **Done** | `Checkpoint2` test passed + real `Windows.Media.Ocr` recognized `'C# Async Await Tutorial'` + `SurveyCorp.NativeHost.exe` published |
| 3 | Phase 3A — Goals, memory & corrections (sub-interval scope, undo, forget) | **Done** | `Checkpoint3A` test passed (single-span correction, preference, undo, Phase 1 elapsed invariant, generation-epoch deletion guard) |
| 4 | Phase 3B — Decisions, follow-ups & adaptive reminders (inbox, cooldowns, backoff) | **Done** | `Checkpoint3B` test passed (delayed follow-up, coding deferral, clarify ambiguity, backoff, restart deduplication) |
| 5 | Phase 3C — Resource-aware reflection (AC/idle/RAM/CPU gated worker, 7-day learning vs building) | **Done** | `Checkpoint3C` test passed (21h vs 90m grounded finding, sparse suppression, AC-unplug cancel + resume) |
| 6 | Phase 3D — Evaluation & delivery (synthetic benchmark, held-out set, Release perf, publish `publish/phase-2-3/win-x64`) | **Done** | `15/15` tests passed, core `8/8` + held-out `4/4` benchmark (0 false reminders, 0 missed distractions, 0 unnecessary questions), published cleanly |

## Published Artifacts
- **Phase 1 baseline (preserved):** `C:\Projects\Survey Corp\publish\win-x64\SurveyCorp.exe`
- **Phases 2 & 3 Desktop:** `C:\Projects\Survey Corp\publish\phase-2-3\win-x64\SurveyCorp.exe`
- **Phases 2 & 3 Native Messaging Host:** `C:\Projects\Survey Corp\publish\phase-2-3\win-x64\SurveyCorp.NativeHost.exe`
- **Manifest V3 Extension:** `C:\Projects\Survey Corp\browser-extension\` (Chrome & Edge)

## Performance Comparison (AMD Ryzen 7 6800HS, 16 logical cores, 15.3 GB RAM)

| Build & Mode | Duration | Working Set | Private Memory | Peak WS | Avg CPU |
|---|---:|---:|---:|---:|---:|
| Phase 1 — Tray only | 15s | `68.89 MB` | `16.58 MB` | — | `0.0065%` |
| **Phase 2–3 — Tray only** | 30s | `71.87 MB` | **`17.61 MB`** (+1.03 MB) | `71.88 MB` | **`0.0065%`** |
| **Phase 2–3 — Dashboard open** | 15s | `164.54 MB` | `94.10 MB` | `170.14 MB` | `0.8198%` |

## Honest Verification Gaps / Owner Manual Checks
- **Benchmark duration:** Automated Release sampling ran 30s tray-only and 15s dashboard-open on an isolated profile (full 5-minute soak per mode including live active OCR bursts and live browser extension overhead remain recommended owner checks).
- **Browser extension installation:** Never installed silently during development. Owner loads `browser-extension/` unpacked in Chrome/Edge, copies the extension ID, runs `.\browser-extension\setup.ps1 -ExtensionId <ID>`, and enables the opt-in inside **Settings**.
- **OCR backend packaging note:** `WindowOcrService` invokes the built-in offline `Windows.Media.Ocr.OcrEngine` via an in-memory PowerShell WinRT call (stdin PNG bytes, zero disk files, zero MSIX package identity required). This keeps the standalone EXE clean with zero native OCR binaries, though frequent OCR bursts pay PowerShell startup latency (~200–400 ms); rate-limiting and 8×8 perceptual hash frame-diffing mitigate this.
- **No model downloads / AI inference:** All decisions use deterministic rules, local statistics, and short templates behind the replaceable `IDecisionClassifier` boundary.
