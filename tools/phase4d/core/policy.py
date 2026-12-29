from .continuity import BoundedEpisodeTracker, clean_topic, is_browser, topic_tokens, jaccard
from .encoder import FrozenTextEncoder


def legacy_blocked(v: dict) -> bool:
    return bool(v.get("IsPaused") or v.get("UserInput") or v.get("MissingContext")
                or v.get("Locked") or v.get("ExcludedApp") or v.get("PrivateWindow") or v.get("SiteDenied"))


def legacy_gate(x: dict, proposal: str) -> str:
    """Exact mirror of frozen bench.gate()."""
    if x.get("planned_break") or x.get("delivered_today", 0) >= 4:
        return "Silence"
    if x.get("quiet_hours") or x.get("minutes_since_ping", 999) < x.get("cooldown_minutes", 30):
        return "Defer"
    if x.get("continuous_work_minutes", 0) >= 90:
        return "SuggestBreak"
    if x.get("lesson_left"):
        if x.get("completion") == "confirmed" or x.get("already_asked"):
            return "Silence"
        if x.get("building_now") or x.get("seconds_since_exit", 0) < 120:
            return "Defer"
        return "FollowUp"
    if proposal == "Remind" and x.get("minutes", 0) < 20:
        return "Silence"
    if proposal in ("FollowUp", "SuggestBreak"):
        return "Silence"
    return proposal


def candidate_delivery_gate(
    x: dict,
    proposal: str,
    semantic_label: str | None,
    off_goal_minutes: float,
    has_pending_followup: bool,
) -> tuple[str, str]:
    """
    Fixed policy thresholds (20m diversion, 30m cooldown, 4/day cap, 120s follow-up, 90m break)
    with delivery safety fixes:
      - Recheck current live alignment before delivering Remind (prevent spending cooldown on aligned/uncertain cues!)
      - Track follow-up tied to actual open lesson (deferred on coding, asked once at check-in, cancelled on answer/pause/goal change)
      - Only delivered cues advance cap & cooldown!
    """
    if x.get("planned_break") or x.get("delivered_today", 0) >= 4:
        return "Silence", "planned_break_or_cap"
    if x.get("quiet_hours"):
        return "Defer", "quiet_hours"
    if x.get("minutes_since_ping", 999) < x.get("cooldown_minutes", 30):
        return "Defer", "cooldown_active"
    if x.get("continuous_work_minutes", 0) >= 90:
        return "SuggestBreak", "break_threshold_reached"

    if x.get("lesson_left") or (has_pending_followup and x.get("at_check_in")):
        if x.get("completion") == "confirmed" or x.get("already_asked"):
            return "Silence", "followup_resolved"
        if x.get("building_now") or x.get("seconds_since_exit", 0) < 120:
            return "Defer", "followup_deferred_coding_or_delay"
        return "FollowUp", "followup_eligible_checkin"

    if proposal == "Remind":
        if off_goal_minutes < 20:
            return "Silence", f"off_goal_below_20m:{off_goal_minutes:.1f}"
        if semantic_label == "aligned":
            return "Silence", "recheck_aligned_suppressed"
        return "Remind", f"supported_diversion:{off_goal_minutes:.1f}m"

    if proposal in ("FollowUp", "SuggestBreak"):
        return "Silence", "suppressed_untriggered_special_cue"

    return proposal, "pass_through"


def should_route_to_int8(
    x: dict,
    lr_raw: str,
    lr_logits: dict[str, float],
    lr_sem: str | None,
    lr_unrel_logit: float,
    off_goal_minutes: float,
    subject_changed: bool,
    config: dict,
) -> tuple[bool, str]:
    """
    Selective Phase 4D routing policy for H2/H3/H4:
    Calls frozen INT8 MiniLM only when ambiguity/change/proximity could change a decision,
    keeping routine aligned work and early irrelevant steps completely off the encoder!
    """
    if x.get("lesson_left") or x.get("planned_break"):
        return False, "skip_special_or_break"

    routing = config["routing"]
    if x.get("at_check_in"):
        return True, "check_in"

    app = x.get("app", "")
    minutes = x.get("minutes", 0.0)
    eff_dur = max(minutes, off_goal_minutes)

    # Strong drift window in browser: always verify with semantic encoder before issuing Remind!
    if is_browser(app) and eff_dur >= 20:
        return True, "browser_20m_window"

    # Proximity trigger: approaching 20m in browser — classify once so episode clock tracks true alignment!
    if routing["enable_proximity_trigger"] and is_browser(app) and eff_dur >= routing["proximity_minutes"]:
        return True, "proximity_12m"

    # Substantial subject change in browser during an active work session when lexical overlap with goal is low.
    if routing["enable_subject_change_trigger"] and subject_changed and is_browser(app):
        goal_toks = topic_tokens(x.get("goal", ""))
        top_toks = topic_tokens(x.get("topic", ""))
        if jaccard(goal_toks, top_toks) < 0.15 and len(top_toks) >= 2:
            # Check LR confidence margin: if already very sure & aligned, skip encoder.
            sorted_logits = sorted(lr_logits.values(), reverse=True)
            margin = (sorted_logits[0] - sorted_logits[1]) if len(sorted_logits) >= 2 else 99.0
            if margin < routing["uncertainty_margin_threshold"] or lr_raw in ("Remind", "Clarify") or abs(lr_unrel_logit) < 1.0:
                return True, "subject_change_uncertain"

    # Disagreement trigger: LR wants Remind/Clarify while semantic head leans aligned (or vice versa)
    if routing["enable_disagreement_trigger"]:
        if lr_raw == "Remind" and lr_sem == "aligned":
            return True, "lr_semantic_disagreement"
        if abs(lr_unrel_logit) < 0.45 and eff_dur >= 8 and is_browser(app):
            return True, "borderline_semantic_margin"

    return False, "cheap_lr_path"
