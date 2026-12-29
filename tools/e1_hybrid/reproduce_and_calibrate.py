"""
E1.1: Reproduce E1-H4 & binary controls, audit the 18 missed E1-H4 diversion windows,
fit monotonic sigmoid calibration & 4-state abstention thresholds using family-grouped CV
on planning/phase4/minilm-en-v1/calibration.jsonl ONLY, and evaluate on locked development.jsonl.

Strictly NEVER modifies frozen MiniLM encoder, E1 head, existing datasets, or results/e1/.
"""
import hashlib
import json
import math
import os
import sys
from collections import Counter, defaultdict
from pathlib import Path

for v in ("OPENBLAS_NUM_THREADS", "OMP_NUM_THREADS", "MKL_NUM_THREADS", "RAYON_NUM_THREADS"):
    os.environ[v] = "1"

sys.path.insert(0, str(Path("tools/e1").resolve()))
sys.path.insert(0, str(Path("tools/phase4d").resolve()))
sys.path.insert(0, str(Path(".tools/mlbench").resolve()))

from head import Candidate, baseline, logit, obj, read
from core.encoder import FrozenTextEncoder
from core.runner import run_variant
from score_isolated import score_predictions

RUN_DIR = Path("results/e1_hybrid/run01")
RUN_DIR.mkdir(parents=True, exist_ok=True)
V1_DIR = Path("planning/phase4/minilm-en-v1")
BH_DIR = Path("planning/phase4/browser-hard-v1")


def sha256_file(p: Path) -> str:
    return hashlib.sha256(p.read_bytes()).hexdigest()


def sigmoid(z: float) -> float:
    if z >= 0:
        e = math.exp(-z)
        return 1.0 / (1.0 + e)
    e = math.exp(z)
    return e / (1.0 + e)


def fit_platt(scores: list[float], labels: list[int], reg: float = 0.5) -> tuple[float, float]:
    """Fits monotonic sigmoid P(relevant | s) = sigmoid(a*s + b) with a > 0 via L2-regularized NLL."""
    import numpy as np
    from scipy.optimize import minimize

    s = np.asarray(scores, dtype=np.float64)
    y = np.asarray(labels, dtype=np.float64)

    def nll(params):
        log_a, b = params
        a = np.exp(log_a)
        z = np.clip(a * s + b, -30.0, 30.0)
        p = 1.0 / (1.0 + np.exp(-z))
        eps = 1e-12
        loss = -np.mean(y * np.log(p + eps) + (1.0 - y) * np.log(1.0 - p + eps))
        return float(loss + reg * ((log_a) ** 2 + 0.1 * b ** 2) / max(1, len(y)))

    res = minimize(nll, x0=[0.0, 0.0], method="BFGS")
    a = float(math.exp(res.x[0]))
    b = float(res.x[1])
    return a, b


def brier_and_logloss(probs: list[float], labels: list[int]) -> tuple[float, float]:
    eps = 1e-12
    n = max(1, len(labels))
    brier = sum((p - y) ** 2 for p, y in zip(probs, labels)) / n
    ll = -sum(y * math.log(max(eps, p)) + (1 - y) * math.log(max(eps, 1 - p)) for p, y in zip(probs, labels)) / n
    return brier, ll


def reliability_bins(probs: list[float], labels: list[int], n_bins: int = 5) -> list[dict]:
    bins = []
    for i in range(n_bins):
        lo, hi = i / n_bins, (i + 1) / n_bins
        idx = [j for j, p in enumerate(probs) if (lo <= p < hi) or (i == n_bins - 1 and p == 1.0)]
        if not idx:
            bins.append({"bin": f"[{lo:.1f},{hi:.1f}]", "count": 0, "avg_prob": None, "empirical_rate": None})
        else:
            bins.append({
                "bin": f"[{lo:.1f},{hi:.1f}]",
                "count": len(idx),
                "avg_prob": round(sum(probs[j] for j in idx) / len(idx), 4),
                "empirical_rate": round(sum(labels[j] for j in idx) / len(idx), 4),
            })
    return bins


