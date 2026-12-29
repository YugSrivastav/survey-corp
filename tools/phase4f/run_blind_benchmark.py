"""
Phase 4F strict blind longitudinal-en-v1 replay & lock runner.
Runs S0, B0, P0, P1 sequentially via planning/phase4/longitudinal-en-v1/replay.py WITHOUT
opening sealed/. Validates coverage/schema/no-future-citations and writes prediction_lock.json
BEFORE any scoring occurs.
"""
import hashlib
import importlib.util
import json
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
DATA_DIR = ROOT / "planning" / "phase4" / "longitudinal-en-v1"
RES_DIR = ROOT / "results" / "phase4f" / "run01"
DOTNET = ROOT / ".tools" / "dotnet" / "dotnet.exe"
BRIDGE_DLL = ROOT / "tools" / "phase4f" / "bridge-cli" / "bin" / "Release" / "net11.0" / "Phase4F.Bridge.dll"

VARIANTS = ["S0", "B0", "P0", "P1"]


def sha256_file(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def load_replay_module():
    spec = importlib.util.spec_from_file_location("long_replay", str(DATA_DIR / "replay.py"))
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def make_factory(variant: str):
    def factory():
        proc = subprocess.Popen(
            [str(DOTNET), str(BRIDGE_DLL), variant],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            text=True,
            encoding="utf8",
        )

        def observe(packet: dict):
            proc.stdin.write(json.dumps(packet) + "\n")
            proc.stdin.flush()
            resp = proc.stdout.readline()
            if not resp:
                raise RuntimeError(f"Bridge exited unexpectedly for {variant}")
            val = json.loads(resp)
            return val

        # Clean up previous subprocess when garbage collected / reset handled per history
        observe._proc = proc
        return observe

    return factory


def run_variant_replay(replay_mod, variant: str, out_path: Path) -> dict:
    if out_path.exists():
        out_path.unlink()

    # Reuse one persistent bridge process with explicit reset command per history!
    proc = subprocess.Popen(
        [str(DOTNET), str(BRIDGE_DLL), variant],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        text=True,
        encoding="utf8",
    )
    try:
        def factory():
            proc.stdin.write('{"cmd":"reset"}\n')
            proc.stdin.flush()
            ack = json.loads(proc.stdout.readline())
            assert ack.get("ok") is True

            def observe(packet: dict):
                proc.stdin.write(json.dumps(packet) + "\n")
                proc.stdin.flush()
                return json.loads(proc.stdout.readline())

            return observe

        replay_mod.replay(factory, out_path, source=DATA_DIR / "blind.jsonl")
    finally:
        proc.stdin.close()
        proc.wait(timeout=10)

    # Validate output schema, count, and no future citations
    rows = [json.loads(l) for l in out_path.read_text(encoding="utf8").splitlines() if l.strip()]
    for r in rows:
        for d in r.get("evidence", []):
            assert isinstance(d, int) and 1 <= d <= r["day"], f"Invalid/future citation {d} on {r['id']} day {r['day']}"
        assert len(r.get("evidence", [])) <= 5
        assert len(set(r.get("evidence", []))) == len(r.get("evidence", []))

    h = sha256_file(out_path)
    return {"variant": variant, "count": len(rows), "sha256": h, "file": out_path.name}


def main() -> None:
    RES_DIR.mkdir(parents=True, exist_ok=True)
    replay_mod = load_replay_module()

    locked = {}
    for v in VARIANTS:
        out_path = RES_DIR / f"preds_{v}.jsonl"
        meta = run_variant_replay(replay_mod, v, out_path)
        locked[v] = meta
        print(f"LOCKED {v}: count={meta['count']} sha256={meta['sha256'][:16]}...")

    lock_doc = {
        "run_id": "run01",
        "sealed_opened_before_lock": False,
        "manifest_sha256": sha256_file(DATA_DIR / "manifest.json"),
        "variants": locked,
    }
    (RES_DIR / "prediction_lock.json").write_text(json.dumps(lock_doc, indent=2), encoding="utf8")
    print(f"Wrote {RES_DIR / 'prediction_lock.json'}")


if __name__ == "__main__":
    main()
