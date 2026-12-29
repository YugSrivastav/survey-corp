"""
E2-D Step 5: Fit matched regularized logistic regression D2 models per encoder
(E1, C42, C17, C73) strictly on planning/e2d-data/fit, select L2 and threshold
on calibration ONLY (wrong interruptions prioritized -> timely recall -> cost),
run shuffled-label control, compare D1 immediate reset vs bounded recovery hold
on calibration, and save locked D2 model artifacts + lock manifest.

NEVER reads Browser Hard v1, temporal-en-v1, or internal_eval_key.jsonl!
"""
import hashlib
import json
import math
import random
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path("tools/e2d").resolve()))
sys.path.insert(0, str(Path(".tools/mlbench").resolve()))

import numpy as np
from scipy.optimize import minimize
from components import D2_FEATURES, load_matched_encoder, run_e2d_variant, sigmoid
from core.encoder import FrozenTextEncoder
from head import obj, read

DATA_DIR = Path("planning/e2d-data")
OUT_DIR = Path("results/e2d/run01")
E2C_DIR = Path("results/e2c")


def sha256(p: Path) -> str:
    return hashlib.sha256(p.read_bytes()).hexdigest()


def label_step(key_row: dict, minute: float) -> int | None:
    """Return 1 if inside valid Remind window, 0 if inside must_stay_quiet, None if ambiguous/special."""
    for a, b in key_row.get("ambiguous_intervals", []):
        if a <= minute <= b:
            return None
    for w in key_row["windows"]:
        if w["event"] == "Remind" and w["start"] <= minute <= w["end"]:
            return 1
    for a, b in key_row.get("must_stay_quiet", []):
        if a <= minute <= b:
            return 0
    return None


def fit_l2_logreg(X: np.ndarray, y: np.ndarray, w_sample: np.ndarray, l2: float) -> tuple[np.ndarray, float]:
    n, d = X.shape
    def loss_and_grad(params):
        w, b = params[:d], params[d]
        z = np.clip(X @ w + b, -30.0, 30.0)
        p = 1.0 / (1.0 + np.exp(-z))
        # Weighted BCE + L2 on weights only
        eps = 1e-12
        bce = -np.sum(w_sample * (y * np.log(p + eps) + (1 - y) * np.log(1 - p + eps))) / np.sum(w_sample)
        reg = 0.5 * l2 * np.sum(w * w)
        diff = w_sample * (p - y) / np.sum(w_sample)
        gw = X.T @ diff + l2 * w
        gb = np.sum(diff)
        return float(bce + reg), np.append(gw, gb)

    res = minimize(loss_and_grad, np.zeros(d + 1), jac=True, method="L-BFGS-B")
    return res.x[:d], float(res.x[d])


def eval_cal_windows(rows: list[dict], cal_keys: dict[str, dict]) -> dict:
    hits = 0
    req = 0
    wrong = 0
    quiet_ok = 0
    quiet_tot = 0
    for sid, k in cal_keys.items():
        rem_wins = [dict(w) for w in k["windows"] if w["event"] == "Remind"]
        req += len(rem_wins)
        ev = [r for r in rows if r["id"] == sid and r["event"] == "Remind"]
        s_wrong = 0
        for r in ev:
            t = r["minute"]
            m = next((w for w in rem_wins if w["start"] <= t <= w["end"]), None)
            if m:
                rem_wins.remove(m)
                hits += 1
            else:
                s_wrong += 1
        wrong += s_wrong
        if not any(w["event"] == "Remind" for w in k["windows"]):
            quiet_tot += 1
            if s_wrong == 0:
                quiet_ok += 1
    return {"hits": hits, "req": req, "wrong": wrong, "quiet_ok": quiet_ok, "quiet_tot": quiet_tot}


