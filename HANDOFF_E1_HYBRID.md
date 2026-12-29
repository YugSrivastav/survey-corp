# HANDOFF — E1.1–E1.3 Calibrated Selective Hybrid (`run01`)

**Date:** 2026-12-29  
**Workspace:** `C:\Projects\Survey Corp`  
**Isolated code:** [tools/e1_hybrid/](file:///C:/Projects/Survey%20Corp/tools/e1_hybrid)  
**Isolated results:** [results/e1_hybrid/run01/](file:///C:/Projects/Survey%20Corp/results/e1_hybrid/run01)

This handoff completes the isolated E1.1–E1.3 study specified in [ANTIGRAVITY_E1_1_TO_E1_3.md](file:///C:/Projects/Survey%20Corp/ANTIGRAVITY_E1_1_TO_E1_3.md). No production desktop code, Phase 4F defaults, SQLite schemas, published EXEs, frozen models, datasets, independent reviews, or prior results were modified. E2 (MiniLM fine-tuning) has **not** been started.

---

## 1. Locked Input Integrity

- **`results/e1/lock.json`:** `15/15` entries verified, `0` mismatches.
- **`results/e1/lock.json` SHA-256:** `481fd9d5579680cf104c10b2b965ca6af5022abf9ddb74171c78f3a092313dfe`
- **`results/e1/e1.json` SHA-256:** `42cee14b7f25262b99761928d87f8ec43e354deedab8cac4128b059c76729541`
- **Reserved / untouched datasets:** Browser Transfer v1, `longitudinal-en-v1` (sealed), `english-v1/test_candidate.jsonl`, and `.tools/models/Qwen3.5-0.8B-Q4_K_M.gguf`.

## 2. Exact Reproduction Commands

```powershell
# Step 1: Control reproduction (E1-H4 493/493, E1 188/240), missed-window audit, and E1.1 Platt calibration
python "C:\Projects\Survey Corp\tools\e1_hybrid\reproduce_and_calibrate.py"

# Step 2: 11-variant ablation matrix, paired 48-group bootstrap, temporal-en-v1 regression, and 4-round fresh-process cost benchmark
python "C:\Projects\Survey Corp\tools\e1_hybrid\run_e1_hybrid.py"
```

Python environment: Python `3.14.7` with local packages in `.tools/mlbench/`.

## 3. Machine-Readable Outputs Inventory

| Artifact | Size | SHA-256 |
|---|---:|---|
| [calibration_artifact.json](file:///C:/Projects/Survey%20Corp/results/e1_hybrid/run01/calibration_artifact.json) | 3,192 B | `db2983105b29bdb24f9b59ed8a285aa9e0153477769edb6b86012928f1713f66` |
| [ablation_summary.json](file:///C:/Projects/Survey%20Corp/results/e1_hybrid/run01/ablation_summary.json) | 26,069 B | `74d9b7208170d739bc6384c6fbe807b2794e19b807e1bfe083217d2b195b37cb` |
| [cost_runs.json](file:///C:/Projects/Survey%20Corp/results/e1_hybrid/run01/cost_runs.json) | 4,934 B | `aaeeccdd9df30862eaae025fe238e1826b1aabef31093135b6c597b8fa940b89` |
| [protocol.json](file:///C:/Projects/Survey%20Corp/results/e1_hybrid/run01/protocol.json) | 875 B | `13173246606ab1c525270b69784d51aa70e2f164d79753788b0fd56bc703c26c` |
| [missed_e1_h4_audit.json](file:///C:/Projects/Survey%20Corp/results/e1_hybrid/run01/missed_e1_h4_audit.json) | 4,482 B | `448b70fa9004eeabec3868a3f1878a4b31a573b66961767389544a8c3064dd37` |
| [REPORT.md](file:///C:/Projects/Survey%20Corp/results/e1_hybrid/run01/REPORT.md) | 3,250 B | `82dfe3226b018ff3a8198cbf959aa4222f8ac3ca03e270f8fd9e80dcb2703381` |

Per-variant prediction logs (`C.jsonl`, `C+R.jsonl`, `C+T.jsonl`, `C+R+T.jsonl`, `C+R+T+A.jsonl`, `Full-NoCal.jsonl`, `Full-AlwaysINT8.jsonl`, `Full-CosineOnly.jsonl`) are saved alongside the summary files in [results/e1_hybrid/run01/](file:///C:/Projects/Survey%20Corp/results/e1_hybrid/run01).

## 4. Candidate Configuration (`C+R+T` Recommended over `C+R+T+A`)

- **Base model:** Frozen `model_quint8_avx2.onnx` + frozen `results/e1/e1.json` (unchanged).
- **E1.1 Calibration (`C`):** Family-grouped 5-fold CV Platt sigmoid fit strictly on `planning/phase4/minilm-en-v1/calibration.jsonl` (15 families):
  - `a = 1.4457`, `b = 0.8450`, `OOF Brier = 0.1258`, `OOF LogLoss = 0.3942`
  - Abstention band: `t_unrelated = 0.25`, `t_relevant = 0.35`, fallback policy = `uncertain` (`strict_target_qualified = true`)
  - Locked `development.jsonl` (`n=120` binary + `30` ambiguous):
    - Coverage: `94.2%` (`7/120` abstained)
    - `false_unrelated`: `10.0%` (`6/60`), down from `26.7%` (`16/60`) in uncalibrated E1
    - `unrelated_recall`: `50.0%`, `relevant_recall`: `90.0%`, `selective_accuracy`: `74.3%`
    - `ambiguous_called_unrelated`: `4/30`, down from `12/30` in uncalibrated E1
- **E1.2 Routing (`R`):** Breaks the circular LR-blocks-MiniLM deadlock so non-trivial browser contexts can reach calibrated MiniLM inference.
- **E1.2 Cache TTL (`T`):** Monotonic cache TTL removes 6 redundant routed steps (`399 → 393`, forwards `440 → 433`) with identical quality.
- **Rejected — Independent `Remind` Proposal (`A`):** Adds `0` total hits and `+7` wrong interventions (`95% CI [+3, +12]`), breaks `Clarify` (`4/4 → 2/4`), and introduces `4` unrelated false alarms. Do **not** carry `A` forward.

## 5. Comparison vs. Controls (Browser Hard v1 — 60 sessions, 493 steps, 477 eligible)

| Variant | Hits /34 | Drift /24 | Wrong (early/late/dup/unrel) | Quiet /26 | Clean /60 | Pairs /12 | FU /5 | Clar /4 | Brk /1 | Routed /477 | Forwards |
|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `E0-H4` | 11/34 | 1/24 | 0 (0/0/0/0) | 26/26 | 37/60 | 1/12 | 5/5 | 4/4 | 1/1 | 77/477 | 107 |
| `E1-H4` (baseline) | 16/34 | 6/24 | 0 (0/0/0/0) | 26/26 | 42/60 | 4/12 | 5/5 | 4/4 | 1/1 | 92/477 | 122 |
| `E1-I4` | 24/34 | 15/24 | 14 (5/3/0/6) | 23/26 | 47/60 | 8/12 | 5/5 | 4/4 | 0/1 | 477/477 | 509 |
| `C` | 11/34 | 1/24 | 0 (0/0/0/0) | 26/26 | 37/60 | 1/12 | 5/5 | 4/4 | 1/1 | 9/477 | 14 |
| `C+R` | 21/34 | 11/24 | 2 (2/0/0/0) | 26/26 | 47/60 | 8/12 | 5/5 | 4/4 | 1/1 | 399/477 | 440 |
| `C+T` | 11/34 | 1/24 | 0 (0/0/0/0) | 26/26 | 37/60 | 1/12 | 5/5 | 4/4 | 1/1 | 9/477 | 14 |
| **`C+R+T` (best)** | **21/34** | **11/24** | **2 (2/0/0/0)** | **26/26** | **47/60** | **8/12** | **5/5** | **4/4** | **1/1** | **393/477** | **433** |
| `C+R+T+A` | 21/34 | 13/24 | 9 (4/1/0/4) | 24/26 | 45/60 | 7/12 | 5/5 | 2/4 | 1/1 | 393/477 | 433 |
| `Full-NoCal` | 22/34 | 17/24 | 22 (7/0/0/15) | 17/26 | 39/60 | 4/12 | 5/5 | 0/4 | 0/1 | 404/477 | 443 |
| `Full-AlwaysINT8` | 20/34 | 12/24 | 11 (6/1/0/4) | 24/26 | 44/60 | 6/12 | 5/5 | 2/4 | 1/1 | 471/477 | 504 |
| `Full-CosineOnly` | 24/34 | 18/24 | 12 (4/1/0/7) | 23/26 | 47/60 | 8/12 | 5/5 | 0/4 | 1/1 | 401/477 | 440 |

**Paired 48-group bootstrap (4,000 resamples, seed=42):**
- `E1-H4 → C+R+T`: `hits +5 [+0, +10]`, `wrong +2 [+0, +5]` (`2` early, `0` unrelated, `26/26` quiet preserved)
- `E1-H4 → C+R+T+A`: `hits +5 [-2, +12]`, `wrong +9 [+4, +15]`
- `C+R+T → C+R+T+A`: `hits +0 [-6, +6]`, `wrong +7 [+3, +12]`

**`temporal-en-v1` regression (40 sessions, 313 checkpoints):**
- `E1-H4`: `277/313` (`false_int=1`, `routed=48`, `fwd=70`)
- `C+R+T+A`: `276/313` (`false_int=1`, `routed=127`, `fwd=164`)

## 6. Resource Cost (4-Round Interleaved Fresh-Process Medians)

| Variant | Init ms | Wall s | CPU s | p50 ms | p95 ms | Worst ms | Private MiB | Peak MiB | Routed | Forwards | Cache Hits |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `E1-H4` | 537 | 0.605 | 0.805 | 0.102 | 8.30 | 12.07 | 79.2 | 105.4 | 92 | 122 | 62 |
| `C+T` | 514 | 0.101 | 0.133 | 0.069 | 0.13 | 11.62 | 79.5 | 105.7 | 9 | 14 | 4 |
| `C+R+T+A` | 511 | 2.095 | 2.719 | 4.631 | 9.07 | 13.53 | 80.0 | 105.6 | 393 | 433 | 353 |
| `Full-AlwaysINT8` | 609 | 2.424 | 3.008 | 4.731 | 8.90 | 16.99 | 80.2 | 105.5 | 471 | 504 | 438 |

Note: `C+R+T` shares identical routing/cache counts (`393` routed, `433` forwards) with `C+R+T+A`, so its runtime and memory footprint match `C+R+T+A` (~80 MiB private, ~106 MiB peak, ~4.6 ms p50, ~9.1 ms p95). The ~3.5× CPU increase vs. `E1-H4` (`0.805s → 2.719s` across 493 steps) is the direct cost of breaking the circular deadlock (`92 → 393` routed steps); memory is effectively flat (`+0.8 MiB` private).

## 7. Remaining Failure Breakdown

1. **Routing deadlock (`E1-H4` baseline only — resolved by `R`):** `11/18` missed `E1-H4` Remind windows never reached MiniLM at all (`no_route_in_window`). `C` alone dropped to `9/477` routed steps.
2. **Proposal policy (`E1-H4` and `C+R+T`):** `7/18` missed `E1-H4` Remind windows already had `semantic == 'unrelated'` and were suppressed by the frozen `action` head emitting `Silence`. In `C+R+T`, `13/34` required windows are still missed despite `393/477` routed steps, and replacing the `action` head with the naive rule `A` caused `wrong +7` (`4` unrelated false alarms).
3. **Evidence timing:** The only `2` wrong interventions in `C+R+T` are `early=2` (`late=0`, `duplicate=0`, `unrelated=0`). `C+R+T` keeps `26/26` quiet sessions intact.
4. **Calibration (`C`):** Essential for safety — removing it (`Full-NoCal`) explodes `wrong` from `9 → 22` (`unrelated=15`), drops `quiet` to `17/26`, and collapses `Clarify` (`0/4`).
5. **Representation ceiling (frozen MiniLM INT8):** On locked `minilm-en-v1/development.jsonl`, after Platt calibration, `unrelated_recall` is `50.0%` at `10.0%` `false_unrelated` (`selective_accuracy = 74.3%`). That trade-off shows real overlap between subtle off-task browsing and task-relevant browsing in the frozen MiniLM embedding space — calibration can shift the operating point, **not** separate the overlapping representations.

## 8. Readiness Recommendation for E2 (MiniLM Fine-Tuning)

**Recommendation: Proceed to E2 carrying `C+R+T` (NOT `C+R+T+A`) forward as the primary hybrid comparator alongside retained `E1-H4` baseline.**

- **Why not stop here:** With frozen MiniLM embeddings, we have now exhausted deterministic routing (`R`), caching (`T`), Platt calibration (`C`), and a naive independent proposal rule (`A`). `C+R+T` cleanly improves Browser Hard v1 (`hits 16/34 → 21/34`, `drift 6/24 → 11/24`, `pairs 4/12 → 8/12`, `clean 42/60 → 47/60`, `quiet 26/26`, `wrong=2 early / 0 unrelated`). Pushing harder with heuristics (`A` or `Full-CosineOnly`) immediately trades precision for noise.
- **What specifically warrants E2:**
  1. Overlapping `relevant` vs. `unrelated` semantic representations on `minilm-en-v1/development.jsonl` (`50.0%` unrelated recall at `10.0%` false unrelated rate after Platt calibration).
  2. Discriminating subtle off-task drift from legitimate adjacent browsing without relying on brittle timing/threshold rules (the `13` remaining missed windows + `2` early reminders in `C+R+T`).
- **Keep both comparators for E2:**
  - `E1-H4` (strict zero-wrong-intervention, low-CPU baseline)
  - `C+R+T` (calibrated selective-routing hybrid — the true apples-to-apples baseline for any fine-tuned MiniLM encoder).
- **Do not promote `C+R+T+A`** into E2 or production.
- **Do not touch Browser Transfer v1** until E2 candidate weights and calibration are locked.
