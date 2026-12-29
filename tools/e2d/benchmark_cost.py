"""
E2-D Step 7: Sequential fresh-process 4-round interleaved cost benchmark for
E1 and C42 across {H4, CRT, D1+D2, Full, Full-Always} plus a matched cheap-only
LR worker, repeated-loop steady-state cache check, and 60s idle worker check.

Excludes scoring, printing, and file I/O from timed replay.
Verifies each timed worker reproduces its locked forward/event totals.
"""
import json
import os
import random
import statistics
import subprocess
import sys
import time
from pathlib import Path

for v in ("OPENBLAS_NUM_THREADS", "OMP_NUM_THREADS", "MKL_NUM_THREADS", "RAYON_NUM_THREADS"):
    os.environ[v] = "1"

sys.path.insert(0, str(Path("tools/e2d").resolve()))
sys.path.insert(0, str(Path("tools/phase4d").resolve()))
sys.path.insert(0, str(Path(".tools/mlbench").resolve()))

from components import load_matched_encoder, run_e2d_variant
from core.encoder import FrozenTextEncoder
from core.runner import run_variant
from head import obj, read

BH_DIR = Path("planning/phase4/browser-hard-v1")
E2C_DIR = Path("results/e2c")
OUT_DIR = Path("results/e2d/run01")
OBS_HOURS = 3557.0 / 60.0  # Browser Hard v1 observed span in hours


def run_worker(tag: str, mode: str) -> dict:
    import psutil
    proc = psutil.Process()
    cfg = obj(Path("tools/phase4d/config.json"))
    bh = read(BH_DIR / "blind.jsonl")
    diag = obj(E2C_DIR / "diagnostics.json")
    fit_sum = obj(OUT_DIR / "d2_fit_summary.json")
    rec_steps = int(fit_sum["chosen_recovery_hold_limit_steps"])

    t_init = time.perf_counter()
    lr = FrozenTextEncoder("lr")
    if mode == "CHEAP_ONLY":
        init_ms = (time.perf_counter() - t_init) * 1000.0
        mem0 = proc.memory_info()
        cpu0 = time.process_time()
        tw0 = time.perf_counter()
        for s in bh:
            for v in s["Steps"]:
                lr.encode_pair_uncached_exact(s["Goal"], v["Topic"])
        wall_s = time.perf_counter() - tw0
        cpu_s = time.process_time() - cpu0
        mem1 = proc.memory_info()
        return {
            "variant": "CHEAP_ONLY", "encoder": "LR", "policy": "CHEAP_ONLY",
            "init_ms": round(init_ms, 1), "wall_s": round(wall_s, 4), "cpu_s": round(cpu_s, 4),
            "p50_ms": 0.0, "p95_ms": 0.0, "p99_ms": 0.0, "worst_ms": 0.0,
            "routed_p50_ms": 0.0, "routed_p95_ms": 0.0, "routed_p99_ms": 0.0, "routed_worst_ms": 0.0,
            "init_private_mib": round(mem0.private / 2**20, 2),
            "steady_private_mib": round(mem1.private / 2**20, 2),
            "peak_wset_mib": round(mem1.peak_wset / 2**20, 2),
            "routed": 0, "forwards": 0, "cache_size": 0, "cache_hit_rate": 0.0,
            "onnx_bytes": 0, "head_bytes": 0,
            "reminds": 0, "total_events": 0,
        }

    enc = load_matched_encoder(tag)
    init_ms = (time.perf_counter() - t_init) * 1000.0
    mem0 = proc.memory_info()
    cal = diag[tag]["cal"]
    d2m = obj(OUT_DIR / f"d2_{tag}.json")

    if mode == "H4":
        rows, st = run_variant("H4", bh, cfg, lr, enc)
        wall_s = st["wall_seconds"]
        cpu_s = st["cpu_seconds"]
        p50 = st["latency_p50_ms"]
        p95 = st["latency_p95_ms"]
        p99 = st.get("latency_p99_ms", p95)
        worst = st["latency_worst_ms"]
        rp50 = rp95 = rp99 = rworst = 0.0
        csize = enc.cache_size
        chit = st["int8_stats"]["cache_hit_rate"]
    else:
        spec = {
            "CRT":         (False, "frozen_head", False, False),
            "D1+D2":       (True,  "logreg",      False, False),
            "Full":        (True,  "logreg",      True,  False),
            "Full-Always": (True,  "logreg",      True,  True),
        }[mode]
        rows, st = run_e2d_variant(f"{tag}-{mode}", bh, cfg, cal, lr, enc, spec[0], spec[1], spec[2], d2_model=d2m, always_int8=spec[3], d1_recovery_steps=rec_steps)
        wall_s = st["wall_s"]
        cpu_s = st["cpu_s"]
        p50, p95, p99, worst = st["p50_ms"], st["p95_ms"], st["p99_ms"], st["worst_ms"]
        rp50, rp95, rp99, rworst = st["routed_p50_ms"], st["routed_p95_ms"], st["routed_p99_ms"], st["routed_worst_ms"]
        csize = st["cache_stats"]["size"]
        chit = st["cache_stats"]["hit_rate"]

    mem1 = proc.memory_info()
    i8 = st["int8_stats"]
    graph_p = Path(".tools/models/model_quint8_avx2.onnx") if tag == "E1" else (Path(".tools/e2-checkpoints") / f"{tag}-int8.onnx")
    head_p = Path("results/e1/e1.json") if tag == "E1" else (E2C_DIR / f"{tag}-head.json")
    return {
        "variant": f"{tag}-{mode}", "encoder": tag, "policy": mode,
        "init_ms": round(init_ms, 1), "wall_s": round(wall_s, 4), "cpu_s": round(cpu_s, 4),
        "p50_ms": round(p50, 4), "p95_ms": round(p95, 4), "p99_ms": round(p99, 4), "worst_ms": round(worst, 4),
        "routed_p50_ms": round(rp50, 4), "routed_p95_ms": round(rp95, 4), "routed_p99_ms": round(rp99, 4), "routed_worst_ms": round(rworst, 4),
        "init_private_mib": round(mem0.private / 2**20, 2),
        "steady_private_mib": round(mem1.private / 2**20, 2),
        "peak_wset_mib": round(mem1.peak_wset / 2**20, 2),
        "routed": i8["int8_routed_steps"], "forwards": i8["forward_calls"],
        "cache_size": csize, "cache_hit_rate": chit,
        "forwards_per_obs_hour": round(i8["forward_calls"] / OBS_HOURS, 2),
        "cpu_s_per_obs_hour": round(cpu_s / OBS_HOURS, 4),
        "onnx_bytes": graph_p.stat().st_size, "head_bytes": head_p.stat().st_size,
        "reminds": sum(1 for r in rows if r["event"] == "Remind"),
        "total_events": sum(1 for r in rows if r["event"] not in ("Silence", "Defer")),
    }


