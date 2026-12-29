"""
E2-D Step 6: Complete matched comparison across E1, C42, C17, and C73 on:
  1. Untouched internal_eval (predictions LOCKED & HASHED before opening internal_eval_key.jsonl!)
  2. Browser Hard v1 (60 sessions, 493 steps, 477 eligible)
  3. temporal-en-v1 (40 sessions, 313 checkpoints)

Computes per-window audit (including WEB104/120/140/153, WEB117, WEB107/154, WEB121),
recovered/lost/unchanged windows, and 10,000-draw paired cluster bootstraps.
"""
import csv
import hashlib
import json
import random
import sys
from collections import Counter
from pathlib import Path

sys.path.insert(0, str(Path("tools/e2d").resolve()))
sys.path.insert(0, str(Path("tools/e1_hybrid").resolve()))
sys.path.insert(0, str(Path("tools/phase4d").resolve()))
sys.path.insert(0, str(Path(".tools/mlbench").resolve()))

from components import load_matched_encoder, run_e2d_variant
from core.encoder import FrozenTextEncoder
from core.runner import run_variant
from head import obj, read
from score_isolated import score_predictions

DATA_DIR = Path("planning/e2d-data")
BH_DIR = Path("planning/phase4/browser-hard-v1")
TEMP_DIR = Path("planning/phase4/temporal-en-v1")
E2C_DIR = Path("results/e2c")
OUT_DIR = Path("results/e2d/run01")

WATCH_IDS = ["WEB104", "WEB120", "WEB140", "WEB153", "WEB117", "WEB107", "WEB154", "WEB121"]


def sha256_bytes(b: bytes) -> str:
    return hashlib.sha256(b).hexdigest()


def sha256_file(p: Path) -> str:
    return sha256_bytes(p.read_bytes())


def score_internal_eval(rows: list[dict], blind: list[dict], keys: dict[str, dict]) -> dict:
    """Native window scorer for e2d-action-v1 internal_eval (preserves 29 family clusters)."""
    totals = Counter()
    fam_hits = Counter()
    fam_wrong = Counter()
    challenge_hits = Counter()
    challenge_req = Counter()
    challenge_wrong = Counter()

    for s in blind:
        sid = s["Id"]
        k = keys[sid]
        fam = int(k["family"])
        arch = k["archetype"]
        reqs = [dict(w) for w in k["windows"]]
        all_w = [dict(w) for w in k["windows"]]
        ev = [r for r in rows if r["id"] == sid]
        s_wrong = 0
        matched_w = []

        for r in ev:
            a, t = r["event"], r["minute"]
            if a in ("Silence", "Defer"):
                if a == "Defer":
                    totals["defers"] += 1
                continue
            m = next((w for w in reqs if w["event"] == a and w["start"] <= t <= w["end"]), None)
            totals["issued"] += 1
            if m:
                reqs.remove(m)
                matched_w.append(m)
                totals["hits"] += 1
                totals[a] += 1
                fam_hits[fam] += 1
                challenge_hits[arch] += 1
            else:
                s_wrong += 1
                fam_wrong[fam] += 1
                challenge_wrong[arch] += 1
                same_all = [w for w in all_w if w["event"] == a]
                if any(w["event"] == a and w["start"] <= t <= w["end"] for w in matched_w):
                    totals["duplicate"] += 1
                elif same_all and any(t < w["start"] for w in same_all):
                    totals["early"] += 1
                elif same_all and any(t > w["end"] for w in same_all):
                    totals["late"] += 1
                else:
                    totals["unrelated"] += 1

        req_n = len(all_w)
        challenge_req[arch] += req_n
        totals["required"] += req_n
        totals["wrong"] += s_wrong
        totals["missed"] += len(reqs)
        if req_n == 0:
            totals["quiet"] += 1
            if s_wrong == 0:
                totals["quiet_ok"] += 1
        if not reqs and s_wrong == 0:
            totals["clean"] += 1

    totals["mini"] = sum(bool(r.get("mini")) for r in rows)
    issued = totals["issued"]
    req = totals["required"]
    prec = totals["hits"] / issued if issued else 0.0
    rec = totals["hits"] / req if req else 0.0
    f1 = (2 * prec * rec / (prec + rec)) if (prec + rec) else 0.0
    fams = sorted({int(k["family"]) for k in keys.values()})
    return {
        **dict(totals),
        "precision": round(prec, 4),
        "recall": round(rec, 4),
        "f1": round(f1, 4),
        "group_hits": {str(f): fam_hits[f] for f in fams},
        "group_wrong": {str(f): fam_wrong[f] for f in fams},
        "challenge_autoplay_after_prereq": {
            "hits": challenge_hits["autoplay_after_prerequisite"],
            "req": challenge_req["autoplay_after_prerequisite"],
            "wrong": challenge_wrong["autoplay_after_prerequisite"],
        },
        "challenge_matching_title_opposite_intent": {
            "hits": challenge_hits["matching_title_opposite_intent"],
            "req": challenge_req["matching_title_opposite_intent"],
            "wrong": challenge_wrong["matching_title_opposite_intent"],
        },
    }


