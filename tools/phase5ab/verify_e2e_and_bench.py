"""
Phase 5AB Real End-to-End Transport Test + Matched 60s Tray-Only Resource Benchmark
(Phase 4F Release vs Phase 5AB Release) using isolated SURVEYCORP_DATA_DIR and pipe.
Never touches personal data, normal browser profiles, or prior releases.
"""
import json
import os
import shutil
import sqlite3
import struct
import subprocess
import sys
import tempfile
import time
from pathlib import Path

sys.path.insert(0, str(Path(".tools/mlbench").resolve()))
import psutil

ROOT = Path(r"C:\Projects\Survey Corp")
OUT_DIR = ROOT / "results/phase5ab/run01"
P4F_EXE = ROOT / "publish/phase4f/run01/win-x64/SurveyCorp.exe"
P5AB_EXE = ROOT / "publish/phase5ab/win-x64/SurveyCorp.exe"
HOST_EXE = ROOT / "publish/phase5ab/native-host/SurveyCorp.NativeHost.exe"


def send_via_native_host(pipe_name: str, msg: dict) -> dict:
    raw = json.dumps(msg).encode("utf8")
    frame = struct.pack("<I", len(raw)) + raw
    proc = subprocess.Popen(
        [str(HOST_EXE), "--pipe", pipe_name],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )
    out, err = proc.communicate(input=frame, timeout=5)
    assert len(out) >= 4, f"NativeHost returned {len(out)} bytes; stderr={err.decode(errors='replace')}"
    resp_len = struct.unpack("<I", out[:4])[0]
    resp = json.loads(out[4 : 4 + resp_len].decode("utf8"))
    return resp


def bench_tray_60s(label: str, exe: Path, seconds: float = 60.0) -> dict:
    tmp = Path(tempfile.mkdtemp(prefix=f"sc_bench_{label}_"))
    try:
        (tmp / "settings.json").write_text(json.dumps({
            "hasConsented": True,
            "isPaused": False,
            "startWithWindows": False,
            "enableRichAppContext": False,
            "enableBrowserContext": False,
            "enableScreenOcr": False,
            "enableYouTubeMediaEvents": False,
            "approvedBrowserSites": [],
            "excludedApps": [],
            "allowedOcrApps": [],
        }), encoding="utf8")

        env = os.environ.copy()
        env["SURVEYCORP_DATA_DIR"] = str(tmp)
        env["SURVEYCORP_PIPE_NAME"] = f"SurveyCorp.Bench.{label}.{os.getpid()}"

        p = subprocess.Popen([str(exe), "--background"], env=env)
        try:
            ps = psutil.Process(p.pid)
            time.sleep(5.0)  # settle startup
            cpu0 = ps.cpu_times()
            t0 = time.perf_counter()
            time.sleep(seconds)
            cpu1 = ps.cpu_times()
            t1 = time.perf_counter()
            mem = ps.memory_info()
            elapsed = t1 - t0
            cpu_s = (cpu1.user - cpu0.user) + (cpu1.system - cpu0.system)
            ncpu = psutil.cpu_count(logical=True) or 1
            return {
                "label": label,
                "seconds": round(elapsed, 2),
                "cpu_seconds": round(cpu_s, 4),
                "avg_cpu_pct": round(100.0 * cpu_s / (elapsed * ncpu), 4),
                "working_set_mib": round(mem.rss / 2**20, 2),
                "private_mib": round(mem.private / 2**20, 2),
                "peak_wset_mib": round(mem.peak_wset / 2**20, 2),
                "handles": ps.num_handles(),
                "threads": ps.num_threads(),
            }
        finally:
            p.terminate()
            try:
                p.wait(timeout=5)
            except subprocess.TimeoutExpired:
                p.kill()
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


