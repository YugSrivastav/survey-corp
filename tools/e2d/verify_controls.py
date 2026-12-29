"""
E2-D Step 1: Verify all locked manifests, model/head equivalence, ONNX export hashes,
and reproduce E1/C42 H4 & CRT controls verbatim across all 493 checkpoints.

Never modifies existing results, models, or datasets. Fails closed on any mismatch.
"""
import hashlib
import json
import os
import platform
import sys
from pathlib import Path

for v in ("OPENBLAS_NUM_THREADS", "OMP_NUM_THREADS", "MKL_NUM_THREADS", "RAYON_NUM_THREADS"):
    os.environ[v] = "1"

sys.path.insert(0, str(Path("tools/e1").resolve()))
sys.path.insert(0, str(Path("tools/e1_hybrid").resolve()))
sys.path.insert(0, str(Path("tools/phase4d").resolve()))
sys.path.insert(0, str(Path(".tools/mlbench").resolve()))

import numpy as np
import onnxruntime as ort
from head import Candidate, logit, obj, read
from core.encoder import FrozenTextEncoder
from core.policy import legacy_blocked
from core.runner import run_variant
from run_e1_hybrid import run_hybrid_variant
from score_isolated import score_predictions

OUT_DIR = Path("results/e2d/run01")
BH_DIR = Path("planning/phase4/browser-hard-v1")
E2C_DIR = Path("results/e2c")
PILOT_DIR = Path("results/e2/pilot")
CKPT_DIR = Path(".tools/e2-checkpoints")


def sha256(p: Path) -> str:
    return hashlib.sha256(p.read_bytes()).hexdigest()


def load_encoder(tag: str) -> Candidate:
    """Create a fresh Candidate pointing directly at the intended ONNX graph & matched compact head."""
    enc = Candidate(enable_cache=True)
    if tag == "E1":
        graph_path = Path(".tools/models/model_quint8_avx2.onnx")
        head_path = Path("results/e1/e1.json")
    else:
        graph_path = CKPT_DIR / f"{tag}-int8.onnx"
        head_path = E2C_DIR / f"{tag}-head.json"

    assert graph_path.exists(), f"Missing ONNX graph: {graph_path}"
    assert head_path.exists(), f"Missing head file: {head_path}"

    cfg = ort.SessionOptions()
    cfg.intra_op_num_threads = 2
    cfg.inter_op_num_threads = 1
    cfg.add_session_config_entry("session.intra_op.allow_spinning", "0")
    enc.session = ort.InferenceSession(str(graph_path), cfg, providers=["CPUExecutionProvider"])
    enc._graph_path = str(graph_path.resolve())
    enc.head = obj(head_path)
    enc.clear_cache()
    return enc