def main() -> None:
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    config = obj(Path("tools/phase4d/config.json"))
    diag = obj(E2C_DIR / "diagnostics.json")
    lr = FrozenTextEncoder("lr")

    fit_blind = read(DATA_DIR / "fit_blind.jsonl")
    fit_keys = {k["id"]: k for k in read(DATA_DIR / "fit_key.jsonl")}
    cal_blind = read(DATA_DIR / "calibration_blind.jsonl")
    cal_keys = {k["id"]: k for k in read(DATA_DIR / "calibration_key.jsonl")}
    fit_ids = {s["Id"] for s in fit_blind}

    # Check D1 recovery hold (0 steps vs 1 step / 5m) on calibration ONLY using E1 + rule
    print("=== D1 Recovery Hold Selection on calibration split (E1 + rule + D3) ===")
    enc_e1 = load_matched_encoder("E1")
    rec_cmp = {}
    for rsteps in (0, 1):
        rows, _ = run_e2d_variant(f"cal_rec{rsteps}", cal_blind, config, diag["E1"]["cal"], lr, enc_e1, True, "rule", True, d1_recovery_steps=rsteps, d1_recovery_max_min=5.0)
        sc = eval_cal_windows(rows, cal_keys)
        rec_cmp[str(rsteps)] = sc
        print(f"  recovery_steps={rsteps}: {sc}")
    # Prefer minimal wrong, then max hits, then bounded hold (1) on tie
    chosen_rec_steps = min([1, 0], key=lambda rs: (rec_cmp[str(rs)]["wrong"], -rec_cmp[str(rs)]["hits"]))
    print(f"  -> Selected recovery_hold_limit_steps = {chosen_rec_steps}")

    models_summary = {}
    l2_grid = [0.01, 0.1, 1.0, 5.0]
    thr_grid = [0.35, 0.45, 0.55, 0.65, 0.75]

    for tag in ("E1", "C42", "C17", "C73"):
        t0 = time.perf_counter()
        enc = load_matched_encoder(tag)
        cal = diag[tag]["cal"]
        print(f"\n=== Fitting D2 logreg for {tag} ===")

        # Collect observable prefix features on fit split using D1 + frozen_head + D3 rollout
        # (never feeds policy action as label; labels come strictly from scripted fit_key.jsonl!)
        fit_rows, _ = run_e2d_variant(
            f"fit_feats_{tag}", fit_blind, config, cal, lr, enc,
            use_d1=True, d2_mode="frozen_head", use_d3=True,
            d1_recovery_steps=chosen_rec_steps, collect_features_for=fit_ids,
        )

        # Build training matrix, downweighting long repeated sessions (1/sqrt(len_session))
        sess_lens = {s["Id"]: len(s["Steps"]) for s in fit_blind}
        X_list, y_list, w_list = [], [], []
        for r in fit_rows:
            if "d2_features" not in r:
                continue
            y = label_step(fit_keys[r["id"]], r["minute"])
            if y is None:
                continue
            X_list.append(r["d2_features"])
            y_list.append(y)
            w_list.append(1.0 / math.sqrt(max(1, sess_lens[r["id"]])))

        X = np.array(X_list, dtype=np.float64)
        y = np.array(y_list, dtype=np.float64)
        ws = np.array(w_list, dtype=np.float64)
        n_pos = int(y.sum())
        n_neg = int(len(y) - n_pos)
        print(f"  fit rows={len(y)} (pos={n_pos}, neg={n_neg}, pos_rate={n_pos/len(y):.3f})")

        # Grid search (L2, threshold) on calibration split ONLY
        best = None
        grid_records = []
        for l2 in l2_grid:
            w, b = fit_l2_logreg(X, y, ws, l2)
            cand_model = {"features": D2_FEATURES, "weights": w.tolist(), "bias": b, "l2": l2, "threshold": 0.5}
            for thr in thr_grid:
                rows_c, st_c = run_e2d_variant(
                    f"cal_{tag}", cal_blind, config, cal, lr, enc,
                    use_d1=True, d2_mode="logreg", use_d3=True,
                    d2_model=cand_model, d1_recovery_steps=chosen_rec_steps, d2_threshold=thr,
                )
                sc = eval_cal_windows(rows_c, cal_keys)
                rec = {"l2": l2, "threshold": thr, **sc, "forwards": st_c["int8_stats"]["forward_calls"]}
                grid_records.append(rec)
                # Objective: minimize wrong interruptions, then maximize timely hits, then minimize forwards, then prefer higher L2
                key = (sc["wrong"], -sc["hits"], rec["forwards"], -l2, thr)
                if best is None or key < best[0]:
                    best = (key, cand_model, rec)

        _, best_model, best_rec = best
        best_model["threshold"] = best_rec["threshold"]
        best_model["encoder"] = tag
        best_model["fit_samples"] = len(y)
        best_model["fit_pos"] = n_pos
        best_model["fit_neg"] = n_neg
        best_model["recovery_hold_limit_steps"] = chosen_rec_steps
        best_model["calibration_metrics"] = best_rec
        best_model["fit_seconds"] = round(time.perf_counter() - t0, 3)

        # Shuffled-label control (sanity check: shuffled labels should not match true calibration performance)
        rng = random.Random(42)
        y_shuf = y.copy()
        rng.shuffle(y_shuf)
        w_sh, b_sh = fit_l2_logreg(X, y_shuf, ws, best_model["l2"])
        shuf_model = {"features": D2_FEATURES, "weights": w_sh.tolist(), "bias": b_sh, "threshold": best_model["threshold"]}
        rows_sh, _ = run_e2d_variant(
            f"cal_shuf_{tag}", cal_blind, config, cal, lr, enc,
            use_d1=True, d2_mode="logreg", use_d3=True,
            d2_model=shuf_model, d1_recovery_steps=chosen_rec_steps,
        )
        shuf_sc = eval_cal_windows(rows_sh, cal_keys)
        best_model["shuffled_label_control_cal"] = shuf_sc

        mp = OUT_DIR / f"d2_{tag}.json"
        mp.write_text(json.dumps(best_model, indent=2) + "\n", encoding="utf8")
        models_summary[tag] = {
            "path": str(mp),
            "sha256": sha256(mp),
            "l2": best_model["l2"],
            "threshold": best_model["threshold"],
            "cal": best_rec,
            "shuffled_control": shuf_sc,
            "fit_seconds": best_model["fit_seconds"],
        }
        print(f"  [LOCKED] {tag}: l2={best_model['l2']} thr={best_model['threshold']} cal={best_rec} shuf={shuf_sc} ({best_model['fit_seconds']}s)")

    summary = {
        "recovery_hold_comparison_cal": rec_cmp,
        "chosen_recovery_hold_limit_steps": chosen_rec_steps,
        "models": models_summary,
        "objective": "lexicographic: (min wrong, max hits, min forwards, max l2, min threshold) on calibration split only",
        "dataset_manifest_sha256": sha256(DATA_DIR / "manifest.json"),
    }
    sp = OUT_DIR / "d2_fit_summary.json"
    sp.write_text(json.dumps(summary, indent=2) + "\n", encoding="utf8")
    print(f"\n[OK] Wrote {sp}")


if __name__ == "__main__":
    main()