def run_e2e_transport() -> dict:
    tmp = Path(tempfile.mkdtemp(prefix="sc_e2e_5ab_"))
    pipe_name = f"SurveyCorp.E2E.5AB.{os.getpid()}"
    try:
        (tmp / "settings.json").write_text(json.dumps({
            "hasConsented": True,
            "isPaused": False,
            "startWithWindows": False,
            "enableRichAppContext": False,
            "enableBrowserContext": True,
            "enableYouTubeMediaEvents": False,
            "enableScreenOcr": False,
            "approvedBrowserSites": ["docs.example"],
            "excludedApps": [],
            "allowedOcrApps": [],
        }), encoding="utf8")

        env = os.environ.copy()
        env["SURVEYCORP_DATA_DIR"] = str(tmp)
        env["SURVEYCORP_PIPE_NAME"] = pipe_name

        app = subprocess.Popen([str(P5AB_EXE), "--background"], env=env)
        try:
            time.sleep(3.0)
            now_ms = int(time.time() * 1000)

            # 1. Valid approved v2 message through compiled NativeHost -> real named pipe -> Release SurveyCorp.exe
            canary = "CANARY_RAW_TITLE_XYZ_5AB"
            ack_ok = send_via_native_host(pipe_name, {
                "protocolVersion": 2,
                "type": "context",
                "browser": "chrome",
                "eventId": "ev_ok_1",
                "sessionId": "sess_e2e",
                "seq": 1,
                "capturedAtMs": now_ms,
                "approved": True,
                "host": "docs.example",
                "title": f"Python async docs {canary}",
                "isPrivate": False,
            })

            # 2. Rejected unapproved site
            ack_rej = send_via_native_host(pipe_name, {
                "protocolVersion": 2,
                "type": "context",
                "browser": "chrome",
                "eventId": "ev_rej_1",
                "sessionId": "sess_e2e",
                "seq": 2,
                "capturedAtMs": now_ms,
                "approved": True,
                "host": "blocked.example",
                "title": f"Secret banking {canary}",
                "isPrivate": False,
            })

            # 3. Rejected incompatible future protocol version
            ack_ver = send_via_native_host(pipe_name, {
                "protocolVersion": 99,
                "type": "context",
                "browser": "chrome",
                "eventId": "ev_ver_1",
                "capturedAtMs": now_ms,
                "approved": True,
                "host": "docs.example",
            })

            # 4. Rejected expired capture time
            ack_exp = send_via_native_host(pipe_name, {
                "protocolVersion": 2,
                "type": "context",
                "browser": "chrome",
                "eventId": "ev_exp_1",
                "capturedAtMs": now_ms - 600_000,
                "approved": True,
                "host": "docs.example",
            })

            time.sleep(1.5)

            # Verify ZERO raw canary title persisted in SQLite DB
            db_path = tmp / "activity.db"
            raw_bytes = db_path.read_bytes() if db_path.exists() else b""
            canary_persisted = canary.encode("utf8") in raw_bytes
            assert not canary_persisted, "CRITICAL: raw canary title leaked into SQLite!"

            # Inspect observation lifetime written (should be >1s if inserted, NOT 1s!)
            obs_info = []
            if db_path.exists():
                conn = sqlite3.connect(str(db_path))
                for row in conn.execute("SELECT start_utc, end_utc, source, category, coarse_topic FROM context_observations"):
                    obs_info.append({"start": row[0], "end": row[1], "source": row[2], "category": row[3], "topic": row[4]})
                conn.close()

            return {
                "ack_approved": ack_ok,
                "ack_unapproved_site": ack_rej,
                "ack_future_protocol": ack_ver,
                "ack_expired_capture": ack_exp,
                "canary_persisted_in_db": canary_persisted,
                "observations_written": obs_info,
            }
        finally:
            app.terminate()
            try:
                app.wait(timeout=5)
            except subprocess.TimeoutExpired:
                app.kill()
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


def main() -> None:
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    print("=== 1. Real E2E Transport Test (NativeHost -> Named Pipe -> Release SurveyCorp.exe) ===")
    e2e = run_e2e_transport()
    print(json.dumps(e2e, indent=2))
    assert e2e["ack_approved"].get("accepted") is True, f"Approved failed: {e2e['ack_approved']}"
    assert e2e["ack_unapproved_site"].get("accepted") is False, f"Unapproved should reject: {e2e['ack_unapproved_site']}"
    assert e2e["ack_future_protocol"].get("reason") == "upgrade_required", f"Version check failed: {e2e['ack_future_protocol']}"
    assert e2e["ack_expired_capture"].get("reason") == "expired_capture_time", f"Expiry check failed: {e2e['ack_expired_capture']}"
    assert not e2e["canary_persisted_in_db"]

    print("\n=== 2. Matched 60s Tray-Only Release Benchmark (Phase 4F vs Phase 5AB) ===")
    b4f = bench_tray_60s("phase4f", P4F_EXE, 60.0)
    print("  Phase 4F :", b4f)
    b5ab = bench_tray_60s("phase5ab", P5AB_EXE, 60.0)
    print("  Phase 5AB:", b5ab)

    res = {
        "e2e_transport": e2e,
        "bench_60s_tray": {
            "phase4f": b4f,
            "phase5ab": b5ab,
            "private_delta_mib": round(b5ab["private_mib"] - b4f["private_mib"], 2),
            "cpu_pct_delta": round(b5ab["avg_cpu_pct"] - b4f["avg_cpu_pct"], 4),
        },
    }
    (OUT_DIR / "e2e_and_bench.json").write_text(json.dumps(res, indent=2) + "\n", encoding="utf8")
    print(f"\n[OK] Wrote {OUT_DIR / 'e2e_and_bench.json'}")


if __name__ == "__main__":
    main()