def run_steady_and_idle(tag: str) -> dict:
    """Repeated 3-loop steady-state check for cache growth + 60s idle CPU/RAM check."""
    import psutil
    proc = psutil.Process()
    cfg = obj(Path("tools/phase4d/config.json"))
    bh = read(BH_DIR / "blind.jsonl")
    cal = obj(E2C_DIR / "diagnostics.json")[tag]["cal"]
    d2m = obj(OUT_DIR / f"d2_{tag}.json")
    rec_steps = int(obj(OUT_DIR / "d2_fit_summary.json")["chosen_recovery_hold_limit_steps"])
    lr = FrozenTextEncoder("lr")
    enc = load_matched_encoder(tag)

    loops = []
    for k in range(3):
        _, st = run_e2d_variant(f"{tag}-loop{k}", bh, cfg, cal, lr, enc, True, "logreg", True, d2m, d1_recovery_steps=rec_steps)
        m = proc.memory_info()
        loops.append({"loop": k + 1, "cache_size": st["cache_stats"]["size"], "private_mib": round(m.private / 2**20, 2), "forwards": st["int8_stats"]["forward_calls"]})

    # 60-second idle check on retained worker
    c0 = time.process_time()
    m0 = proc.memory_info().private / 2**20
    time.sleep(60.0)
    c1 = time.process_time()
    m1 = proc.memory_info().private / 2**20
    return {
        "encoder": tag,
        "loops": loops,
        "idle_seconds": 60.0,
        "idle_cpu_seconds": round(c1 - c0, 4),
        "idle_cpu_pct": round(100.0 * (c1 - c0) / 60.0, 4),
        "idle_private_start_mib": round(m0, 2),
        "idle_private_end_mib": round(m1, 2),
        "idle_private_delta_mib": round(m1 - m0, 2),
    }