def eval_4state(rows: list[dict], preds: list[str]) -> dict:
    """Evaluates 4-state predictions against relevant/unrelated/uncertain labels."""
    binary_idx = [i for i, r in enumerate(rows) if r["label"] in ("relevant", "unrelated")]
    amb_idx = [i for i, r in enumerate(rows) if r["label"] == "uncertain"]

    n_bin = len(binary_idx)
    decided = [i for i in binary_idx if preds[i] in ("relevant", "unrelated")]
    abstained = n_bin - len(decided)
    correct = sum(1 for i in decided if preds[i] == rows[i]["label"])
    false_unrel = sum(1 for i in binary_idx if rows[i]["label"] == "relevant" and preds[i] == "unrelated")
    false_rel = sum(1 for i in binary_idx if rows[i]["label"] == "unrelated" and preds[i] == "relevant")
    true_unrel = sum(1 for i in binary_idx if rows[i]["label"] == "unrelated")
    true_rel = sum(1 for i in binary_idx if rows[i]["label"] == "relevant")
    unrel_tp = sum(1 for i in binary_idx if rows[i]["label"] == "unrelated" and preds[i] == "unrelated")
    rel_tp = sum(1 for i in binary_idx if rows[i]["label"] == "relevant" and preds[i] == "relevant")
    amb_unrel = sum(1 for i in amb_idx if preds[i] == "unrelated")
    amb_abst = sum(1 for i in amb_idx if preds[i] == "uncertain")

    # Macro-F1 treating abstentions as false negatives for their true class
    f1s = []
    for cls, tp_c, total_c in [("relevant", rel_tp, true_rel), ("unrelated", unrel_tp, true_unrel)]:
        pred_c = sum(1 for i in binary_idx if preds[i] == cls)
        f1 = (2.0 * tp_c) / max(1.0, total_c + pred_c)
        f1s.append(f1)

    cov = len(decided) / max(1, n_bin)
    sel_acc = correct / max(1, len(decided))
    return {
        "n_binary": n_bin,
        "coverage": round(cov, 4),
        "abstained": abstained,
        "correct": correct,
        "full_rate": round(correct / max(1, n_bin), 4),
        "selective_accuracy": round(sel_acc, 4),
        "selective_risk": round(1.0 - sel_acc, 4),
        "false_unrelated": false_unrel,
        "false_unrelated_rate": round(false_unrel / max(1, true_rel), 4),
        "false_relevant": false_rel,
        "unrelated_recall": round(unrel_tp / max(1, true_unrel), 4),
        "relevant_recall": round(rel_tp / max(1, true_rel), 4),
        "macro_f1_abst_as_miss": round(sum(f1s) / 2.0, 4),
        "ambiguous_n": len(amb_idx),
        "ambiguous_abstained": amb_abst,
        "ambiguous_called_unrelated": amb_unrel,
    }


def apply_band(probs: list[float], t_lo: float, t_hi: float) -> list[str]:
    out = []
    for p in probs:
        if p <= t_lo:
            out.append("unrelated")
        elif p >= t_hi:
            out.append("relevant")
        else:
            out.append("uncertain")
    return out


