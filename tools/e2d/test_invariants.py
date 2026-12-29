"""
E2-D Step 4: Non-negotiable unit, boundary, invariant, prefix-invariance,
cache, model-failure, and negative-control tests for D1, D2, D3 & safety wrapper.
"""
import copy
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path("tools/e2d").resolve()))
from components import (
    D1EpisodeTracker,
    VersionedEmbeddingCache,
    embed_with_versioned_cache,
    load_matched_encoder,
    run_e2d_variant,
    safety_wrapper,
)
from core.encoder import FrozenTextEncoder
from head import obj


def run_all() -> dict:
    passed = []

    def check(name: str, fn) -> None:
        fn()
        passed.append(name)
        print(f"  [PASS] {name}")

    base_x = {"goal": "Build FastAPI", "app": "Chrome", "topic": "Football", "delivered_today": 0, "continuous_work_minutes": 10}

    # 1. Threshold boundaries (19.9 / 20.0 / 20.1)
    def t_20m():
        assert safety_wrapper(base_x, "Remind", "unrelated", 19.9, False, False, False)[0] == "Silence"
        assert safety_wrapper(base_x, "Remind", "unrelated", 20.0, False, False, False)[0] == "Remind"
        assert safety_wrapper(base_x, "Remind", "unrelated", 20.1, False, False, False)[0] == "Remind"
    check("threshold_20m_boundaries", t_20m)

    # 2. Cooldown (29.9 / 30.0) and 4/day cap and 90m break rule
    def t_cooldown_cap_break():
        assert safety_wrapper({**base_x, "minutes_since_ping": 29.9}, "Remind", "unrelated", 25.0, False, False, False)[0] == "Defer"
        assert safety_wrapper({**base_x, "minutes_since_ping": 30.0}, "Remind", "unrelated", 25.0, False, False, False)[0] == "Remind"
        assert safety_wrapper({**base_x, "delivered_today": 4}, "Remind", "unrelated", 25.0, False, False, False)[0] == "Silence"
        assert safety_wrapper({**base_x, "continuous_work_minutes": 89.9}, "Silence", "aligned", 0.0, False, False, False)[0] == "Silence"
        assert safety_wrapper({**base_x, "continuous_work_minutes": 90.0}, "Silence", "aligned", 0.0, False, False, False)[0] == "SuggestBreak"
    check("cooldown_cap_break_boundaries", t_cooldown_cap_break)

    # 3. Never alert on aligned/uncertain/neutral/recovery_hold/already_delivered
    def t_negative_controls():
        for bad_sem in ("aligned", "uncertain", "neutral"):
            assert safety_wrapper(base_x, "Remind", bad_sem, 35.0, False, False, False)[0] == "Silence"
        assert safety_wrapper(base_x, "Remind", "unrelated", 35.0, False, True, False)[0] == "Silence"   # duplicate blocked!
        assert safety_wrapper(base_x, "Remind", "unrelated", 35.0, False, False, True)[0] == "Silence"   # hold blocked!
        assert safety_wrapper({**base_x, "quiet_hours": True}, "Remind", "unrelated", 35.0, False, False, False)[0] == "Defer"
        assert safety_wrapper({**base_x, "planned_break": True}, "Remind", "unrelated", 35.0, False, False, False)[0] == "Silence"
    check("negative_controls_and_duplicate_block", t_negative_controls)

    # 4. Duplicate & out-of-order timestamps + long gap cap (45m)
    def t_timestamps_and_gap():
        d1 = D1EpisodeTracker(max_gap_minutes=45.0)
        d1.reset_for_session("g")
        d1.update(10.0, "Chrome", "Football", "unrelated", 0.1)
        assert d1.close_previous_interval(10.0) == 0.0  # duplicate
        assert d1.close_previous_interval(5.0) == 0.0   # out-of-order
        assert d1.s.off_goal_min == 0.0
        dt = d1.close_previous_interval(100.0)          # 90m gap -> capped to 45m
        assert dt == 45.0 and d1.s.off_goal_min == 45.0
    check("duplicate_ooo_timestamps_and_gap_cap", t_timestamps_and_gap)

    # 5. D1 bounded recovery hold: suspend, resume without charging hold, confirm on 2nd aligned or >5m
    def t_d1_recovery_hold():
        d1 = D1EpisodeTracker(recovery_hold_limit_steps=1, recovery_hold_max_min=5.0)
        d1.reset_for_session("g")
        d1.update(0.0, "Chrome", "Football", "unrelated", 0.1)
        d1.close_previous_interval(12.0)
        d1.update(12.0, "Chrome", "Football", "unrelated", 0.1)
        assert d1.s.off_goal_min == 12.0
        # Brief aligned glance enters hold without wiping OR accruing
        d1.close_previous_interval(14.0)
        d1.update(14.0, "VS Code", "Work", "aligned", 0.9)
        assert d1.s.recovery_hold_active and d1.s.off_goal_min == 14.0
        # Return to drift 2m later -> resumes at 14.0 (NOT 16.0!)
        d1.close_previous_interval(16.0)
        d1.update(16.0, "Chrome", "Football", "unrelated", 0.1)
        assert not d1.s.recovery_hold_active and d1.s.off_goal_min == 14.0
        # Second recovery test: 2nd aligned step confirms reset
        d1.close_previous_interval(18.0)
        d1.update(18.0, "VS Code", "Work", "aligned", 0.9)
        assert d1.s.recovery_hold_active
        d1.close_previous_interval(19.0)
        d1.update(19.0, "VS Code", "Work", "aligned", 0.9)
        assert not d1.s.recovery_hold_active and d1.s.off_goal_min == 0.0
    check("d1_bounded_recovery_hold_no_retroactive_charge", t_d1_recovery_hold)

    # 6. Cache eviction, TTL expiry, and epoch isolation
    def t_cache():
        c = VersionedEmbeddingCache(max_entries=2, ttl_minutes=30.0)
        c.put(("E1", "h", "c", 1, 1, "a"), [1.0], 0.0)
        c.put(("E1", "h", "c", 1, 1, "b"), [2.0], 5.0)
        assert c.get(("E1", "h", "c", 1, 1, "a"), 10.0) == [1.0]
        c.put(("E1", "h", "c", 1, 1, "c"), [3.0], 12.0)  # evicts 'b' (LRU)
        assert c.evictions == 1
        assert c.get(("E1", "h", "c", 1, 1, "b"), 15.0) is None
        assert c.get(("E1", "h", "c", 1, 1, "a"), 41.0) is None  # expired (>30m from 0.0)
        assert c.expiries == 1
        assert c.get(("E1", "h", "c", 2, 1, "c"), 15.0) is None  # different goal_rev
    check("cache_lru_eviction_ttl_and_epoch_key", t_cache)

    # 7. Blocked privacy / pause / excluded / denied = ZERO encoder calls
    def t_blocked_zero_calls():
        enc = load_matched_encoder("E1")
        lr = FrozenTextEncoder("lr")
        cfg = obj(Path("tools/phase4d/config.json"))
        cal = obj(Path("results/e2c/diagnostics.json"))["E1"]["cal"]
        sess = [{
            "Id": "PRIV1", "Goal": "Write docs",
            "Steps": [
                {"MinuteOffset": 0, "App": "Chrome", "Topic": "Secret bank", "IsPassiveMedia": False, "IsInPlannedBreak": False, "MediaJustEnded": False, "SwitchedToBuilding": False, "ContinuousWorkMinutes": 5, "PrivateWindow": True},
                {"MinuteOffset": 10, "App": "Chrome", "Topic": "Football", "IsPassiveMedia": True, "IsInPlannedBreak": False, "MediaJustEnded": False, "SwitchedToBuilding": False, "ContinuousWorkMinutes": 0, "ExcludedApp": True},
                {"MinuteOffset": 20, "App": "Chrome", "Topic": "Movies", "IsPassiveMedia": True, "IsInPlannedBreak": False, "MediaJustEnded": False, "SwitchedToBuilding": False, "ContinuousWorkMinutes": 0, "SiteDenied": True},
                {"MinuteOffset": 30, "App": "Chrome", "Topic": "News", "IsPassiveMedia": False, "IsInPlannedBreak": False, "MediaJustEnded": False, "SwitchedToBuilding": False, "ContinuousWorkMinutes": 0, "IsPaused": True},
            ],
        }]
        rows, st = run_e2d_variant("priv_test", sess, cfg, cal, lr, enc, True, "rule", True)
        assert st["int8_stats"]["forward_calls"] == 0
        assert st["cache_stats"]["lookups"] == 0
        assert all(r["event"] == "Silence" for r in rows)
    check("blocked_zero_calls_and_zero_cache_lookups", t_blocked_zero_calls)

    # 8. Model unavailable fails safely (never alerts)
    def t_model_unavailable():
        enc = load_matched_encoder("E1", simulate_unavailable=True)
        lr = FrozenTextEncoder("lr")
        cfg = obj(Path("tools/phase4d/config.json"))
        cal = obj(Path("results/e2c/diagnostics.json"))["E1"]["cal"]
        sess = [{
            "Id": "FAIL1", "Goal": "Write Python API",
            "Steps": [
                {"MinuteOffset": i * 10, "App": "Chrome", "Topic": "Football highlights", "IsPassiveMedia": True, "IsInPlannedBreak": False, "MediaJustEnded": False, "SwitchedToBuilding": False, "ContinuousWorkMinutes": 0}
                for i in range(4)
            ],
        }]
        rows, st = run_e2d_variant("fail_test", sess, cfg, cal, lr, enc, True, "rule", True)
        assert st["int8_stats"]["forward_calls"] == 0
        assert all(r["event"] == "Silence" for r in rows)
        assert st["int8_stats"]["fallbacks"] > 0
    check("model_unavailable_fails_safe", t_model_unavailable)

    # 9. Prefix invariance (changing future steps NEVER changes earlier decisions or features!)
    def t_prefix_invariance():
        enc = load_matched_encoder("E1")
        lr = FrozenTextEncoder("lr")
        cfg = obj(Path("tools/phase4d/config.json"))
        cal = obj(Path("results/e2c/diagnostics.json"))["E1"]["cal"]
        base_steps = [
            {"MinuteOffset": 0, "App": "VS Code", "Topic": "FastAPI routes", "IsPassiveMedia": False, "IsInPlannedBreak": False, "MediaJustEnded": False, "SwitchedToBuilding": False, "ContinuousWorkMinutes": 10},
            {"MinuteOffset": 5, "App": "Chrome", "Topic": "Football highlights", "IsPassiveMedia": True, "IsInPlannedBreak": False, "MediaJustEnded": False, "SwitchedToBuilding": False, "ContinuousWorkMinutes": 0},
            {"MinuteOffset": 15, "App": "Chrome", "Topic": "Football highlights", "IsPassiveMedia": True, "IsInPlannedBreak": False, "MediaJustEnded": False, "SwitchedToBuilding": False, "ContinuousWorkMinutes": 0},
            {"MinuteOffset": 28, "App": "Chrome", "Topic": "Football highlights", "IsPassiveMedia": True, "IsInPlannedBreak": False, "MediaJustEnded": False, "SwitchedToBuilding": False, "ContinuousWorkMinutes": 0},
        ]
        alt_steps = copy.deepcopy(base_steps)
        alt_steps[3]["Topic"] = "FastAPI dependency injection docs"
        alt_steps[3]["App"] = "VS Code"
        r1, _ = run_e2d_variant("p1", [{"Id": "S", "Goal": "Build FastAPI", "Steps": base_steps}], cfg, cal, lr, enc, True, "rule", True, collect_features_for={"S"})
        r2, _ = run_e2d_variant("p2", [{"Id": "S", "Goal": "Build FastAPI", "Steps": alt_steps}], cfg, cal, lr, enc, True, "rule", True, collect_features_for={"S"})
        for i in range(3):
            assert r1[i]["event"] == r2[i]["event"]
            assert r1[i]["semantic"] == r2[i]["semantic"]
            assert r1[i]["off_goal_min"] == r2[i]["off_goal_min"]
            assert r1[i]["d2_features"] == r2[i]["d2_features"]
    check("prefix_invariance_causal_features", t_prefix_invariance)

    # 10. Follow-up 120s delay, coding deferral, and never restart answered follow-up
    def t_followup():
        x_fu = {"goal": "Learn SQL", "app": "VS Code", "topic": "SQL", "lesson_left": True, "delivered_today": 0, "continuous_work_minutes": 10}
        assert safety_wrapper({**x_fu, "seconds_since_exit": 60, "building_now": False}, "Silence", "aligned", 0, True, False, False)[0] == "Defer"
        assert safety_wrapper({**x_fu, "seconds_since_exit": 180, "building_now": True}, "Silence", "aligned", 0, True, False, False)[0] == "Defer"
        assert safety_wrapper({**x_fu, "seconds_since_exit": 120, "building_now": False}, "Silence", "aligned", 0, True, False, False)[0] == "FollowUp"
        assert safety_wrapper({**x_fu, "seconds_since_exit": 120, "already_asked": True}, "Silence", "aligned", 0, True, False, False)[0] == "Silence"
    check("followup_delay_coding_defer_and_no_restart", t_followup)

    # 11. Adapter sentinel propagation (GoalOverride & QuietHours)
    def t_adapter_sentinels():
        enc = load_matched_encoder("E1")
        lr = FrozenTextEncoder("lr")
        cfg = obj(Path("tools/phase4d/config.json"))
        cal = obj(Path("results/e2c/diagnostics.json"))["E1"]["cal"]
        sess = [{
            "Id": "SENT1", "Goal": "Write docs",
            "Steps": [
                {"MinuteOffset": 0, "App": "Chrome", "Topic": "Football", "IsPassiveMedia": True, "IsInPlannedBreak": False, "MediaJustEnded": False, "SwitchedToBuilding": False, "ContinuousWorkMinutes": 0},
                {"MinuteOffset": 25, "App": "Chrome", "Topic": "Football", "IsPassiveMedia": True, "IsInPlannedBreak": False, "MediaJustEnded": False, "SwitchedToBuilding": False, "ContinuousWorkMinutes": 0, "QuietHours": True},
            ],
        }]
        rows, _ = run_e2d_variant("sent_qh", sess, cfg, cal, lr, enc, True, "rule", True)
        assert rows[1]["event"] in ("Defer", "Silence")
    check("adapter_sentinels_quiet_hours", t_adapter_sentinels)

    out = {"passed": len(passed), "tests": passed, "status": "ALL_PASS"}
    Path("results/e2d/run01/invariant_tests.json").write_text(json.dumps(out, indent=2) + "\n", encoding="utf8")
    print(f"[OK] ALL {len(passed)}/{len(passed)} INVARIANT TESTS PASSED")
    return out


if __name__ == "__main__":
    run_all()
