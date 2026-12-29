# Survey Corp — Phase 4F Handoff

## Published Release
- **Phase 4F Desktop EXE:** `C:\Projects\Survey Corp\publish\phase4f\run01\win-x64\SurveyCorp.exe` (self-contained `win-x64`, `.NET 11.0.1`)
- **Preserved earlier builds:**
  - Phase 1: `C:\Projects\Survey Corp\publish\win-x64\SurveyCorp.exe`
  - Phases 2–3: `C:\Projects\Survey Corp\publish\phase-2-3\win-x64\SurveyCorp.exe`
- **Full report & artifacts:** [results/phase4f/run01/REPORT.md](results/phase4f/run01/REPORT.md), [prediction_lock.json](results/phase4f/run01/prediction_lock.json), `results/phase4f/run02-diagnostic-exposed/`
- **Pre-change `B0` baseline Core preserved at:** `tools/phase4f/baseline-core/`

## Key Results
- **Build & tests:** `0` warnings/errors, **`21 / 21` tests passed** in `732 ms`.
- **60s Release EXE tray-only:** `75.93 MB` WS, **`20.68 MB` Private** (+3.07 MB vs Phase 2–3), **`0.0439%` avg CPU**, `0` model processes.
- **`longitudinal-en-v1` (EXPOSED DIAGNOSTIC `run02` after fixing `type`/`value` adapter bug in `Phase4F.Bridge`):**
  - `target_mismatch=0`, `muted_prompts=0` across all 4 variants.
  - `P1` policy: **`200/222`** (nondefault **`22/39`**, transitions **`10/20`**) vs `S0`/`B0` `183/222` (`0/39`, `0/20`).
  - `P0` action safety: **`161/222`**, **`5` wrong prompts** vs `P1` `153/222`, `23` wrong prompts.
- **Safer default:** Keep `ObservationAccountingService`, partial corrections, v3 migrations, and `P0` explicit controls ON; keep inferred `P1` proactive nudges behind a reversible flag until `recognize`/`small_step`/`follow_up` precision improves.

## Commands
```powershell
# Run tests
.\.tools\dotnet\dotnet.exe test .\tests\SurveyCorp.Core.Tests\SurveyCorp.Core.Tests.csproj -c Release

# Launch isolated Phase 4F Release EXE
$env:SURVEYCORP_DATA_DIR = "$env:TEMP\SurveyCorp_P4F_Trial"
.\publish\phase4f\run01\win-x64\SurveyCorp.exe
```

## Rollback
To roll back, stop `SurveyCorp.exe` and launch `publish\phase-2-3\win-x64\SurveyCorp.exe` or `publish\win-x64\SurveyCorp.exe` (both untouched). SQLite v3 adds only additive tables/columns and preserves all existing v1/v2 records.