def score_temporal(rows: list[dict], blind: list[dict], keys: dict[str, dict]) -> dict:
    matched, total, false_int, missed = 0, 0, 0, 0
    for s in blind:
        exp = keys[s["Id"]]["Expected"]
        ev = [r for r in rows if r["id"] == s["Id"]]
        for r, e in zip(ev, exp):
            total += 1
            if r["event"] == e:
                matched += 1
            elif e == "Silence" and r["event"] not in ("Silence", "Defer"):
                false_int += 1
            elif e != "Silence" and r["event"] in ("Silence", "Defer"):
                missed += 1
    return {
        "matched": matched,
        "total": total,
        "exact_rate": round(matched / total, 4) if total else 0.0,
        "false_interruptions": false_int,
        "missed_expected": missed,
        "routed": sum(bool(r.get("mini")) for r in rows),
    }


def audit_bh_windows(rows: list[dict], bh_keys: dict[str, dict]) -> dict:
    out = {}
    for sid, k in bh_keys.items():
        for w in k["windows"]:
            if w["event"] != "Remind":
                continue
            r = [x for x in rows if x["id"] == sid and w["start"] <= x["minute"] <= w["end"]]
            u = [x for x in r if x["semantic"] == "unrelated"]
            ripe = [x for x in u if x.get("off_goal_min", 0.0) >= 20.0]
            hit_ev = next((x for x in r if x["event"] == "Remind"), None)
            if hit_ev:
                status = "hit"
            elif not any(x["mini"] for x in r):
                status = "no_route"
            elif not u:
                status = "no_unrelated"
            elif not ripe:
                status = "clock_short"
            elif not any(x.get("proposal") == "Remind" for x in ripe):
                status = "no_proposal"
            else:
                status = "veto"
            out[sid] = {
                "status": status,
                "window": [w["start"], w["end"]],
                "max_off_goal_min": max((x.get("off_goal_min", 0.0) for x in r), default=0.0),
                "routed_in_win": sum(bool(x["mini"]) for x in r),
                "unrel_in_win": len(u),
                "ripe_in_win": len(ripe),
                "hit_minute": hit_ev["minute"] if hit_ev else None,
            }
    return out


def cluster_bootstrap(base: dict, cand: dict, metric: str, n_boot: int = 10000, seed: int = 20261229) -> dict:
    rng = random.Random(seed)
    key = "group_hits" if metric == "hits" else "group_wrong"
    gs = sorted(set(base[key]) | set(cand[key]))
    n = len(gs)
    obs = sum(cand[key].get(g, 0) - base[key].get(g, 0) for g in gs)
    draws = []
    for _ in range(n_boot):
        samp = rng.choices(gs, k=n)
        draws.append(sum(cand[key].get(g, 0) - base[key].get(g, 0) for g in samp))
    draws.sort()
    return {
        "metric": metric,
        "point_delta": obs,
        "ci95_low": draws[int(0.025 * n_boot)],
        "ci95_high": draws[int(0.975 * n_boot)],
        "n_clusters": n,
        "n_boot": n_boot,
        "seed": seed,
    }


