# HANDOFF — Phase E2-D (`run01`)

**Date:** 2026-12-29  
**Isolated code:** [tools/e2d/](file:///C:/Projects/Survey%20Corp/tools/e2d)  
**Isolated dataset:** [planning/e2d-data/](file:///C:/Projects/Survey%20Corp/planning/e2d-data) (`144` families, `288` sessions, zero leakage)  
**Isolated results:** [results/e2d/run01/](file:///C:/Projects/Survey%20Corp/results/e2d/run01)  
**Primary report:** [REPORT.md](file:///C:/Projects/Survey%20Corp/results/e2d/run01/REPORT.md)

No production desktop code, published EXEs, existing models, frozen datasets, or prior benchmark results were modified. Reserved datasets (`browser-transfer-v1`, `longitudinal-en-v1`, `english-v1/test_candidate.jsonl`, Qwen) remain untouched.

## Reproduction Commands (from repository root)

```powershell
python tools/e2d/verify_controls.py
python tools/e2d/build_dataset.py
python tools/e2d/test_invariants.py
python tools/e2d/fit_d2.py
python tools/e2d/run_experiment.py
python tools/e2d/benchmark_cost.py
```

## Key Outputs

- [controls_verified.json](file:///C:/Projects/Survey%20Corp/results/e2d/run01/controls_verified.json) — `15/15` E1 lock, `47/47` E2 pilot manifest, `56/56` E2-C manifest, `493/493` exact checkpoint matches for `E1`/`C42` `H4` & `CRT`.
- [invariant_tests.json](file:///C:/Projects/Survey%20Corp/results/e2d/run01/invariant_tests.json) — `11/11` safety/invariant/prefix-invariance tests PASS.
- [d2_fit_summary.json](file:///C:/Projects/Survey%20Corp/results/e2d/run01/d2_fit_summary.json) + `d2_{E1,C42,C17,C73}.json` — locked D2 logistic models (`l2=0.01`, `thr=0.75`, shuffled control `0/27`).
- [prediction_hashes.json](file:///C:/Projects/Survey%20Corp/results/e2d/run01/prediction_hashes.json) — `56` prediction file SHA-256 hashes locked prior to opening answer keys.
- [comparison.csv](file:///C:/Projects/Survey%20Corp/results/e2d/run01/comparison.csv) & [experiment_summary.json](file:///C:/Projects/Survey%20Corp/results/e2d/run01/experiment_summary.json) — full 28-variant comparison + 10,000-draw paired cluster bootstraps.
- [window_audit.json](file:///C:/Projects/Survey%20Corp/results/e2d/run01/window_audit.json) — per-window audit including `WEB104/120/140/153`, `WEB117`, `WEB107/154`, `WEB121`.
- [cost_benchmark.json](file:///C:/Projects/Survey%20Corp/results/e2d/run01/cost_benchmark.json) — 4-round interleaved fresh-process medians, 3-loop cache growth (`9` entries flat), 60s idle checks (`0.0%` CPU, `-0.11 MiB`).

## Headline Recommendation

**Retain `E1-CRT` as the primary baseline.** Do not promote `E2-C` (`C42/C17/C73` produced `0` in-window semantic changes on Browser Hard and identically regressed under `Full`: `20/34, 5 wrong` vs `E1-Full` `21/34, 3 wrong`) or `D1+Rule+D3` (`+6` wrong cues, broke `Clarify` `4/4 → 2/4`). Keep `E1-Full` (`21/34` BH, `8/30` IE `0` wrong, **`282/313` `0` FI** on `temporal-en-v1`, `p95=5.58 ms`, `0.0%` idle CPU) as a research candidate for the next iteration targeting balanced D2 calibration, stronger D3 forward suppression (`≥25%` reduction), and goal-intent modeling for matching-title counterexamples (`0/12`).
