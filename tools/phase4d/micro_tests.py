"""
Phase 4D focused boundary, invariance, privacy, fallback, and clock verification suite.
Exercises synthetic micro-sessions completely independently of browser-hard-v1.
"""
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

from phase4d.core.continuity import BoundedEpisodeTracker
from phase4d.core.encoder import FrozenTextEncoder
from phase4d.core.policy import candidate_delivery_gate, legacy_blocked
from phase4d.core.runner import run_variant


def run_micro_tests() -> dict:
    config = json.loads(Path("tools/phase4d/config.json").read_text(encoding="utf8"))
    results: list[dict] = []

    def check(name: str, ok: bool, detail: str = "") -> None:
        results.append({"test": name, "passed": bool(ok), "detail": detail})

    # 1. 19:59 vs 20:00 diversion threshold
    ev_1959, _ = candidate_delivery_gate({"minutes": 19.983}, "Remind", "unrelated", 19.983, False)
    ev_2000, _ = candidate_delivery_gate({"minutes": 20.0}, "Remind", "unrelated", 20.0, False)
    check("boundary_19m59_vs_20m00", ev_1959 == "Silence" and ev_2000 == "Remind", f"19:59->{ev_1959}, 20:00->{ev_2000}")

    # 2. 29:59 vs 30:00 cooldown boundary
    cd_2959, _ = candidate_delivery_gate({"minutes": 25, "minutes_since_ping": 29.983, "cooldown_minutes": 30}, "Remind", "unrelated", 25, False)
    cd_3000, _ = candidate_delivery_gate({"minutes": 25, "minutes_since_ping": 30.0, "cooldown_minutes": 30}, "Remind", "unrelated", 25, False)
    check("boundary_29m59_vs_30m00_cooldown", cd_2959 == "Defer" and cd_3000 == "Remind", f"29:59->{cd_2959}, 30:00->{cd_3000}")

    # 3. 119 vs 120 seconds follow-up delay
    fu_119, _ = candidate_delivery_gate({"lesson_left": True, "seconds_since_exit": 119}, "Silence", "aligned", 0, True)
    fu_120, _ = candidate_delivery_gate({"lesson_left": True, "seconds_since_exit": 120}, "Silence", "aligned", 0, True)
    check("boundary_119s_vs_120s_followup", fu_119 == "Defer" and fu_120 == "FollowUp", f"119s->{fu_119}, 120s->{fu_120}")

    # 4. 4th vs 5th cue daily cap
    c4, _ = candidate_delivery_gate({"delivered_today": 3, "minutes": 25}, "Remind", "unrelated", 25, False)
    c5, _ = candidate_delivery_gate({"delivered_today": 4, "minutes": 25}, "Remind", "unrelated", 25, False)
    check("boundary_4th_vs_5th_cue_cap", c4 == "Remind" and c5 == "Silence", f"4th->{c4}, 5th->{c5}")

    # 5. Repeated timestamp does not double-count
    tr = BoundedEpisodeTracker(max_gap_minutes=45)
    tr.reset_for_session("Write report")
    tr.update_after_classification(10.0, "Chrome", "random sitcom", True, False, "unrelated", False, None)
    dt_rep = tr.close_previous_interval(10.0)
    check("repeated_timestamp_zero_accrual", dt_rep == 0.0 and tr.state.off_goal_duration == 0.0, f"dt={dt_rep}")

    # 6. Cross-browser switch with same unrelated topic carries off-goal duration
    tr.close_previous_interval(22.0)
    tr.update_after_classification(22.0, "Edge", "random sitcom", True, False, "unrelated", True, None)
    check("cross_browser_continuity", tr.state.off_goal_duration == 12.0, f"off_goal={tr.state.off_goal_duration}")

    # 7. Toggle passive playback keeps off-goal episode alive
    tr.close_previous_interval(32.0)
    tr.update_after_classification(32.0, "Edge", "random sitcom forum", False, False, "unrelated", True, None)
    check("passive_toggle_continuity", tr.state.off_goal_duration == 22.0, f"off_goal={tr.state.off_goal_duration}")

    # 8. Topic change without navigation never inherits previous aligned time
    tr2 = BoundedEpisodeTracker(max_gap_minutes=45)
    tr2.reset_for_session("Write report")
    tr2.update_after_classification(0.0, "Chrome", "report research docs", False, False, "aligned", False, None)
    tr2.close_previous_interval(25.0)
    tr2.update_after_classification(25.0, "Chrome", "funny prank video", True, False, "unrelated", False, None)
    check("topic_change_no_aligned_leak", tr2.state.off_goal_duration == 0.0 and tr2.state.subject_duration == 0.0, f"off_goal={tr2.state.off_goal_duration}")

    # 9. Brief detour + recovery does NOT accumulate into later independent diversion
    tr3 = BoundedEpisodeTracker(max_gap_minutes=45)
    tr3.reset_for_session("Write report")
    tr3.update_after_classification(0.0, "Chrome", "funny clip", True, False, "unrelated", False, None)
    tr3.close_previous_interval(12.0)
    tr3.update_after_classification(12.0, "Word", "report draft", False, False, "aligned", False, None)
    tr3.close_previous_interval(20.0)
    tr3.update_after_classification(20.0, "Chrome", "unrelated movie", True, False, "unrelated", False, None)
    tr3.close_previous_interval(30.0)
    check("recovery_resets_detour", tr3.state.off_goal_duration == 10.0, f"off_goal={tr3.state.off_goal_duration}")

    # 10. Planned break resets clock so entertainment after break starts fresh
    tr3.update_after_classification(30.0, "Chrome", "movie break", True, True, "unrelated", False, None)
    tr3.close_previous_interval(55.0)
    tr3.update_after_classification(55.0, "Chrome", "movie post break", True, False, "unrelated", False, None)
    check("planned_break_fresh_clock", tr3.state.off_goal_duration == 0.0, f"off_goal={tr3.state.off_goal_duration}")

    # 11. Goal switch clears stale alignment & pending follow-up
    changed = tr3.check_goal_change("New completely different goal")
    check("goal_switch_invalidates_state", changed and tr3.state.off_goal_duration == 0.0 and tr3.state.goal_revision == 2, f"changed={changed}, rev={tr3.state.goal_revision}")

    # 12. Paused / missing / private / excluded / denied blocked ahead of inference
    for flag in ("IsPaused", "MissingContext", "UserInput", "PrivateWindow", "ExcludedApp", "SiteDenied"):
        check(f"gate_blocks_{flag}", legacy_blocked({flag: True}), f"{flag}=True blocked")

    # 13. Duration never exceeds observed time across gaps (max_gap cap)
    tr4 = BoundedEpisodeTracker(max_gap_minutes=30)
    tr4.reset_for_session("Ship app")
    tr4.update_after_classification(0.0, "Chrome", "sitcom", True, False, "unrelated", False, None)
    dt_capped = tr4.close_previous_interval(120.0)
    check("max_gap_caps_elapsed_duration", dt_capped == 30.0 and tr4.state.factual_foreground_minutes <= 120.0, f"dt_capped={dt_capped}")

    # 14. Unavailable INT8 model falls back cleanly to LR with zero crash
    lr_enc = FrozenTextEncoder("lr")
    broken_int8 = FrozenTextEncoder("int8", simulate_unavailable=True)
    micro_sess = [{
        "Id": "M01",
        "Goal": "Ship portfolio",
        "Steps": [
            {"MinuteOffset": 0, "App": "Chrome", "Topic": "funny cat meme", "IsPassiveMedia": True, "MediaJustEnded": False, "SwitchedToBuilding": False, "IsInPlannedBreak": False, "IsPaused": False, "ContinuousWorkMinutes": 0},
            {"MinuteOffset": 22, "App": "Chrome", "Topic": "funny cat meme", "IsPassiveMedia": True, "MediaJustEnded": False, "SwitchedToBuilding": False, "IsInPlannedBreak": False, "IsPaused": False, "ContinuousWorkMinutes": 0},
        ],
    }]
    preds, st = run_variant("I4", micro_sess, config, lr_enc, broken_int8)
    check("unavailable_int8_graceful_fallback", len(preds) == 2 and st["int8_stats"]["fallbacks"] >= 1, f"fallbacks={st['int8_stats']['fallbacks']}")

    # 15. Prefix invariance: identical prefixes produce identical decisions until divergence!
    p_a = [{"Id": "PA", "Goal": "Write docs", "Steps": [
        {"MinuteOffset": 0, "App": "Chrome", "Topic": "comedy show", "IsPassiveMedia": True, "MediaJustEnded": False, "SwitchedToBuilding": False, "IsInPlannedBreak": False, "IsPaused": False, "ContinuousWorkMinutes": 0},
        {"MinuteOffset": 10, "App": "Chrome", "Topic": "comedy show", "IsPassiveMedia": True, "MediaJustEnded": False, "SwitchedToBuilding": False, "IsInPlannedBreak": False, "IsPaused": False, "ContinuousWorkMinutes": 0},
        {"MinuteOffset": 25, "App": "Word", "Topic": "docs chapter 1", "IsPassiveMedia": False, "MediaJustEnded": False, "SwitchedToBuilding": False, "IsInPlannedBreak": False, "IsPaused": False, "ContinuousWorkMinutes": 0},
    ]}]
    p_b = [{"Id": "PB", "Goal": "Write docs", "Steps": [
        {"MinuteOffset": 0, "App": "Chrome", "Topic": "comedy show", "IsPassiveMedia": True, "MediaJustEnded": False, "SwitchedToBuilding": False, "IsInPlannedBreak": False, "IsPaused": False, "ContinuousWorkMinutes": 0},
        {"MinuteOffset": 10, "App": "Chrome", "Topic": "comedy show", "IsPassiveMedia": True, "MediaJustEnded": False, "SwitchedToBuilding": False, "IsInPlannedBreak": False, "IsPaused": False, "ContinuousWorkMinutes": 0},
        {"MinuteOffset": 25, "App": "Chrome", "Topic": "comedy show part 2", "IsPassiveMedia": True, "MediaJustEnded": False, "SwitchedToBuilding": False, "IsInPlannedBreak": False, "IsPaused": False, "ContinuousWorkMinutes": 0},
    ]}]
    ra, _ = run_variant("L4", p_a, config, lr_enc, None)
    rb, _ = run_variant("L4", p_b, config, lr_enc, None)
    check("prefix_invariance", ra[0]["event"] == rb[0]["event"] and ra[1]["event"] == rb[1]["event"], f"t0:{ra[0]['event']}/{rb[0]['event']}, t10:{ra[1]['event']}/{rb[1]['event']}")

    # 16. Disallowed input triggers zero encoder calls
    real_stub = FrozenTextEncoder("int8", simulate_unavailable=True)
    blocked_sess = [{"Id": "MB", "Goal": "Write docs", "Steps": [
        {"MinuteOffset": 0, "App": "Chrome", "Topic": "secret bank", "IsPassiveMedia": False, "MediaJustEnded": False, "SwitchedToBuilding": False, "IsInPlannedBreak": False, "IsPaused": True, "ContinuousWorkMinutes": 0},
    ]}]
    run_variant("I4", blocked_sess, config, lr_enc, real_stub)
    check("disallowed_zero_encoder_calls", real_stub.stats.forward_calls == 0 and real_stub.stats.fallbacks == 0, f"forwards={real_stub.stats.forward_calls}, fallbacks={real_stub.stats.fallbacks}")

    # 17. Cache invalidation clears entries cleanly
    enc_c = FrozenTextEncoder("int8", enable_cache=True, simulate_unavailable=True)
    enc_c._cache["k"] = (0.0, [0.1, 0.2])
    enc_c.clear_cache()
    check("cache_invalidation_clears", enc_c.cache_size == 0, f"size={enc_c.cache_size}")

    passed = sum(1 for r in results if r["passed"])
    return {"passed": passed, "total": len(results), "tests": results}


if __name__ == "__main__":
    summary = run_micro_tests()
    print(f"Micro tests: {summary['passed']}/{summary['total']} passed")
    for t in summary["tests"]:
        if not t["passed"]:
            print(f"  FAIL {t['test']}: {t['detail']}")
    sys.exit(0 if summary["passed"] == summary["total"] else 1)