def main() -> None:
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    checks: dict = {}

    # 1. Verify E1 lock.json
    e1_lock = obj(Path("results/e1/lock.json"))
    e1_bad = []
    for k, exp in e1_lock.items():
        p = Path(k) if Path(k).is_absolute() else Path(k)
        if not p.exists() or sha256(p) != exp:
            e1_bad.append(k)
    assert not e1_bad, f"E1 lock mismatch: {e1_bad}"
    checks["e1_lock"] = {"entries": len(e1_lock), "mismatches": 0}
    print(f"[OK] results/e1/lock.json: {len(e1_lock)}/{len(e1_lock)} verified")

    # 2. Verify E2 pilot manifest
    pilot_man = obj(PILOT_DIR / "manifest.json")
    pilot_bad = [k for k, exp in pilot_man.items() if not Path(k).exists() or sha256(Path(k)) != exp]
    assert not pilot_bad, f"E2 pilot manifest mismatch: {pilot_bad}"
    checks["e2_pilot_manifest"] = {"entries": len(pilot_man), "mismatches": 0}
    print(f"[OK] results/e2/pilot/manifest.json: {len(pilot_man)}/{len(pilot_man)} verified")

    # 3. Verify E2-C manifest
    e2c_man = obj(E2C_DIR / "manifest.json")
    e2c_bad = [k for k, exp in e2c_man.items() if not Path(k).exists() or sha256(Path(k)) != exp]
    assert not e2c_bad, f"E2-C manifest mismatch: {e2c_bad}"
    checks["e2c_manifest"] = {"entries": len(e2c_man), "mismatches": 0}
    print(f"[OK] results/e2c/manifest.json: {len(e2c_man)}/{len(e2c_man)} verified")

    # 4. Verify C42/C17/C73 export ONNX hashes
    exports = {}
    for tag in ("C42", "C17", "C73"):
        exp_meta = obj(E2C_DIR / f"{tag}-export.json")
        for prec, info in exp_meta["artifacts"].items():
            p = CKPT_DIR / f"{tag}-{prec}.onnx"
            got = sha256(p)
            assert got == info["sha256"], f"{p} hash mismatch"
            assert p.stat().st_size == info["bytes"], f"{p} size mismatch"
        exports[tag] = {
            "int8_bytes": (CKPT_DIR / f"{tag}-int8.onnx").stat().st_size,
            "int8_sha256": sha256(CKPT_DIR / f"{tag}-int8.onnx"),
            "head_sha256": sha256(E2C_DIR / f"{tag}-head.json"),
        }
        print(f"[OK] {tag} export metadata & INT8/FP32 ONNX hashes verified")
    checks["exports"] = exports

    # 5. Verify results/e1/e1.json equivalence to results/e2/pilot/E1-head.json
    e1_head = obj(Path("results/e1/e1.json"))
    pilot_e1_head = obj(PILOT_DIR / "E1-head.json")
    assert e1_head["features"] == pilot_e1_head["features"]
    assert abs(e1_head["bias"] - pilot_e1_head["bias"]) < 1e-12
    assert len(e1_head["weights"]) == len(pilot_e1_head["weights"])
    max_wdiff = max(abs(a - b) for a, b in zip(e1_head["weights"], pilot_e1_head["weights"]))
    assert max_wdiff < 1e-12, f"E1 head diff: {max_wdiff}"
    checks["e1_head_equivalence"] = {"max_weight_diff": max_wdiff, "bias_diff": abs(e1_head["bias"] - pilot_e1_head["bias"])}
    print(f"[OK] E1 head equivalence verified (max_weight_diff={max_wdiff:.2e})")

    # 6. Verify reference logits on 3 fixed examples for E1, C42, C17, C73
    dev_rows = read(Path("planning/phase4/minilm-en-v1/development.jsonl"))
    sample_idx = [0, 30, 60]
    ref_logits = {}
    for tag in ("E1", "C42", "C17", "C73"):
        enc = load_encoder(tag)
        saved_dev = obj((PILOT_DIR if tag == "E1" else E2C_DIR) / f"{tag}-dev.json")
        diffs = []
        for idx in sample_idx:
            x = dev_rows[idx]
            enc.clear_cache()
            tf, _ = enc.encode_pair_uncached_exact(x["goal"], x["topic"])
            got_l = logit(enc.head, x, tf)
            exp_l = saved_dev[idx]["logit"]
            diffs.append(abs(got_l - exp_l))
            assert abs(got_l - exp_l) < 1e-4, f"{tag} idx={idx} logit mismatch: {got_l} vs {exp_l}"
        ref_logits[tag] = {"max_diff": max(diffs), "graph_path": enc._graph_path}
        print(f"[OK] {tag} reference logits verified (max_diff={max(diffs):.2e})")
    checks["reference_logits"] = ref_logits

    # 7. Reproduce all 4 required controls verbatim across 493 checkpoints
    bh = read(BH_DIR / "blind.jsonl")
    bh_keys = {k["id"]: k for k in read(BH_DIR / "key.jsonl")}
    config = obj(Path("tools/phase4d/config.json"))
    diag = obj(E2C_DIR / "diagnostics.json")
    lr = FrozenTextEncoder("lr")

    eligible = sum(1 for s in bh for v in s["Steps"] if not legacy_blocked(v))
    non_break = sum(1 for s in bh for v in s["Steps"] if not legacy_blocked(v) and not v.get("IsInPlannedBreak"))
    assert eligible == 477, f"Expected 477 eligible steps (not legacy_blocked), got {eligible}"
    checks["browser_hard_eligible"] = eligible
    checks["browser_hard_non_break_eligible"] = non_break
    checks["browser_hard_steps"] = sum(len(s["Steps"]) for s in bh)
    print(f"[OK] Browser Hard v1: {len(bh)} sessions, {checks['browser_hard_steps']} steps, {eligible} eligible ({non_break} non-break)")

    expected_controls = [
        ("E1", "H4", 16, 6, 0, 26, 42, 122),
        ("C42", "H4", 16, 6, 0, 26, 42, 121),
        ("E1", "CRT", 21, 11, 2, 26, 47, 433),
        ("C42", "CRT", 21, 11, 2, 26, 47, 431),
    ]
    control_results = {}
    for tag, mode, exp_h, exp_d, exp_w, exp_q, exp_c, exp_fwd in expected_controls:
        enc = load_encoder(tag)
        cal = diag[tag]["cal"]
        if mode == "H4":
            rows, stats = run_variant("H4", bh, config, lr, enc)
        else:
            rows, stats = run_hybrid_variant(mode, bh, config, cal, lr, enc, "calibrated", True, True, False, False)
        totals, _ = score_predictions(rows, bh, bh_keys)
        fwd = stats["int8_stats"]["forward_calls"]
        assert (totals["hits"], totals.get("Remind", 0), totals["wrong"], totals["quiet_ok"], totals["clean"], fwd) == (
            exp_h, exp_d, exp_w, exp_q, exp_c, exp_fwd
        ), f"{tag}-{mode} mismatch: {(totals, fwd)}"

        saved = obj(E2C_DIR / f"{tag}-{mode}.json")
        assert len(rows) == len(saved) == 493
        cmp_fields = ["id", "minute", "mini", "semantic", "raw", "off_goal_min", "event"]
        mismatches = []
        for i, (r, s) in enumerate(zip(rows, saved)):
            for f in cmp_fields:
                rv, sv = r.get(f), s.get(f)
                if isinstance(rv, float) and isinstance(sv, float):
                    if abs(rv - sv) > 1e-6:
                        mismatches.append((i, f, rv, sv))
                elif rv != sv:
                    mismatches.append((i, f, rv, sv))
        assert not mismatches, f"{tag}-{mode} checkpoint mismatches: {mismatches[:5]}"
        control_results[f"{tag}-{mode}"] = {
            "hits": totals["hits"],
            "drift": totals.get("Remind", 0),
            "wrong": totals["wrong"],
            "quiet_ok": totals["quiet_ok"],
            "clean": totals["clean"],
            "pairs": totals["pairs"],
            "mini": totals["mini"],
            "forwards": fwd,
            "checkpoint_mismatches": 0,
            "cal": cal,
        }
        print(f"[OK] {tag}-{mode:3s}: {exp_h}/34 drift={exp_d}/24 wrong={exp_w} quiet={exp_q}/26 clean={exp_c}/60 fwd={fwd} (493/493 exact match)")

    checks["controls"] = control_results
    checks["environment"] = {
        "python": sys.version,
        "platform": platform.platform(),
        "machine": platform.machine(),
        "processor": platform.processor(),
        "numpy": np.__version__,
        "onnxruntime": ort.__version__,
    }

    (OUT_DIR / "controls_verified.json").write_text(json.dumps(checks, indent=2) + "\n", encoding="utf8")
    print(f"Wrote {OUT_DIR / 'controls_verified.json'}")


if __name__ == "__main__":
    main()