def main() -> None:
    print("=== 1. Reproduce E1-H4 control row-by-row on Browser Hard v1 ===")
    config = obj(Path("tools/phase4d/config.json"))
    bh_blind = read(BH_DIR / "blind.jsonl")
    bh_keys = {k["id"]: k for k in read(BH_DIR / "key.jsonl")}
    saved_e1_h4 = read(Path("results/e1/E1-H4.jsonl"))

    lr_enc = FrozenTextEncoder("lr")
    e1_enc = Candidate(enable_cache=True)
    e1_h4_preds, e1_h4_stats = run_variant("H4", bh_blind, config, lr_enc, e1_enc)
    for r in e1_h4_preds:
        r.pop("latency_ms", None)

    mismatches = 0
    for a, b in zip(e1_h4_preds, saved_e1_h4):
        if a != b:
            mismatches += 1
    assert mismatches == 0, f"E1-H4 reproduction mismatch count={mismatches}"
    e1_h4_sum, e1_h4_ledger = score_predictions(e1_h4_preds, bh_blind, bh_keys)
    print(f"  E1-H4 exact match: 493/493 (0 mismatches) | hits={e1_h4_sum['hits']}/34 drift={e1_h4_sum['Remind']}/24 wrong={e1_h4_sum['wrong']} clean={e1_h4_sum['clean']}/60 pairs={e1_h4_sum['pairs']}/12 mini={e1_h4_sum['mini']}/477 fwd={e1_h4_stats['int8_stats']['forward_calls']}")

    # Audit all 18 missed E1-H4 reminder windows
    missed_audit = []
    pred_by_id = defaultdict(list)
    for r in e1_h4_preds:
        pred_by_id[r["id"]].append(r)

    for s in bh_blind:
        sid = s["Id"]
        for w in bh_keys[sid]["windows"]:
            if w["event"] != "Remind":
                continue
            win_rows = [r for r in pred_by_id[sid] if w["start"] <= r["minute"] <= w["end"]]
            hit = any(r["event"] == "Remind" for r in win_rows)
            if hit:
                continue
            routed_in_win = sum(1 for r in win_rows if r["mini"])
            max_off = max((r["off_goal_min"] for r in win_rows), default=0.0)
            had_unrel = any(r["semantic"] == "unrelated" for r in win_rows)
            had_raw_remind = any(r["raw"] == "Remind" for r in win_rows)
            cause = "no_route_in_window" if routed_in_win == 0 else (
                "semantic_false_aligned" if not had_unrel else (
                    "missing_action_remind" if not had_raw_remind else "delivery_or_timer_gate"
                )
            )
            missed_audit.append({
                "id": sid, "window": [w["start"], w["end"]],
                "routed_in_window": routed_in_win,
                "max_off_goal_min": max_off,
                "had_unrelated_in_window": had_unrel,
                "had_raw_remind": had_raw_remind,
                "primary_cause": cause,
            })
    cause_counts = Counter(m["primary_cause"] for m in missed_audit)
    print(f"  Missed E1-H4 Remind windows ({len(missed_audit)}): {dict(cause_counts)}")
    (RUN_DIR / "missed_e1_h4_audit.json").write_text(json.dumps(missed_audit, indent=2), encoding="utf8")

    print("=== 2. Score frozen E1 on calibration.jsonl & development.jsonl separately ===")
    cal_rows = read(V1_DIR / "calibration.jsonl")
    dev_rows = read(V1_DIR / "development.jsonl")

    def score_split(rows):
        out = []
        for r in rows:
            e1_enc.clear_cache()
            f, sim = e1_enc.encode_pair_uncached_exact(r["goal"], r["topic"])
            y = logit(e1_enc.head, r, f)
            out.append({
                "id": r.get("id", ""),
                "family": r["family"],
                "label": r["relation"],
                "logit": y,
                "cosine": sim,
                "pred_bin": "relevant" if y >= 0 else "unrelated",
            })
        return out

    cal_scored = score_split(cal_rows)
    dev_scored = score_split(dev_rows)

    def check_bin(scored, name):
        b = [r for r in scored if r["label"] in ("relevant", "unrelated")]
        amb = [r for r in scored if r["label"] == "uncertain"]
        corr = sum(1 for r in b if r["pred_bin"] == r["label"])
        fu = sum(1 for r in b if r["label"] == "relevant" and r["pred_bin"] == "unrelated")
        fa = sum(1 for r in b if r["label"] == "unrelated" and r["pred_bin"] == "relevant")
        au = sum(1 for r in amb if r["pred_bin"] == "unrelated")
        print(f"  {name}: {corr}/{len(b)} | false_unrel={fu} | false_rel={fa} | amb_unrel={au}/{len(amb)}")
        return corr, fu, fa, au

    cc, cfu, cfa, cau = check_bin(cal_scored, "calibration")
    dc, dfu, dfa, dau = check_bin(dev_scored, "development")
    assert (cc + dc == 188) and (cfu + dfu == 38) and (cfa + dfa == 14) and (cau + dau == 22), "Pooled E1 reproduction mismatch!"
    print("  Exact pooled E1 reproduction confirmed: 188/240, 38 false_unrel, 14 false_rel, 22/60 amb_unrel!")

    print("=== 3. E1.1 Calibration via family-grouped CV on calibration.jsonl ONLY ===")
    cal_bin = [r for r in cal_scored if r["label"] in ("relevant", "unrelated")]
    cal_families = sorted({r["family"] for r in cal_bin})
    fam_to_fold = {f: i % 5 for i, f in enumerate(cal_families)}

    cal_scores_all = [r["logit"] for r in cal_scored]
    cal_bin_scores = [r["logit"] for r in cal_bin]
    cal_bin_y = [1 if r["label"] == "relevant" else 0 for r in cal_bin]

    # Out-of-fold Platt scaling on calibration families
    oof_probs = [0.0] * len(cal_bin)
    for fold in range(5):
        tr_idx = [i for i, r in enumerate(cal_bin) if fam_to_fold[r["family"]] != fold]
        va_idx = [i for i, r in enumerate(cal_bin) if fam_to_fold[r["family"]] == fold]
        a_f, b_f = fit_platt([cal_bin_scores[i] for i in tr_idx], [cal_bin_y[i] for i in tr_idx])
        for i in va_idx:
            oof_probs[i] = sigmoid(a_f * cal_bin_scores[i] + b_f)

    oof_brier, oof_ll = brier_and_logloss(oof_probs, cal_bin_y)
    bins = reliability_bins(oof_probs, cal_bin_y, n_bins=5)
    print(f"  OOF Platt calibration: Brier={oof_brier:.4f} LogLoss={oof_ll:.4f}")

    # Grid search two-threshold band (t_lo = unrelated boundary, t_hi = relevant boundary)
    # Objectives: false_unrelated_rate <= 0.10, coverage >= 0.70, unrelated_recall >= 0.60
    # Cost: 3.0 * false_unrelated + 1.0 * false_relevant + 0.5 * abstained
    best_cfg = None
    best_score = None
    pareto = []
    for t_lo_i in range(5, 50, 5):
        t_lo = t_lo_i / 100.0
        for t_hi_i in range(t_lo_i, 85, 5):
            t_hi = t_hi_i / 100.0
            preds = apply_band(oof_probs, t_lo, t_hi)
            m = eval_4state(cal_bin, preds)
            qualifies = (m["false_unrelated_rate"] <= 0.10 and m["coverage"] >= 0.70 and m["unrelated_recall"] >= 0.60)
            cost = 3.0 * m["false_unrelated"] + 1.0 * m["false_relevant"] + 0.5 * m["abstained"]
            pareto.append({"t_lo": t_lo, "t_hi": t_hi, "qualifies": qualifies, "cost": cost, **m})
            if qualifies:
                if best_score is None or cost < best_score:
                    best_score = cost
                    best_cfg = (t_lo, t_hi, m)

    # Fit final Platt transform on ALL binary calibration rows (never development!)
    final_a, final_b = fit_platt(cal_bin_scores, cal_bin_y)
    if best_cfg is None:
        # Pick lowest cost overall with coverage >= 0.70 if strict target unreachable
        fallback_pool = [p for p in pareto if p["coverage"] >= 0.70 and p["unrelated_recall"] >= 0.55]
        fallback_pool.sort(key=lambda p: p["cost"])
        chosen = fallback_pool[0] if fallback_pool else min(pareto, key=lambda p: p["cost"])
        t_lo, t_hi = chosen["t_lo"], chosen["t_hi"]
        qualifies_flag = False
    else:
        t_lo, t_hi, _ = best_cfg
        qualifies_flag = True

    cal_probs = [sigmoid(final_a * r["logit"] + final_b) for r in cal_scored]
    dev_probs = [sigmoid(final_a * r["logit"] + final_b) for r in dev_scored]

    cal_4s = eval_4state(cal_scored, apply_band(cal_probs, t_lo, t_hi))
    dev_4s = eval_4state(dev_scored, apply_band(dev_probs, t_lo, t_hi))
    dev_bin_orig = eval_4state(dev_scored, [r["pred_bin"] for r in dev_scored])

    # Cosine-only control at 0.16
    dev_cos_orig = eval_4state(dev_scored, ["relevant" if r["cosine"] >= 0.16 else "unrelated" for r in dev_scored])

    print(f"  Selected Platt band: a={final_a:.4f} b={final_b:.4f} t_lo={t_lo:.2f} t_hi={t_hi:.2f} (qualifies={qualifies_flag})")
    print(f"  CAL 4-state: cov={cal_4s['coverage']:.1%} fu_rate={cal_4s['false_unrelated_rate']:.1%} unrel_rec={cal_4s['unrelated_recall']:.1%} sel_acc={cal_4s['selective_accuracy']:.1%} amb_unrel={cal_4s['ambiguous_called_unrelated']}/30")
    print(f"  DEV 4-state: cov={dev_4s['coverage']:.1%} fu_rate={dev_4s['false_unrelated_rate']:.1%} unrel_rec={dev_4s['unrelated_recall']:.1%} sel_acc={dev_4s['selective_accuracy']:.1%} amb_unrel={dev_4s['ambiguous_called_unrelated']}/30")
    print(f"  DEV binary:  cov=100% fu_rate={dev_bin_orig['false_unrelated_rate']:.1%} unrel_rec={dev_bin_orig['unrelated_recall']:.1%} sel_acc={dev_bin_orig['selective_accuracy']:.1%} amb_unrel={dev_bin_orig['ambiguous_called_unrelated']}/30")

    # Save versioned calibration artifact
    cal_artifact = {
        "schema_version": "e1.1-platt-v1",
        "positive_class": "relevant",
        "source_head": "results/e1/e1.json",
        "source_head_sha256": sha256_file(Path("results/e1/e1.json")),
        "calibration_split": "planning/phase4/minilm-en-v1/calibration.jsonl",
        "calibration_families": len(cal_families),
        "platt_a": final_a,
        "platt_b": final_b,
        "t_unrelated": t_lo,
        "t_relevant": t_hi,
        "strict_target_qualified": qualifies_flag,
        "fallback_policy": "uncertain",
        "oof_brier": round(oof_brier, 4),
        "oof_log_loss": round(oof_ll, 4),
        "reliability_bins": bins,
        "metrics_calibration": cal_4s,
        "metrics_development_locked": dev_4s,
        "metrics_development_binary_e1": dev_bin_orig,
        "metrics_development_cosine_016": dev_cos_orig,
    }
    (RUN_DIR / "calibration_artifact.json").write_text(json.dumps(cal_artifact, indent=2), encoding="utf8")

    protocol = {
        "run_id": "run01",
        "e1_lock_sha256": sha256_file(Path("results/e1/lock.json")),
        "e1_head_sha256": sha256_file(Path("results/e1/e1.json")),
        "seed": 42,
        "policy_fixed": {"diversion_min": 20, "cooldown_min": 30, "daily_cap": 4, "followup_delay_s": 120, "break_min": 90},
        "calibration_objectives": {"max_false_unrelated_rate": 0.10, "min_coverage": 0.70, "min_unrelated_recall": 0.60},
        "ablations": ["E0-H4", "E1-H4", "E1-I4", "C", "C+R", "C+T", "C+R+T", "C+R+T+A", "Full-NoCal", "Full-AlwaysINT8", "Full-CosineOnly"],
        "disclosure": "AI-assisted offline evaluation; Browser Hard v1 and v1 splits are exposed synthetic regression suites; Browser Transfer v1 and longitudinal-en-v1 untouched.",
    }
    (RUN_DIR / "protocol.json").write_text(json.dumps(protocol, indent=2), encoding="utf8")
    print("Wrote calibration_artifact.json, missed_e1_h4_audit.json, protocol.json")


if __name__ == "__main__":
    main()
