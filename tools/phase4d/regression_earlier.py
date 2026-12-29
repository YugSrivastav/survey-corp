"""
Regression check of H0 vs H4 on earlier suites (temporal-en-v1 40 sessions + english-v1 development 90 snapshots)
preserving their original target semantics and comparing like with like.
"""
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

from phase4d.core.encoder import FrozenTextEncoder
from phase4d.core.policy import candidate_delivery_gate, legacy_blocked, legacy_gate
from phase4d.core.runner import read_jsonl, run_variant


def run_regression(config: dict) -> dict:
    # 1. Temporal English Pilot v1 (40 sessions, 313 steps)
    temp_blind = [r for r in read_jsonl(Path("planning/phase4/temporal-en-v1/blind.jsonl")) if "Steps" in r]
    temp_keys = {k["Id"]: k for k in read_jsonl(Path("planning/phase4/temporal-en-v1/draft_key.jsonl")) if "Expected" in k}

    out = {"temporal_en_v1": {}, "english_v1_dev": {}}
    for v in ("H0", "H4"):
        lr_enc = FrozenTextEncoder("lr")
        int8_enc = FrozenTextEncoder("int8", enable_cache=(v == "H4"))
        preds, stats = run_variant(v, temp_blind, config, lr_enc, int8_enc)
        matches = 0
        total = 0
        false_int = 0
        for s in temp_blind:
            exp = temp_keys[s["Id"]]["Expected"]
            ev = [r for r in preds if r["id"] == s["Id"]]
            for r, e in zip(ev, exp):
                total += 1
                if r["event"] == e:
                    matches += 1
                elif e == "Silence" and r["event"] not in ("Silence", "Defer"):
                    false_int += 1
        out["temporal_en_v1"][v] = {
            "matched": matches,
            "total": total,
            "rate": round(matches / total, 4) if total else 0.0,
            "false_interruptions": false_int,
            "int8_routed": stats["int8_stats"]["int8_routed_steps"],
            "forward_calls": stats["int8_stats"]["forward_calls"],
        }

    # 2. English-v1 development snapshots (90 static snapshots — NO session clock applied!)
    dev_rows = read_jsonl(Path("planning/phase4/english-v1/development.jsonl"))
    lr_enc = FrozenTextEncoder("lr")
    int8_enc = FrozenTextEncoder("int8", enable_cache=True)

    for v in ("H0", "H4"):
        matched = 0
        for r in dev_rows:
            x = r["input"]
            gold_ev = r["gold"]["event"]
            if any(x.get(k) for k in ("paused", "locked", "private_window", "excluded_app", "site_denied")):
                pred = "Silence"
            else:
                route = bool(not x.get("lesson_left") and not x.get("planned_break") and
                             (x.get("at_check_in") or (x.get("app") in ("Chrome", "Edge") and x.get("minutes", 0) >= 20)))
                enc = int8_enc if route else lr_enc
                tf, _ = enc.encode_pair_uncached_exact(x.get("goal", ""), x.get("topic", ""))
                raw, _, sem, _ = enc.predict_heads(x, tf)
                if v == "H0":
                    pred = legacy_gate(x, raw)
                else:
                    pred, _ = candidate_delivery_gate(x, raw, sem, float(x.get("minutes", 0)), bool(x.get("lesson_left")))
            if pred == gold_ev:
                matched += 1
        out["english_v1_dev"][v] = {"matched": matched, "total": len(dev_rows), "rate": round(matched / len(dev_rows), 4)}

    return out