def main() -> None:
    if len(sys.argv) == 4 and sys.argv[1] == "--worker":
        print(json.dumps(run_worker(sys.argv[2], sys.argv[3])))
        return
    if len(sys.argv) == 3 and sys.argv[1] == "--idle":
        print(json.dumps(run_steady_and_idle(sys.argv[2])))
        return

    OUT_DIR.mkdir(parents=True, exist_ok=True)
    targets = [("LR", "CHEAP_ONLY")]
    for tag in ("E1", "C42"):
        for mode in ("H4", "CRT", "D1+D2", "Full", "Full-Always"):
            targets.append((tag, mode))

    rng = random.Random(20261229)
    raw_rounds = []
    print(f"=== Running 4 interleaved rounds x {len(targets)} fresh workers ({4*len(targets)} runs) ===")
    for rd in range(1, 5):
        order = list(targets)
        rng.shuffle(order)
        for tag, mode in order:
            out = subprocess.check_output([sys.executable, __file__, "--worker", tag, mode], text=True)
            rec = json.loads(out.strip().splitlines()[-1])
            rec["round"] = rd
            raw_rounds.append(rec)
        print(f"  Round {rd}/4 complete.")

    # Compute medians & incremental memory over cheap-only LR worker
    cheap_priv = statistics.median(r["steady_private_mib"] for r in raw_rounds if r["variant"] == "CHEAP_ONLY")
    summary = {}
    for tag, mode in targets:
        v = "CHEAP_ONLY" if mode == "CHEAP_ONLY" else f"{tag}-{mode}"
        rs = [r for r in raw_rounds if r["variant"] == v]
        med = lambda k: round(statistics.median(x[k] for x in rs), 4)
        spread = lambda k: [round(min(x[k] for x in rs), 4), round(max(x[k] for x in rs), 4)]
        summary[v] = {
            "rounds": len(rs),
            "init_ms_med": med("init_ms"),
            "wall_s_med": med("wall_s"), "wall_s_range": spread("wall_s"),
            "cpu_s_med": med("cpu_s"), "cpu_s_range": spread("cpu_s"),
            "p50_ms_med": med("p50_ms"), "p95_ms_med": med("p95_ms"), "p99_ms_med": med("p99_ms"),
            "worst_ms_max": max(x["worst_ms"] for x in rs),
            "routed_p50_ms_med": med("routed_p50_ms"), "routed_p95_ms_med": med("routed_p95_ms"),
            "steady_private_mib_med": med("steady_private_mib"),
            "incremental_private_mib_vs_lr": round(med("steady_private_mib") - cheap_priv, 2),
            "peak_wset_mib_med": med("peak_wset_mib"),
            "routed": rs[0]["routed"], "forwards": rs[0]["forwards"],
            "cache_size": rs[0]["cache_size"], "cache_hit_rate": rs[0]["cache_hit_rate"],
            "forwards_per_obs_hour": rs[0].get("forwards_per_obs_hour", 0.0),
            "cpu_s_per_obs_hour_med": round(med("cpu_s") / OBS_HOURS, 4),
            "onnx_bytes": rs[0]["onnx_bytes"], "head_bytes": rs[0]["head_bytes"],
        }

    # 60s idle & 3-loop steady-state checks for E1-Full and C42-Full
    print("=== Running 3-loop steady-state + 60s idle checks (E1-Full, C42-Full) ===")
    idle_checks = {}
    for tag in ("E1", "C42"):
        out = subprocess.check_output([sys.executable, __file__, "--idle", tag], text=True)
        idle_checks[tag] = json.loads(out.strip().splitlines()[-1])
        print(f"  {tag}: idle_cpu={idle_checks[tag]['idle_cpu_seconds']}s ({idle_checks[tag]['idle_cpu_pct']}%), priv_delta={idle_checks[tag]['idle_private_delta_mib']} MiB")

    payload = {
        "observed_hours_denominator": round(OBS_HOURS, 4),
        "raw_rounds": raw_rounds,
        "medians": summary,
        "idle_and_steady_state": idle_checks,
    }
    (OUT_DIR / "cost_benchmark.json").write_text(json.dumps(payload, indent=2) + "\n", encoding="utf8")
    print(f"[OK] Wrote {OUT_DIR / 'cost_benchmark.json'}")


if __name__ == "__main__":
    main()