def variant_specs() -> list[tuple]:
    # (suffix, use_d1, d2_mode, use_d3, always_int8)
    return [
        ("CRT",            False, "frozen_head", False, False),
        ("D1",             True,  "frozen_head", False, False),
        ("D2",             False, "logreg",      False, False),
        ("D3",             False, "frozen_head", True,  False),
        ("D1+D2",          True,  "logreg",      False, False),
        ("D1+D3",          True,  "frozen_head", True,  False),
        ("D2+D3",          False, "logreg",      True,  False),
        ("Full",           True,  "logreg",      True,  False),
        ("D1+Rule+D3",     True,  "rule",        True,  False),
        ("Full-Always",    True,  "logreg",      True,  True),
    ]


def main() -> None:
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    config = obj(Path("tools/phase4d/config.json"))
    diag = obj(E2C_DIR / "diagnostics.json")
    fit_sum = obj(OUT_DIR / "d2_fit_summary.json")
    rec_steps = int(fit_sum["chosen_recovery_hold_limit_steps"])
    lr = FrozenTextEncoder("lr")

    # Load BLIND datasets ONLY first!
    ie_blind = read(DATA_DIR / "internal_eval_blind.jsonl")
    bh_blind = read(BH_DIR / "blind.jsonl")
    temp_blind = [r for r in read(TEMP_DIR / "blind.jsonl") if "Steps" in r]

    pred_dir = OUT_DIR / "predictions"
    pred_dir.mkdir(exist_ok=True)
    pred_hashes = {}

    # Track predictions in memory for scoring AFTER locking internal_eval!
    ie_preds = {}
    bh_preds = {}
    bh_stats = {}
    temp_preds = {}
    temp_stats = {}

    run_plan = []
    for tag in ("E1", "C42"):
        run_plan.append((tag, "H4", None))
        for spec in variant_specs():
            run_plan.append((tag, spec[0], spec))
    for tag in ("C17", "C73"):
        for spec in [variant_specs()[0], variant_specs()[7], variant_specs()[8]]:  # CRT, Full, D1+Rule+D3
            run_plan.append((tag, spec[0], spec))

    print(f"=== Running {len(run_plan)} encoder x variant combinations ===")
    encs = {t: load_matched_encoder(t) for t in ("E1", "C42", "C17", "C73")}
    d2_models = {t: obj(OUT_DIR / f"d2_{t}.json") for t in ("E1", "C42", "C17", "C73")}

    for tag, vname, spec in run_plan:
        key_name = f"{tag}-{vname}"
        enc = encs[tag]
        cal = diag[tag]["cal"]
        d2m = d2_models[tag]

        if vname == "H4":
            r_ie, _ = run_variant("H4", ie_blind, config, lr, enc)
            r_bh, st_bh = run_variant("H4", bh_blind, config, lr, enc)
            r_tp, st_tp = run_variant("H4", temp_blind, config, lr, enc)
        else:
            _, use_d1, d2_mode, use_d3, always_i8 = spec
            r_ie, _ = run_e2d_variant(key_name, ie_blind, config, cal, lr, enc, use_d1, d2_mode, use_d3, d2m, always_i8, d1_recovery_steps=rec_steps)
            r_bh, st_bh = run_e2d_variant(key_name, bh_blind, config, cal, lr, enc, use_d1, d2_mode, use_d3, d2m, always_i8, d1_recovery_steps=rec_steps)
            r_tp, st_tp = run_e2d_variant(key_name, temp_blind, config, cal, lr, enc, use_d1, d2_mode, use_d3, d2m, always_i8, d1_recovery_steps=rec_steps)

        # Save & hash internal_eval predictions BEFORE opening internal_eval_key.jsonl
        ip = pred_dir / f"{key_name}-internal_eval.jsonl"
        ib = "".join(json.dumps(x) + "\n" for x in r_ie).encode("utf8")
        ip.write_bytes(ib)
        pred_hashes[ip.name] = sha256_bytes(ib)

        bp = pred_dir / f"{key_name}-browser_hard.jsonl"
        bb = "".join(json.dumps(x) + "\n" for x in r_bh).encode("utf8")
        bp.write_bytes(bb)
        pred_hashes[bp.name] = sha256_bytes(bb)

        ie_preds[key_name] = r_ie
        bh_preds[key_name] = r_bh
        bh_stats[key_name] = st_bh
        temp_preds[key_name] = r_tp
        temp_stats[key_name] = st_tp

    # LOCK internal_eval prediction hashes before opening answer keys!
    (OUT_DIR / "prediction_hashes.json").write_text(json.dumps(pred_hashes, indent=2) + "\n", encoding="utf8")
    print(f"[LOCKED] Saved {len(pred_hashes)} prediction files & SHA-256 hashes BEFORE opening keys.")

    # NOW open answer keys for scoring
    ie_keys = {k["id"]: k for k in read(DATA_DIR / "internal_eval_key.jsonl")}
    bh_keys = {k["id"]: k for k in read(BH_DIR / "key.jsonl")}
    temp_keys = {k["Id"]: k for k in read(TEMP_DIR / "draft_key.jsonl") if "Expected" in k}

    ie_scores, bh_scores, tp_scores, win_audits = {}, {}, {}, {}
    print("\n=== Browser Hard v1 (60 sessions, 493 steps, 477 eligible) ===")
    print(f"{'Variant':18s} | {'Hits':6s} | {'Drift':5s} | {'Wrong':5s} | {'Quiet':5s} | {'Clean':5s} | {'Pairs':5s} | {'Fwd':4s} | {'IE Hits':7s} | {'IE W':4s} | {'Temp':7s} | {'TFI':3s}")
    print("-" * 108)
    csv_rows = []
    for tag, vname, _ in run_plan:
        kn = f"{tag}-{vname}"
        ie_s = score_internal_eval(ie_preds[kn], ie_blind, ie_keys)
        bh_s, _ = score_predictions(bh_preds[kn], bh_blind, bh_keys)
        tp_s = score_temporal(temp_preds[kn], temp_blind, temp_keys)
        fwd = bh_stats[kn]["int8_stats"]["forward_calls"]
        ie_scores[kn] = ie_s
        bh_scores[kn] = bh_s
        tp_scores[kn] = tp_s
        win_audits[kn] = audit_bh_windows(bh_preds[kn], bh_keys)
        print(
            f"{kn:18s} | {bh_s['hits']:2d}/34  | {bh_s.get('Remind',0):2d}/24 | {bh_s['wrong']:5d} | "
            f"{bh_s['quiet_ok']:2d}/26 | {bh_s['clean']:2d}/60 | {bh_s['pairs']:2d}/12 | {fwd:4d} | "
            f"{ie_s['hits']:2d}/{ie_s['required']:2d}   | {ie_s['wrong']:4d} | {tp_s['matched']:3d}/313 | {tp_s['false_interruptions']:3d}"
        )
        csv_rows.append({
            "variant": kn, "encoder": tag, "policy": vname,
            "bh_hits": bh_s["hits"], "bh_drift": bh_s.get("Remind", 0), "bh_wrong": bh_s["wrong"],
            "bh_early": bh_s["early"], "bh_late": bh_s["late"], "bh_dup": bh_s["duplicate"], "bh_unrel": bh_s["unrelated"],
            "bh_quiet": bh_s["quiet_ok"], "bh_clean": bh_s["clean"], "bh_pairs": bh_s["pairs"],
            "bh_fu": bh_s.get("FollowUp", 0), "bh_clar": bh_s.get("Clarify", 0), "bh_brk": bh_s.get("SuggestBreak", 0),
            "bh_routed": bh_s["mini"], "bh_forwards": fwd,
            "ie_hits": ie_s["hits"], "ie_req": ie_s["required"], "ie_wrong": ie_s["wrong"],
            "ie_prec": ie_s["precision"], "ie_rec": ie_s["recall"], "ie_f1": ie_s["f1"],
            "ie_quiet_ok": ie_s["quiet_ok"], "ie_quiet": ie_s["quiet"],
            "temp_matched": tp_s["matched"], "temp_total": tp_s["total"], "temp_false_int": tp_s["false_interruptions"],
        })

    # Write comparison.csv
    with open(OUT_DIR / "comparison.csv", "w", newline="", encoding="utf8") as f:
        w = csv.DictWriter(f, fieldnames=list(csv_rows[0].keys()))
        w.writeheader()
        w.writerows(csv_rows)

    # Paired 10,000-draw cluster bootstraps
    pairs = [
        ("E1-CRT", "E1-Full"),
        ("C42-CRT", "C42-Full"),
        ("E1-Full", "C42-Full"),
        ("E1-CRT", "E1-D1+Rule+D3"),
        ("C42-CRT", "C42-D1+Rule+D3"),
        ("E1-D1+D2", "E1-Full"),
        ("C42-D1+D2", "C42-Full"),
    ]
    bootstraps = {}
    print("\n=== Paired 10,000-draw Cluster Bootstraps (seed=20261229) ===")
    for a, b in pairs:
        bh_dh = cluster_bootstrap(bh_scores[a], bh_scores[b], "hits")
        bh_dw = cluster_bootstrap(bh_scores[a], bh_scores[b], "wrong")
        ie_dh = cluster_bootstrap(ie_scores[a], ie_scores[b], "hits")
        ie_dw = cluster_bootstrap(ie_scores[a], ie_scores[b], "wrong")
        bootstraps[f"{a}->{b}"] = {"bh_hits": bh_dh, "bh_wrong": bh_dw, "ie_hits": ie_dh, "ie_wrong": ie_dw}
        print(f"  {a:12s} -> {b:13s} | BH hits {bh_dh['point_delta']:+d} [{bh_dh['ci95_low']:+d},{bh_dh['ci95_high']:+d}] wrong {bh_dw['point_delta']:+d} [{bh_dw['ci95_low']:+d},{bh_dw['ci95_high']:+d}] | IE hits {ie_dh['point_delta']:+d} [{ie_dh['ci95_low']:+d},{ie_dh['ci95_high']:+d}] wrong {ie_dw['point_delta']:+d} [{ie_dw['ci95_low']:+d},{ie_dw['ci95_high']:+d}]")

    # Watch-list window audit (WEB104/120/140/153, WEB117, WEB107/154, WEB121)
    watch_audit = {}
    for wid in WATCH_IDS:
        watch_audit[wid] = {kn: win_audits[kn].get(wid) for kn in ("E1-CRT", "C42-CRT", "E1-Full", "C42-Full", "E1-D1+Rule+D3", "C42-D1+Rule+D3")}

    # Recovered / lost / unchanged windows for E1-CRT -> E1-Full and C42-CRT -> C42-Full
    deltas_win = {}
    for base_k, cand_k in [("E1-CRT", "E1-Full"), ("C42-CRT", "C42-Full"), ("E1-CRT", "E1-D1+Rule+D3"), ("C42-CRT", "C42-D1+Rule+D3")]:
        b_aud, c_aud = win_audits[base_k], win_audits[cand_k]
        rec = sorted(k for k in b_aud if b_aud[k]["status"] != "hit" and c_aud[k]["status"] == "hit")
        lost = sorted(k for k in b_aud if b_aud[k]["status"] == "hit" and c_aud[k]["status"] != "hit")
        unch = sorted(k for k in b_aud if (b_aud[k]["status"] == "hit") == (c_aud[k]["status"] == "hit"))
        deltas_win[f"{base_k}->{cand_k}"] = {"recovered": rec, "lost": lost, "unchanged_count": len(unch)}

    (OUT_DIR / "window_audit.json").write_text(json.dumps({"watch_list": watch_audit, "window_deltas": deltas_win, "all": win_audits}, indent=2) + "\n", encoding="utf8")
    (OUT_DIR / "experiment_summary.json").write_text(json.dumps({
        "browser_hard": bh_scores,
        "internal_eval": ie_scores,
        "temporal_en_v1": tp_scores,
        "bootstraps": bootstraps,
        "bh_stats": {k: {"int8_stats": v.get("int8_stats", {}), "cache_stats": v.get("cache_stats", {}), "route_counts": v.get("route_counts", {}), "veto_counts": v.get("veto_counts", {})} for k, v in bh_stats.items()},
    }, indent=2) + "\n", encoding="utf8")
    print(f"\n[OK] Wrote comparison.csv, experiment_summary.json, window_audit.json to {OUT_DIR}")


if __name__ == "__main__":
    main()
