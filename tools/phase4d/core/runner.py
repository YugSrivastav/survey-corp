import json
import time
from pathlib import Path

from .continuity import BoundedEpisodeTracker, PendingFollowUp, clean_topic, is_browser, topic_tokens
from .encoder import FrozenTextEncoder
from .policy import candidate_delivery_gate, legacy_blocked, legacy_gate, should_route_to_int8


def read_jsonl(path: Path) -> list[dict]:
    return [json.loads(r) for r in path.read_text(encoding="utf-8-sig").splitlines() if r.strip()]


def write_jsonl(path: Path, rows: list[dict]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text("".join(json.dumps(r) + "\n" for r in rows), encoding="utf8")


def run_variant(
    variant: str,
    sessions: list[dict],
    config: dict,
    lr_enc: FrozenTextEncoder,
    int8_enc: FrozenTextEncoder | None,
    max_gap_override: float | None = None,
) -> tuple[list[dict], dict]:
    """
    Runs one ablation variant strictly on blind inputs (never reads key.jsonl).
    Variants: H0, H1, H2, H3, H4, I0, I4, L0, L4.
    Returns (prediction_rows, stats_dict).
    """
    use_new_continuity = variant in ("H1", "H3", "H4", "I4", "L4", "H4-sim", "I4-sim")
    use_new_routing = variant in ("H2", "H3", "H4", "H4-sim")
    use_new_delivery = variant in ("H4", "I4", "L4", "H4-sim", "I4-sim")
    use_raw_cosine = variant in ("H4-sim", "I4-sim")
    raw_cosine_th = float(config.get("posthoc_raw_cosine_threshold", 0.16))
    always_int8 = variant in ("I0", "I4", "I4-sim")
    lr_only = variant in ("L0", "L4")
    enable_continuity_embed = (variant in ("H1", "H3", "H4", "I4", "H4-sim", "I4-sim")) and (int8_enc is not None) and (not lr_only)

    lr_enc.stats.reset()
    if int8_enc is not None:
        int8_enc.stats.reset()
        int8_enc.clear_cache()

    max_gap = max_gap_override if max_gap_override is not None else float(config["max_gap_minutes"])
    tracker = BoundedEpisodeTracker(
        max_gap_minutes=max_gap,
        continuity_sim_low=config["routing"]["continuity_sim_low"],
        continuity_sim_high=config["routing"]["continuity_sim_high"],
    )

    rows: list[dict] = []
    t_replay_start = time.perf_counter()
    latencies_ms: list[float] = []
    cpu_start = time.process_time()

    for s in sessions:
        goal = s["Goal"]
        tracker.reset_for_session(goal)
        if int8_enc is not None and int8_enc.enable_cache:
            # Reset cache between independent sessions for honest cold-session accounting.
            int8_enc.clear_cache()

        # Legacy clock state (used by H0, H2, I0, L0)
        legacy_last: float | None = None
        legacy_count = 0
        legacy_prev_key = None
        legacy_since = 0.0

        for v in s["Steps"]:
            t_step_start = time.perf_counter()
            t = float(v["MinuteOffset"])
            app = v["App"]
            raw_topic = v["Topic"]
            topic = clean_topic(raw_topic)
            is_passive = bool(v["IsPassiveMedia"])
            is_break = bool(v["IsInPlannedBreak"])
            is_check_in = bool(v.get("AtCheckIn", False))
            media_ended = bool(v["MediaJustEnded"])
            switched_build = bool(v["SwitchedToBuilding"])
            cont_work = float(v["ContinuousWorkMinutes"])

            # Explicit cooldown override from fixture
            has_explicit_ping = "MinutesSinceReminder" in v

            # Legacy clock update (H0/H2/I0/L0)
            legacy_key = (app, is_passive, is_break)
            if legacy_key != legacy_prev_key:
                legacy_since = t
            legacy_prev_key = legacy_key
            legacy_minutes = t - legacy_since

            # New continuity interval close (uses ONLY evidence known at prev_obs.minute!)
            dt_closed = tracker.close_previous_interval(t) if use_new_continuity else 0.0

            # Hard pre-inference gates (paused, user reply, missing context, private, excluded, denied)
            if legacy_blocked(v):
                if v.get("IsPaused") or v.get("PrivateWindow") or v.get("ExcludedApp") or v.get("SiteDenied"):
                    tracker.clear_sensitive_and_stop(cancel_followup=bool(v.get("IsPaused")))
                    if int8_enc is not None and int8_enc.enable_cache:
                        int8_enc.clear_cache()
                elif v.get("MissingContext"):
                    # Stop accrual across unknown gap without clearing valid pending follow-up
                    tracker.state.prev_obs = None
                elif v.get("UserInput"):
                    # User replied explicitly: resolve pending follow-up and do NOT feed reply to classifier!
                    if tracker.state.pending_followup is not None:
                        tracker.state.pending_followup.asked = True
                        tracker.state.pending_followup.cancelled = True
                    tracker.state.prev_obs = None

                elapsed_ms = (time.perf_counter() - t_step_start) * 1000.0
                latencies_ms.append(elapsed_ms)
                rows.append({
                    "id": s["Id"],
                    "minute": v["MinuteOffset"],
                    "raw": "Silence",
                    "event": "Silence",
                    "semantic": None,
                    "mini": False,
                    "route_reason": "blocked_gate",
                    "proposed": "Silence",
                    "gate_reason": "blocked_gate",
                    "off_goal_min": round(tracker.state.off_goal_duration, 2),
                    "subject_min": round(tracker.state.subject_duration, 2),
                    "factual_fg_min": round(tracker.state.factual_foreground_minutes, 2),
                    "latency_ms": round(elapsed_ms, 4),
                })
                continue

            # Track lesson exit -> open follow-up state (even in H4/I4/L4!)
            if use_new_delivery and media_ended:
                if tracker.state.pending_followup is None or tracker.state.pending_followup.cancelled:
                    tracker.state.pending_followup = PendingFollowUp(
                        lesson_topic=topic,
                        exit_minute=t,
                        deferred_for_coding=switched_build,
                    )
                elif switched_build:
                    tracker.state.pending_followup.deferred_for_coding = True

            # Determine active minutes & delivery state
            active_delivered_today = tracker.state.delivered_count if use_new_delivery else legacy_count
            active_last_ping = tracker.state.last_delivered_minute if use_new_delivery else legacy_last

            # Preliminary input dict (features passed to frozen classifier heads)
            est_minutes = tracker.state.off_goal_duration if use_new_continuity else legacy_minutes
            x: dict = {
                "goal": goal,
                "app": app,
                "topic": topic,
                "minutes": est_minutes,
                "passive": is_passive,
                "planned_break": is_break,
                "at_check_in": is_check_in,
                "continuous_work_minutes": cont_work,
                "delivered_today": active_delivered_today,
            }
            if media_ended:
                x.update(lesson_left=True, building_now=switched_build, seconds_since_exit=120 if is_check_in else 0)
            elif use_new_delivery and is_check_in and tracker.state.pending_followup is not None and not tracker.state.pending_followup.asked and not tracker.state.pending_followup.cancelled:
                x.update(lesson_left=True, building_now=switched_build, seconds_since_exit=max(120, int((t - tracker.state.pending_followup.exit_minute) * 60)))

            if active_last_ping is not None:
                x["minutes_since_ping"] = t - active_last_ping
            if has_explicit_ping:
                x["minutes_since_ping"] = v["MinutesSinceReminder"]

            # Continuity subject-change detection (before choosing encoder)
            new_tokens = topic_tokens(topic)
            if use_new_continuity:
                # For H1/H3/H4/I4: use cheap token overlap first, only allow INT8 continuity check when needed!
                embed_cb = (
                    (lambda txt: int8_enc.embed_single_int8(txt, now_minute=t, for_continuity=True))
                    if (enable_continuity_embed and int8_enc is not None)
                    else None
                )
                same_subj, cont_reason, new_emb = tracker.is_same_subject(
                    topic,
                    new_tokens,
                    embed_fn=embed_cb,
                    allow_embedding=False,  # Keep continuity embedding strictly lazy below!
                )
                subject_changed = not same_subj
            else:
                same_subj, cont_reason, new_emb = False, "legacy_key", None
                subject_changed = legacy_key != legacy_prev_key

            # Classifier routing
            routed_int8 = False
            route_reason = "lr_only"
            raw = "Silence"
            sem: str | None = None
            unrel_logit = 0.0

            if lr_only:
                res = lr_enc.encode_pair_uncached_exact(goal, topic)
                tf = res[0] if res is not None else {}
                raw, _, sem, unrel_logit = lr_enc.predict_heads(x, tf)
            elif always_int8 and int8_enc is not None:
                routed_int8 = True
                route_reason = "always_int8"
                res = int8_enc.encode_pair_uncached_exact(goal, topic)
                if res is not None:
                    tf, sim_val = res
                    raw, _, sem, unrel_logit = int8_enc.predict_heads(x, tf)
                    if use_raw_cosine:
                        sem = "aligned" if sim_val >= raw_cosine_th else "unrelated"
                        if raw == "Silence" and sem == "unrelated" and is_browser(app) and not is_break and not x.get("lesson_left"):
                            raw = "Remind"
                    int8_enc.stats.int8_routed_steps += 1
                else:
                    # Graceful fallback if encoder unavailable
                    res_lr = lr_enc.encode_pair_uncached_exact(goal, topic)
                    tf = res_lr[0] if res_lr is not None else {}
                    raw, _, sem, unrel_logit = lr_enc.predict_heads(x, tf)
                    route_reason = "fallback_lr"
            elif use_new_routing and int8_enc is not None:
                # Run cheap LR first to compute margins & disagreement signals
                res_lr = lr_enc.encode_pair_uncached_exact(goal, topic)
                tf_lr = res_lr[0] if res_lr is not None else {}
                lr_raw, lr_logits, lr_sem, lr_unrel = lr_enc.predict_heads(x, tf_lr)
                do_route, route_reason = should_route_to_int8(
                    x, lr_raw, lr_logits, lr_sem, lr_unrel,
                    tracker.state.off_goal_duration if use_new_continuity else legacy_minutes,
                    subject_changed,
                    config,
                )
                # For H4-sim: if a brand-new browser subject has low lexical overlap with the goal, check ONCE with cached MiniLM
                # so off-goal episodes can start accruing accurately from minute 0 (zero repeated calls on same subject!).
                if use_raw_cosine and not do_route and subject_changed and is_browser(app) and not is_break and not x.get("lesson_left") and not is_check_in:
                    from .encoder import jaccard as _jac
                    if _jac(topic_tokens(goal), new_tokens) < 0.15 and len(new_tokens) >= 1:
                        do_route = True
                        route_reason = "posthoc_new_subject_sim"
                if do_route:
                    routed_int8 = True
                    res_i = int8_enc.encode_pair_uncached_exact(goal, topic)
                    if res_i is not None:
                        tf_i, sim_val = res_i
                        raw, _, sem, unrel_logit = int8_enc.predict_heads(x, tf_i)
                        if use_raw_cosine:
                            sem = "aligned" if sim_val >= raw_cosine_th else "unrelated"
                            if raw == "Silence" and sem == "unrelated" and is_browser(app) and not is_break and not x.get("lesson_left"):
                                raw = "Remind"
                        int8_enc.stats.int8_routed_steps += 1
                    else:
                        raw, sem, unrel_logit = lr_raw, lr_sem, lr_unrel
                        route_reason = "fallback_lr"
                else:
                    raw, sem, unrel_logit = lr_raw, lr_sem, lr_unrel
            elif int8_enc is not None:
                # Exact legacy H0 / H1 routing condition
                legacy_route = bool(
                    not x.get("lesson_left")
                    and not x.get("planned_break")
                    and (x.get("at_check_in") or (app in ("Chrome", "Edge") and x["minutes"] >= 20))
                )
                routed_int8 = legacy_route
                route_reason = "legacy_route_int8" if legacy_route else "legacy_route_lr"
                enc = int8_enc if legacy_route else lr_enc
                res = enc.encode_pair_uncached_exact(goal, topic)
                if res is not None:
                    tf, _ = res
                    raw, _, sem, unrel_logit = enc.predict_heads(x, tf)
                    if legacy_route:
                        int8_enc.stats.int8_routed_steps += 1
                else:
                    res_lr = lr_enc.encode_pair_uncached_exact(goal, topic)
                    tf = res_lr[0] if res_lr is not None else {}
                    raw, _, sem, unrel_logit = lr_enc.predict_heads(x, tf)
                    route_reason = "fallback_lr"

            # Optional lazy continuity embedding ONLY when new continuity is enabled,
            # encoder is allowed, lexical overlap didn't match, AND we already have an active unrelated episode.
            if use_new_continuity and enable_continuity_embed and int8_enc is not None and subject_changed and tracker.state.prev_obs is not None:
                if tracker.state.prev_obs.alignment == "unrelated" and sem is None:
                    same_subj, cont_reason, new_emb = tracker.is_same_subject(
                        topic,
                        new_tokens,
                        embed_fn=lambda txt: int8_enc.embed_single_int8(txt, now_minute=t, for_continuity=True),
                        allow_embedding=True,
                    )

            # Update episode tracker clocks AFTER classifying current observation
            if use_new_continuity:
                ep_info = tracker.update_after_classification(
                    t=t,
                    app=app,
                    topic=topic,
                    is_passive=is_passive,
                    is_planned_break=is_break,
                    alignment=sem or "unknown",
                    same_subject=same_subj,
                    new_emb=new_emb,
                )
                # Refresh x["minutes"] ONLY with accumulated off-goal time for delivery gate
                eff_off_goal = tracker.state.off_goal_duration
                x_gate = dict(x, minutes=eff_off_goal)
                if use_raw_cosine and not routed_int8 and sem == "unrelated" and is_browser(app) and not is_break and not x.get("lesson_left"):
                    # In H4-sim, if an unrouted cheap step already looks unrelated and accumulated drift approaches 20m,
                    # verify with cached INT8 before delivering!
                    if eff_off_goal >= 20 and int8_enc is not None:
                        res_chk = int8_enc.encode_pair_uncached_exact(goal, topic)
                        if res_chk is not None:
                            tf_chk, sim_chk = res_chk
                            raw, _, _, _ = int8_enc.predict_heads(x_gate, tf_chk)
                            sem = "aligned" if sim_chk >= raw_cosine_th else "unrelated"
                            if raw == "Silence" and sem == "unrelated":
                                raw = "Remind"
                            routed_int8 = True
                            int8_enc.stats.int8_routed_steps += 1
            else:
                ep_info = {"subject_minutes": legacy_minutes, "off_goal_minutes": legacy_minutes, "factual_foreground_minutes": 0.0, "reason": "legacy"}
                eff_off_goal = legacy_minutes
                x_gate = x

            # Delivery gate
            if use_new_delivery:
                has_open_fu = tracker.state.pending_followup is not None and not tracker.state.pending_followup.asked and not tracker.state.pending_followup.cancelled
                event, gate_reason = candidate_delivery_gate(x_gate, raw, sem, eff_off_goal, has_open_fu)
            else:
                event = legacy_gate(x_gate, raw)
                gate_reason = "legacy_gate"

            # Advance delivery state ONLY on delivered visible cues!
            if event not in ("Silence", "Defer"):
                if use_new_delivery:
                    tracker.state.last_delivered_minute = t
                    tracker.state.delivered_count += 1
                    if event == "FollowUp" and tracker.state.pending_followup is not None:
                        tracker.state.pending_followup.asked = True
                else:
                    legacy_last = t
                    legacy_count += 1

            elapsed_ms = (time.perf_counter() - t_step_start) * 1000.0
            latencies_ms.append(elapsed_ms)

            rows.append({
                "id": s["Id"],
                "minute": v["MinuteOffset"],
                "raw": raw,
                "event": event,
                "semantic": sem,
                "mini": routed_int8,
                "route_reason": route_reason,
                "proposed": raw,
                "gate_reason": gate_reason,
                "off_goal_min": round(eff_off_goal, 2),
                "subject_min": round(ep_info["subject_minutes"], 2),
                "factual_fg_min": round(ep_info["factual_foreground_minutes"], 2),
                "cont_reason": cont_reason,
                "dt_closed": round(dt_closed, 2),
                "latency_ms": round(elapsed_ms, 4),
            })

    cpu_used = time.process_time() - cpu_start
    wall_s = time.perf_counter() - t_replay_start
    sorted_lat = sorted(latencies_ms)
    n = len(sorted_lat)
    p50 = sorted_lat[n // 2] if n else 0.0
    p95 = sorted_lat[min(n - 1, int(0.95 * n))] if n else 0.0
    worst = sorted_lat[-1] if n else 0.0

    stats = {
        "variant": variant,
        "steps": len(rows),
        "wall_seconds": round(wall_s, 4),
        "cpu_seconds": round(cpu_used, 4),
        "latency_p50_ms": round(p50, 4),
        "latency_p95_ms": round(p95, 4),
        "latency_worst_ms": round(worst, 4),
        "lr_stats": lr_enc.stats.to_dict(),
        "int8_stats": int8_enc.stats.to_dict() if int8_enc is not None else None,
        "int8_cache_final_size": int8_enc.cache_size if int8_enc is not None else 0,
    }
    return rows, stats
