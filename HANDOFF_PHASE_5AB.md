# HANDOFF — Phase 5A & 5B (`Survey Corp` Desktop Release)

**Published Release:**
- Desktop EXE: [SurveyCorp.exe](file:///C:/Projects/Survey%20Corp/publish/phase5ab/win-x64/SurveyCorp.exe) (self-contained `win-x64`, `.NET 11`)
- Native Host: [SurveyCorp.NativeHost.exe](file:///C:/Projects/Survey%20Corp/publish/phase5ab/native-host/SurveyCorp.NativeHost.exe) (Bridge Protocol v2, bidirectional ack)
- Browser Extension: [publish/phase5ab/browser-extension/](file:///C:/Projects/Survey%20Corp/publish/phase5ab/browser-extension) (`v0.2.0`, MV3)
- Full report & artifacts: [REPORT.md](file:///C:/Projects/Survey%20Corp/results/phase5ab/run01/REPORT.md), [e2e_and_bench.json](file:///C:/Projects/Survey%20Corp/results/phase5ab/run01/e2e_and_bench.json), [extension_v2_audit.json](file:///C:/Projects/Survey%20Corp/results/phase5ab/run01/extension_v2_audit.json), [release_manifest.json](file:///C:/Projects/Survey%20Corp/results/phase5ab/run01/release_manifest.json)

All prior releases (`publish/win-x64/`, `publish/phase-2-3/win-x64/`, `publish/phase4f/run01/win-x64/`), trained models, benchmark datasets, and reserved sets remain untouched.

## Key Commands

```powershell
# Run all unit & integration tests (28/28 pass)
.\.tools\dotnet\dotnet.exe test .\tests\SurveyCorp.Core.Tests\SurveyCorp.Core.Tests.csproj -c Release --no-restore

# Run extension v2 audit (14/14 pass)
node .\tools\phase5ab\test_extension_v2.mjs

# Run isolated real E2E transport test + 60s benchmark vs Phase 4F
python .\tools\phase5ab\verify_e2e_and_bench.py

# Launch Phase 5AB isolated trial (does NOT touch personal data)
$env:SURVEYCORP_DATA_DIR = "$env:TEMP\SurveyCorp_5AB_Trial"
.\publish\phase5ab\win-x64\SurveyCorp.exe
```

## 10-Minute Owner Walkthrough
1. Launch `publish\phase5ab\win-x64\SurveyCorp.exe` with a disposable `SURVEYCORP_DATA_DIR` (or your profile).
2. Click **Health** in Today (or right-click tray → **Tracking Health**).
3. Click **Verify now** to confirm passive live checks + isolated temp-DB synthetic pipeline test (`Pass`).
4. Click **Export JSON** to preview the redacted diagnostics snapshot and confirm zero raw titles/URLs appear.
5. (Optional) In Chrome/Edge → Extensions → Developer Mode → Load unpacked `publish\phase5ab\browser-extension\`, approve one site (e.g. `docs.python.org`), and verify **Native Bridge (Pipe v2)** and **Chrome/Edge Extension** turn **Active** in Health with real `accepted` counts.
6. Verify **YouTube player events** remains **Off** unless you explicitly enable it in Settings and the extension popup.

## Rollback
Close `SurveyCorp.exe` and launch `publish\phase4f\run01\win-x64\SurveyCorp.exe` (preserved untouched). No destructive schema changes were introduced.
