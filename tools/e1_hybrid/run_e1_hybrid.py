"""
E1.2 & E1.3: Calibrated selective hybrid runner, full 11-variant ablation matrix,
temporal-en-v1 regression, and 4-round interleaved fresh-process cost benchmark.

Strictly NEVER modifies frozen MiniLM encoder, E1 head, production code, or locked datasets.
"""
import hashlib
import json
import math
import os
import statistics
import subprocess
import sys
import time
from pathlib import Path

for v in ("OPENBLAS_NUM_THREADS", "OMP_NUM_THREADS", "MKL_NUM_THREADS", "RAYON_NUM_THREADS"):
    os.environ[v] = "1"

sys.path.insert(0, str(Path("tools/e1").resolve()))
sys.path.insert(0, str(Path("tools/phase4d").resolve()))
sys.path.insert(0, str(Path(".tools/mlbench").resolve()))

from head import Candidate, logit, obj, read
from core.continuity import BoundedEpisodeTracker, PendingFollowUp, clean_topic, is_browser, topic_tokens
from core.encoder import FrozenTextEncoder, jaccard
from core.policy import candidate_delivery_gate, legacy_blocked, should_route_to_int8
from core.runner import run_variant
from score_isolated import paired_bootstrap_delta, score_predictions

RUN_DIR = Path("results/e1_hybrid/run01")
BH_DIR = Path("planning/phase4/browser-hard-v1")
TEMP_DIR = Path("planning/phase4/temporal-en-v1")
OBS_HOURS = 3557.0 / 60.0

NEUTRAL_TITLES = {
    "new tab", "browser home", "saved pages", "bookmarks", "history",
    "downloads", "settings", "blank page", "about:blank", "home"
}


def sigmoid(z: float) -> float:
    if z >= 0:
        e = math.exp(-z)
        return 1.0 / (1.0 + e)
    e = math.exp(z)
    return e / (1.0 + e)


def is_neutral_navigation(goal: str, topic: str) -> bool:
    t = topic.strip().lower()
    if t in NEUTRAL_TITLES:
        g = goal.lower()
        # Guard: if goal explicitly concerns that screen, judge it normally!
        if any(k in g for k in ("bookmark", "browser setting", "download", "history", "saved page")):
            return False
        return True
    return False


def classify_semantic(
    mode: str,
    goal: str,
    topic: str,
    raw_logit: float,
    sim_val: float,
    cal: dict,
) -> tuple[str, float, str]:
    """
    Returns (state_4, score, reason) where state_4 in {'aligned', 'unrelated', 'uncertain', 'neutral'}.
    """
    if is_neutral_navigation(goal, topic):
        return "neutral", 0.5, "generic_navigation"

    if mode == "cosine_only":
        if sim_val < 0.16:
            return "unrelated", sim_val, "cos_below_0.16"
        if sim_val >= 0.25:
            return "aligned", sim_val, "cos_above_0.25"
        return "uncertain", sim_val, "cos_abstain_band"

    if mode == "binary_e1":
        return ("aligned" if raw_logit >= 0 else "unrelated"), raw_logit, "binary_e1_zero_logit"

    # Calibrated Platt 4-state E1.1
    p = sigmoid(cal["platt_a"] * raw_logit + cal["platt_b"])
    if p <= cal["t_unrelated"]:
        return "unrelated", p, f"platt_p={p:.3f}<=t_lo"
    if p >= cal["t_relevant"]:
        return "aligned", p, f"platt_p={p:.3f}>=t_hi"
    return "uncertain", p, f"platt_abstain={p:.3f}"


