"""
Fresh-process, interleaved resource benchmark for Phase 4D finalists (H0, H4, I4, L4).
Runs each variant in a clean Python subprocess (3 interleaved rounds) and records:
  - initialization time (ms)
  - full decision-path latency p50 / p95 / worst (ms)
  - CPU seconds per replay
  - peak & steady private memory and working set (MB)
  - encoder calls per 477 eligible checkpoints & per observed hour (59.28 h)
  - cache size & hit rate
"""
import json
import os
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

RESULTS_DIR = Path("results/phase4d")
OBSERVED_HOURS = 3557.0 / 60.0  # 59.283 hours across 60 Browser Hard v1 sessions


def measure_one_worker(variant: str) -> None:
    sys.path.insert(0, str(Path(".tools/mlbench").resolve()))
    import psutil

    from phase4d.core.encoder import FrozenTextEncoder
    from phase4d.core.runner import read_jsonl, run_variant

    config = json.loads(Path("tools/phase4d/config.json").read_text(encoding="utf8"))
    blind = read_jsonl(Path("planning/phase4/browser-hard-v1/blind.jsonl"))
    proc = psutil.Process()

    t_init = time.perf_counter()
    use_cache = variant in ("H4", "I4", "H4-sim", "I4-sim")
    lr_enc = FrozenTextEncoder("lr", enable_cache=False)
    int8_enc = FrozenTextEncoder(
        "int8",
        enable_cache=use_cache,
        cache_max_entries=config["cache_max_entries"],
        cache_ttl_minutes=config["cache_ttl_minutes"],
    ) if variant not in ("L0", "L4") else None
    init_ms = (time.perf_counter() - t_init) * 1000.0

    # First run includes warm timing cleanly separated from init_ms
    _, stats = run_variant(variant, blind, config, lr_enc, int8_enc)
    mem = proc.memory_info()

    i_stats = stats["int8_stats"] or {}
    fwd = i_stats.get("forward_calls", 0)
    routed = i_stats.get("int8_routed_steps", 0)

    out = {
        "variant": variant,
        "init_ms": round(init_ms, 2),
        "wall_s": stats["wall_seconds"],
        "cpu_s": stats["cpu_seconds"],
        "p50_ms": stats["latency_p50_ms"],
        "p95_ms": stats["latency_p95_ms"],
        "worst_ms": stats["latency_worst_ms"],
        "rss_mb": round(mem.rss / (1024 * 1024), 2),
        "private_mb": round(mem.private / (1024 * 1024), 2),
        "peak_rss_mb": round(mem.peak_wset / (1024 * 1024), 2),
        "int8_routed_steps": routed,
        "int8_duty_cycle": round(routed / 477.0, 4),
        "forward_calls": fwd,
        "forwards_per_hour": round(fwd / OBSERVED_HOURS, 2),
        "tokenizer_calls": i_stats.get("tokenizer_calls", 0),
        "cache_hits": i_stats.get("cache_hits", 0),
        "cache_lookups": i_stats.get("cache_lookups", 0),
        "cache_hit_rate": i_stats.get("cache_hit_rate", 0.0),
        "final_cache_size": stats["int8_cache_final_size"],
    }
    print(json.dumps(out))


def run_interleaved(finalists: list[str] | None = None, rounds: int = 3) -> list[dict]:
    if finalists is None:
        finalists = ["H0", "H4", "I4", "L4"]
    all_runs: list[dict] = []
    for r in range(rounds):
        order = finalists[r % len(finalists):] + finalists[:r % len(finalists)]
        for v in order:
            proc = subprocess.run(
                [sys.executable, __file__, "--worker", v],
                capture_output=True,
                text=True,
                check=True,
            )
            line = [ln for ln in proc.stdout.splitlines() if ln.strip().startswith("{")][-1]
            rec = json.loads(line)
            rec["round"] = r + 1
            all_runs.append(rec)
            print(f"  [Round {r+1}] {v}: wall={rec['wall_s']:.3f}s cpu={rec['cpu_s']:.3f}s p50={rec['p50_ms']:.3f}ms p95={rec['p95_ms']:.3f}ms priv={rec['private_mb']:.1f}MB peak={rec['peak_rss_mb']:.1f}MB fwd={rec['forward_calls']} hit={rec['cache_hit_rate']:.1%}")
    return all_runs


if __name__ == "__main__":
    if len(sys.argv) == 3 and sys.argv[1] == "--worker":
        measure_one_worker(sys.argv[2])
    else:
        RESULTS_DIR.mkdir(parents=True, exist_ok=True)
        runs = run_interleaved()
        (RESULTS_DIR / "cost_benchmark_runs.json").write_text(json.dumps(runs, indent=2), encoding="utf8")