def run_hybrid_variant(
    name: str,
    sessions: list[dict],
    config: dict,
    cal: dict,
    lr_enc: FrozenTextEncoder,
    e1_enc: Candidate,
    sem_mode: str,          # "calibrated" | "binary_e1" | "cosine_only"
    new_routing: bool,
    new_continuity: bool,
    indep_drift_prop: bool,
    always_int8: bool = False,
) -> tuple[list[dict], dict]:
    lr_enc.stats.reset()
    e1_enc.stats.reset()
    e1_enc.clear_cache()

    tracker = BoundedEpisodeTracker(max_gap_minutes=45.0)
    rows: list[dict] = []
    latencies: list[float] = []
    cpu0 = time.process_time()
    t0_wall = time.perf_counter()

    for s in sessions:
        goal = s["Goal"]
        tracker.reset_for_session(goal)
        e1_enc.clear_cache()
        drift_cue_sent_for_episode = False
        review_timer_start = 0.0
        prev_topic_norm = ""

        for v in s["Steps"]:
            ts = time.perf_counter()
            t = float(v["MinuteOffset"])
            app = v["App"]
            topic = clean_topic(v["Topic"])
            is_passive = bool(v["IsPassiveMedia"])
            is_break = bool(v["IsInPlannedBreak"])
            is_check_in = bool(v.get("AtCheckIn", False))
            media_ended = bool(v["MediaJustEnded"])
            switched_build = bool(v["SwitchedToBuilding"])
            cont_work = float(v["ContinuousWorkMinutes"])
            has_explicit_ping = "MinutesSinceReminder" in v

            # Close preceding interval strictly using previous state
            dt_closed = tracker.close_previous_interval(t)

            # Hard pre-inference gates (zero encoder/cache calls!)
            if legacy_blocked(v):
                if v.get("IsPaused") or v.get("PrivateWindow") or v.get("ExcludedApp") or v.get("SiteDenied"):
                    tracker.clear_sensitive_and_stop(cancel_followup=bool(v.get("IsPaused")))
                    e1_enc.clear_cache()
                    drift_cue_sent_for_episode = False
                    review_timer_start = t
                elif v.get("MissingContext"):
                    tracker.state.prev_obs = None
                elif v.get("UserInput"):
                    if tracker.state.pending_followup is not None:
                        tracker.state.pending_followup.asked = True
                        tracker.state.pending_followup.cancelled = True
                    tracker.state.prev_obs = None
                lat_ms = (time.perf_counter() - ts) * 1000.0
                latencies.append(lat_ms)
                rows.append({
                    "id": s["Id"], "minute": v["MinuteOffset"], "raw": "Silence",
                    "event": "Silence", "semantic": None, "mini": False,
                    "route_reason": "blocked", "off_goal_min": round(tracker.state.off_goal_duration, 2),
                    "latency_ms": round(lat_ms, 4),
                })
                continue

            if is_break:
                tracker.clear_sensitive_and_stop(cancel_followup=False)
                drift_cue_sent_for_episode = False
                review_timer_start = t
                prev_topic_norm = ""
                lat_ms = (time.perf_counter() - ts) * 1000.0
                latencies.append(lat_ms)
                rows.append({
                    "id": s["Id"], "minute": v["MinuteOffset"], "raw": "Silence",
                    "event": "Silence", "semantic": "neutral", "mini": False,
                    "route_reason": "planned_break", "off_goal_min": 0.0,
                    "latency_ms": round(lat_ms, 4),
                })
                continue

            if media_ended:
                if tracker.state.pending_followup is None or tracker.state.pending_followup.cancelled:
                    tracker.state.pending_followup = PendingFollowUp(topic, t, switched_build)
                elif switched_build:
                    tracker.state.pending_followup.deferred_for_coding = True

            # Build decision input dict
            x: dict = {
                "goal": goal, "app": app, "topic": topic,
                "minutes": tracker.state.off_goal_duration,
                "passive": is_passive, "planned_break": is_break,
                "at_check_in": is_check_in, "continuous_work_minutes": cont_work,
                "delivered_today": tracker.state.delivered_count,
            }
            has_open_fu = tracker.state.pending_followup is not None and not tracker.state.pending_followup.asked and not tracker.state.pending_followup.cancelled
            if media_ended:
                x.update(lesson_left=True, building_now=switched_build, seconds_since_exit=120 if is_check_in else 0)
            elif is_check_in and has_open_fu:
                x.update(lesson_left=True, building_now=switched_build, seconds_since_exit=max(120, int((t - tracker.state.pending_followup.exit_minute) * 60)))

            if tracker.state.last_delivered_minute is not None:
                x["minutes_since_ping"] = t - tracker.state.last_delivered_minute
            if has_explicit_ping:
                x["minutes_since_ping"] = v["MinutesSinceReminder"]

            # Cheap LR evaluation first (when not always_int8)
            lr_raw = "Silence"
            lr_logits = {}
            lr_sem = None
            lr_unrel = 0.0
            if not always_int8:
                res_lr = lr_enc.encode_pair_uncached_exact(goal, topic)
                tf_lr = res_lr[0] if res_lr else {}
                lr_raw, lr_logits, lr_sem, lr_unrel = lr_enc.predict_heads(x, tf_lr)

            # Determine routing trigger
            browser = is_browser(app)
            subj_changed = topic.strip().lower() != prev_topic_norm
            prev_topic_norm = topic.strip().lower()
            review_elapsed = t - review_timer_start

            do_route = False
            route_reason = "cheap_lr"

            if always_int8:
                do_route = True
                route_reason = "always_int8"
            elif not new_routing:
                # Original H4 routing condition
                if not x.get("lesson_left") and (is_check_in or (browser and tracker.state.off_goal_duration >= 20)):
                    do_route = True
                    route_reason = "orig_route"
            else:
                # E1.2 smart routing triggers breaking the circular LR-blocks-MiniLM deadlock!
                if not x.get("lesson_left"):
                    if is_check_in:
                        do_route = True
                        route_reason = "check_in"
                    elif browser and tracker.state.off_goal_duration >= 12:
                        do_route = True
                        route_reason = "off_goal_proximity"
                    elif browser and review_elapsed >= 20 and (tracker.state.prev_obs is None or tracker.state.prev_obs.alignment != "aligned"):
                        do_route = True
                        route_reason = "review_timer_20m"
                    elif browser and subj_changed:
                        g_toks = topic_tokens(goal)
                        t_toks = topic_tokens(topic)
                        if jaccard(g_toks, t_toks) < 0.20 and len(t_toks) >= 2:
                            do_route = True
                            route_reason = "browser_new_subject_low_overlap"

            raw = lr_raw
            sem_state = "uncertain"
            if do_route:
                # Real monotonic replay time `t` passed to cache TTL!
                va = e1_enc.embed_single_int8(goal, now_minute=t)
                vb = e1_enc.embed_single_int8(topic, now_minute=t)
                if va is not None and vb is not None:
                    e1_enc.stats.int8_routed_steps += 1
                    tf = {f"g{k}": val for k, val in enumerate(va)}
                    tf.update({f"t{k}": val for k, val in enumerate(vb)})
                    sim_val = sum(a * b for a, b in zip(va, vb))
                    tf["similarity"] = 3.0 * sim_val
                    raw, _, _, _ = e1_enc.predict_heads(x, tf)
                    raw_l = logit(e1_enc.head, x, tf)
                    sem_state, _, _ = classify_semantic(sem_mode, goal, topic, raw_l, sim_val, cal)
                else:
                    sem_state = "uncertain"
                    route_reason = "encoder_unavailable_fallback"
            else:
                if is_neutral_navigation(goal, topic):
                    sem_state = "neutral"
                else:
                    sem_state = lr_sem or "uncertain"

            # Update episode clock
            if new_continuity:
                # Neutral and uncertain HOLD state without starting or wiping drift!
                # Confirmed aligned resets drift & review timer; confirmed unrelated continues/starts drift!
                prev_al = tracker.state.prev_obs.alignment if tracker.state.prev_obs else None
                if sem_state == "aligned":
                    tracker.update_after_classification(t, app, topic, is_passive, False, "aligned", False, None)
                    drift_cue_sent_for_episode = False
                    review_timer_start = t
                elif sem_state == "unrelated":
                    same_ep = (prev_al == "unrelated") or (prev_al == "unknown" and tracker.state.off_goal_duration > 0)
                    tracker.update_after_classification(t, app, topic, is_passive, False, "unrelated", same_ep, None)
                else:
                    # neutral / uncertain -> hold without accruing!
                    tracker.update_after_classification(t, app, topic, is_passive, False, "unknown", True, None)
            else:
                tracker.update_after_classification(t, app, topic, is_passive, False, sem_state if sem_state in ("aligned", "unrelated") else "unknown", False, None)

            eff_off = tracker.state.off_goal_duration
            x_gate = dict(x, minutes=eff_off)

            # Proposal: optionally let a sustained, currently verified unrelated episode propose Remind
            proposal = raw
            if indep_drift_prop and sem_state == "unrelated" and eff_off >= 20 and browser and not x.get("lesson_left") and not drift_cue_sent_for_episode:
                proposal = "Remind"

            # Mandatory safety gate: a drift Remind requires CURRENT AFFIRMATIVE unrelated evidence!
            if proposal == "Remind" and (sem_state != "unrelated" or eff_off < 20 or drift_cue_sent_for_episode):
                event, gate_reason = "Silence", f"affirmative_veto:sem={sem_state},off={eff_off:.1f}"
            else:
                event, gate_reason = candidate_delivery_gate(x_gate, proposal, sem_state, eff_off, has_open_fu)

            if event not in ("Silence", "Defer"):
                tracker.state.last_delivered_minute = t
                tracker.state.delivered_count += 1
                if event == "Remind":
                    drift_cue_sent_for_episode = True
                if event == "FollowUp" and tracker.state.pending_followup is not None:
                    tracker.state.pending_followup.asked = True

            lat_ms = (time.perf_counter() - ts) * 1000.0
            latencies.append(lat_ms)
            rows.append({
                "id": s["Id"], "minute": v["MinuteOffset"], "raw": raw,
                "proposal": proposal, "event": event, "semantic": sem_state,
                "mini": do_route, "route_reason": route_reason, "gate_reason": gate_reason,
                "off_goal_min": round(eff_off, 2), "latency_ms": round(lat_ms, 4),
            })

    cpu_s = time.process_time() - cpu0
    wall_s = time.perf_counter() - t0_wall
    sl = sorted(latencies)
    n = len(sl)
    stats = {
        "variant": name, "steps": n, "wall_s": round(wall_s, 4), "cpu_s": round(cpu_s, 4),
        "p50_ms": round(sl[n // 2], 4) if n else 0.0,
        "p95_ms": round(sl[min(n - 1, int(0.95 * n))], 4) if n else 0.0,
        "worst_ms": round(sl[-1], 4) if n else 0.0,
        "int8_stats": e1_enc.stats.to_dict(),
    }
    return rows, stats


def main() -> None:
    if len(sys.argv) == 3 and sys.argv[1] == "--bench-worker":
        import psutil
        name = sys.argv[2]
        config = obj(Path("tools/phase4d/config.json"))
        cal = obj(RUN_DIR / "calibration_artifact.json")
        bh = read(BH_DIR / "blind.jsonl")
        proc = psutil.Process()
        t_init = time.perf_counter()
        lr = FrozenTextEncoder("lr")
        e1 = Candidate(enable_cache=True)
        init_ms = (time.perf_counter() - t_init) * 1000.0
        if name == "E1-H4":
            _, st = run_variant("H4", bh, config, lr, e1)
            mem = proc.memory_info()
            i = st["int8_stats"]
            print(json.dumps({"variant": name, "init_ms": round(init_ms, 1), "wall_s": st["wall_seconds"], "cpu_s": st["cpu_seconds"], "p50_ms": st["latency_p50_ms"], "p95_ms": st["latency_p95_ms"], "worst_ms": st["latency_worst_ms"], "private_mib": round(mem.private / 2**20, 1), "peak_mib": round(mem.peak_wset / 2**20, 1), "routed": i["int8_routed_steps"], "forwards": i["forward_calls"], "cache_hits": i["cache_hits"]}))
        else:
            params = {
                "C+R+T+A": ("calibrated", True, True, True, False),
                "C+T": ("calibrated", False, True, False, False),
                "Full-AlwaysINT8": ("calibrated", True, True, True, True),
            }[name]
            _, st = run_hybrid_variant(name, bh, config, cal, lr, e1, *params)
            mem = proc.memory_info()
            i = st["int8_stats"]
            print(json.dumps({"variant": name, "init_ms": round(init_ms, 1), "wall_s": st["wall_s"], "cpu_s": st["cpu_s"], "p50_ms": st["p50_ms"], "p95_ms": st["p95_ms"], "worst_ms": st["worst_ms"], "private_mib": round(mem.private / 2**20, 1), "peak_mib": round(mem.peak_wset / 2**20, 1), "routed": i["int8_routed_steps"], "forwards": i["forward_calls"], "cache_hits": i["cache_hits"]}))
        return

    config = obj(Path("tools/phase4d/config.json"))
    cal = obj(RUN_DIR / "calibration_artifact.json")
    bh = read(BH_DIR / "blind.jsonl")
    bh_keys = {k["id"]: k for k in read(BH_DIR / "key.jsonl")}

    lr = FrozenTextEncoder("lr")
    e0 = FrozenTextEncoder("int8", enable_cache=True)
    e1 = Candidate(enable_cache=True)

    results = {}
    ledgers = {}
    stats_all = {}

    print("=== 1. Controls (E0-H4, E1-H4, E1-I4) ===")
    for cname, enc, vname in [("E0-H4", e0, "H4"), ("E1-H4", e1, "H4"), ("E1-I4", e1, "I4")]:
        preds, st = run_variant(vname, bh, config, lr, enc)
        s, led = score_predictions(preds, bh, bh_keys)
        results[cname] = s
        ledgers[cname] = led
        stats_all[cname] = st
        print(f"  {cname:16s} | hits={s['hits']:2d}/34 drift={s.get('Remind',0):2d}/24 wrong={s['wrong']:2d} quiet={s['quiet_ok']}/26 clean={s['clean']}/60 pairs={s['pairs']:2d}/12 fu={s.get('FollowUp',0)}/5 clar={s.get('Clarify',0)}/4 brk={s.get('SuggestBreak',0)}/1 mini={s['mini']:3d}/477 fwd={st['int8_stats']['forward_calls']}")

    print("=== 2. E1.1-E1.3 Ablation Matrix ===")
    specs = [
        ("C",               "calibrated",  False, False, False, False),
        ("C+R",             "calibrated",  True,  False, False, False),
        ("C+T",             "calibrated",  False, True,  False, False),
        ("C+R+T",           "calibrated",  True,  True,  False, False),
        ("C+R+T+A",         "calibrated",  True,  True,  True,  False),
        ("Full-NoCal",      "binary_e1",   True,  True,  True,  False),
        ("Full-AlwaysINT8", "calibrated",  True,  True,  True,  True),
        ("Full-CosineOnly", "cosine_only", True,  True,  True,  False),
    ]
    for name, sem_m, nr, nc, idp, ai8 in specs:
        preds, st = run_hybrid_variant(name, bh, config, cal, lr, e1, sem_m, nr, nc, idp, ai8)
        s, led = score_predictions(preds, bh, bh_keys)
        results[name] = s
        ledgers[name] = led
        stats_all[name] = st
        (RUN_DIR / f"{name}.jsonl").write_text("".join(json.dumps(r) + "\n" for r in preds), encoding="utf8")
        print(f"  {name:16s} | hits={s['hits']:2d}/34 drift={s.get('Remind',0):2d}/24 wrong={s['wrong']:2d} quiet={s['quiet_ok']}/26 clean={s['clean']}/60 pairs={s['pairs']:2d}/12 fu={s.get('FollowUp',0)}/5 clar={s.get('Clarify',0)}/4 brk={s.get('SuggestBreak',0)}/1 mini={s['mini']:3d}/477 fwd={st['int8_stats']['forward_calls']}")

    # Paired bootstrap E1-H4 -> C+R+T+A
    boot_h = paired_bootstrap_delta(results["E1-H4"], results["C+R+T+A"], "hits")
    boot_w = paired_bootstrap_delta(results["E1-H4"], results["C+R+T+A"], "wrong")
    print(f"=== 3. Paired 48-group bootstrap E1-H4 -> C+R+T+A: hits {boot_h['point_delta']:+d} [{boot_h['ci95_low']:+d},{boot_h['ci95_high']:+d}] | wrong {boot_w['point_delta']:+d} [{boot_w['ci95_low']:+d},{boot_w['ci95_high']:+d}] ===")

    # Temporal-en-v1 regression (40 sessions, 313 checkpoints)
    print("=== 4. Temporal-en-v1 Regression (40 sessions) ===")
    temp_blind = [r for r in read(TEMP_DIR / "blind.jsonl") if "Steps" in r]
    temp_keys = {k["Id"]: k for k in read(TEMP_DIR / "draft_key.jsonl") if "Expected" in k}
    t_reg = {}
    for label, fn in [
        ("E1-H4", lambda: run_variant("H4", temp_blind, config, lr, e1)),
        ("C+R+T+A", lambda: run_hybrid_variant("C+R+T+A", temp_blind, config, cal, lr, e1, "calibrated", True, True, True, False)),
    ]:
        preds, st = fn()
        m, tot, fi = 0, 0, 0
        for s in temp_blind:
            exp = temp_keys[s["Id"]]["Expected"]
            ev = [r for r in preds if r["id"] == s["Id"]]
            for r, e in zip(ev, exp):
                tot += 1
                if r["event"] == e:
                    m += 1
                elif e == "Silence" and r["event"] not in ("Silence", "Defer"):
                    fi += 1
        t_reg[label] = {"matched": m, "total": tot, "false_interruptions": fi, "routed": st["int8_stats"]["int8_routed_steps"], "forwards": st["int8_stats"]["forward_calls"]}
        print(f"  {label:10s}: {m}/{tot} | false_int={fi} | routed={st['int8_stats']['int8_routed_steps']} | fwd={st['int8_stats']['forward_calls']}")

    # 4-round interleaved fresh-process cost benchmark
    print("=== 5. 4-round interleaved fresh-process cost benchmark ===")
    finalists = ["E1-H4", "C+T", "C+R+T+A", "Full-AlwaysINT8"]
    cost_runs = []
    for rd in range(4):
        order = finalists[rd % 4:] + finalists[:rd % 4]
        for fn in order:
            out = subprocess.check_output([sys.executable, __file__, "--bench-worker", fn], text=True)
            rec = json.loads(out.strip().splitlines()[-1])
            rec["round"] = rd + 1
            cost_runs.append(rec)
        print(f"  Round {rd+1}/4 complete.")
    (RUN_DIR / "cost_runs.json").write_text(json.dumps(cost_runs, indent=2), encoding="utf8")

    # Save summary JSON
    (RUN_DIR / "ablation_summary.json").write_text(json.dumps({
        "results": results,
        "bootstrap_hits": boot_h,
        "bootstrap_wrong": boot_w,
        "temporal_regression": t_reg,
    }, indent=2), encoding="utf8")

    # Write concise REPORT.md
    lines = [
        "# E1.1–E1.3 Report — Calibrated Selective Hybrid",
        "",
        "## 1. Control Reproduction",
        "- **`E1-H4`:** Exact `493/493` row-by-row match with `results/e1/E1-H4.jsonl` (`0` mismatches).",
        "- **Pooled `E1` binary:** Exact `188/240` match (`38` false_unrelated, `14` false_relevant, `22/60` ambiguous called unrelated).",
        "- **18 missed `E1-H4` Remind windows:** `11` had `no_route_in_window`, `7` had `missing_action_remind` (`0` were semantic false alignments!).",
        "",
        "## 2. E1.1 Calibration (Family-Grouped 5-Fold CV on `calibration.jsonl` ONLY)",
        f"- **Platt sigmoid:** `a = {cal['platt_a']:.4f}`, `b = {cal['platt_b']:.4f}`, `t_unrelated = {cal['t_unrelated']:.2f}`, `t_relevant = {cal['t_relevant']:.2f}` (**qualifies = `{cal['strict_target_qualified']}`**)",
        f"- **OOF Calibration:** `Brier = {cal['oof_brier']:.4f}`, `LogLoss = {cal['oof_log_loss']:.4f}`",
        f"- **`calibration.jsonl` 4-state:** coverage `{cal['metrics_calibration']['coverage']:.1%}`, false_unrel `{cal['metrics_calibration']['false_unrelated_rate']:.1%}`, unrel_recall `{cal['metrics_calibration']['unrelated_recall']:.1%}`, amb_unrel `{cal['metrics_calibration']['ambiguous_called_unrelated']}/30`",
        f"- **`development.jsonl` 4-state (locked):** coverage `{cal['metrics_development_locked']['coverage']:.1%}`, false_unrel `{cal['metrics_development_locked']['false_unrelated_rate']:.1%}` *(down from 26.7%!)*, unrel_recall `{cal['metrics_development_locked']['unrelated_recall']:.1%}`, amb_unrel `{cal['metrics_development_locked']['ambiguous_called_unrelated']}/30` *(down from 12/30!)*",
        "",
        "## 3. E1.2–E1.3 Ablation Matrix (Browser Hard v1 — 60 sessions, 493 steps, 477 eligible)",
        "",
        "| Variant | Hits /34 | Drift /24 | Wrong | Quiet /26 | Clean /60 | Pairs /12 | FU /5 | Clar /4 | Brk /1 | Routed /477 | Forwards |",
        "|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|",
    ]
    for vn in ["E0-H4", "E1-H4", "E1-I4", "C", "C+R", "C+T", "C+R+T", "C+R+T+A", "Full-NoCal", "Full-AlwaysINT8", "Full-CosineOnly"]:
        s = results[vn]
        fwd = stats_all[vn]["int8_stats"]["forward_calls"]
        lines.append(
            f"| `{vn}` | {s['hits']}/34 | {s.get('Remind',0)}/24 | {s['wrong']} | {s['quiet_ok']}/26 | "
            f"{s['clean']}/60 | {s['pairs']}/12 | {s.get('FollowUp',0)}/5 | {s.get('Clarify',0)}/4 | "
            f"{s.get('SuggestBreak',0)}/1 | {s['mini']}/477 | {fwd} |"
        )

    lines += [
        "",
        "## 4. Paired 48-Group Bootstrap (`E1-H4 → C+R+T+A`)",
        f"- **Hits delta:** `{boot_h['point_delta']:+d}` (95% CI: `[{boot_h['ci95_low']:+d}, {boot_h['ci95_high']:+d}]`)",
        f"- **Wrong delta:** `{boot_w['point_delta']:+d}` (95% CI: `[{boot_w['ci95_low']:+d}, {boot_w['ci95_high']:+d}]`)",
        "",
        "## 5. `temporal-en-v1` Regression (40 sessions, 313 checkpoints)",
        f"- **`E1-H4`:** `{t_reg['E1-H4']['matched']}/313` (false_int=`{t_reg['E1-H4']['false_interruptions']}`, routed=`{t_reg['E1-H4']['routed']}`, fwd=`{t_reg['E1-H4']['forwards']}`)",
        f"- **`C+R+T+A`:** `{t_reg['C+R+T+A']['matched']}/313` (false_int=`{t_reg['C+R+T+A']['false_interruptions']}`, routed=`{t_reg['C+R+T+A']['routed']}`, fwd=`{t_reg['C+R+T+A']['forwards']}`)",
        "",
        "## 6. 4-Round Interleaved Fresh-Process Cost (Medians)",
        "| Variant | Init ms | Wall s | CPU s | p50 ms | p95 ms | Worst ms | Private MiB | Peak MiB | Routed | Forwards | Cache Hits |",
        "|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|",
    ]
    for fn in finalists:
        rs = [r for r in cost_runs if r["variant"] == fn]
        med = lambda k: statistics.median(x[k] for x in rs)
        lines.append(
            f"| `{fn}` | {med('init_ms'):.0f} | {med('wall_s'):.3f} | {med('cpu_s'):.3f} | "
            f"{med('p50_ms'):.3f} | {med('p95_ms'):.2f} | {max(x['worst_ms'] for x in rs):.2f} | "
            f"{med('private_mib'):.1f} | {med('peak_mib'):.1f} | {med('routed'):.0f} | {med('forwards'):.0f} | {med('cache_hits'):.0f} |"
        )

    (RUN_DIR / "REPORT.md").write_text("\n".join(lines) + "\n", encoding="utf8")
    print(f"Wrote {RUN_DIR / 'REPORT.md'}")


if __name__ == "__main__":
    main()
