"""
E2-D Step 3: Independently switchable D1 (evidence-based episode tracker),
D2 (drift proposal: frozen_head | rule | logreg), D3 (selective router +
versioned LRU+TTL embedding cache), and common final safety wrapper.

No hidden always-on encoder calls. Zero hardcoded benchmark IDs or strings.
"""
from collections import Counter, OrderedDict, deque
from dataclasses import dataclass, field
import hashlib
import json
import math
import os
import sys
import time
from pathlib import Path

for v in ("OPENBLAS_NUM_THREADS", "OMP_NUM_THREADS", "MKL_NUM_THREADS", "RAYON_NUM_THREADS"):
    os.environ[v] = "1"

sys.path.insert(0, str(Path("tools/e1").resolve()))
sys.path.insert(0, str(Path("tools/e1_hybrid").resolve()))
sys.path.insert(0, str(Path("tools/phase4d").resolve()))
sys.path.insert(0, str(Path(".tools/mlbench").resolve()))

import numpy as np
import onnxruntime as ort
from head import Candidate, logit, obj
from core.continuity import BoundedEpisodeTracker, PendingFollowUp, clean_topic, is_browser, topic_tokens
from core.encoder import FrozenTextEncoder, jaccard
from core.policy import candidate_delivery_gate, legacy_blocked
from run_e1_hybrid import classify_semantic, is_neutral_navigation, sigmoid

E2C_DIR = Path("results/e2c")
CKPT_DIR = Path(".tools/e2-checkpoints")

D2_FEATURES = [
    "off_goal_min_scaled",
    "off_goal_ge_20",
    "p_rel_current",
    "p_rel_mean3",
    "unrel_confirmations_scaled",
    "topic_changes_scaled",
    "is_passive",
    "is_browser",
    "recovery_hold_active",
    "min_since_ping_scaled",
    "has_prior_ping",
    "missing_p_rel",
]


def short_sha(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()[:12]


class VersionedEmbeddingCache:
    """
    Bounded LRU embedding cache with monotonic elapsed-time expiry and
    explicit invalidation on encoder/head/cal/goal/permission epoch changes.
    Stores embeddings ONLY — never stores policy decisions.
    """

    def __init__(self, max_entries: int = 256, ttl_minutes: float = 180.0) -> None:
        self.max_entries = max_entries
        self.ttl_minutes = ttl_minutes
        self._cache: OrderedDict[tuple, tuple[float, list[float]]] = OrderedDict()
        self.lookups = 0
        self.hits = 0
        self.misses = 0
        self.expiries = 0
        self.evictions = 0

    def clear(self) -> None:
        self._cache.clear()

    def reset_stats(self) -> None:
        self.lookups = 0
        self.hits = 0
        self.misses = 0
        self.expiries = 0
        self.evictions = 0

    def get(self, key: tuple, now_minute: float) -> list[float] | None:
        self.lookups += 1
        entry = self._cache.get(key)
        if entry is None:
            self.misses += 1
            return None
        ts, vec = entry
        if now_minute < ts or (now_minute - ts) > self.ttl_minutes:
            del self._cache[key]
            self.expiries += 1
            self.misses += 1
            return None
        self._cache.move_to_end(key)
        self.hits += 1
        return vec

    def put(self, key: tuple, vec: list[float], now_minute: float) -> None:
        self._cache[key] = (now_minute, vec)
        self._cache.move_to_end(key)
        while len(self._cache) > self.max_entries:
            self._cache.popitem(last=False)
            self.evictions += 1

    @property
    def size(self) -> int:
        return len(self._cache)

    def to_dict(self) -> dict:
        return {
            "size": len(self._cache),
            "lookups": self.lookups,
            "hits": self.hits,
            "misses": self.misses,
            "expiries": self.expiries,
            "evictions": self.evictions,
            "hit_rate": round(self.hits / self.lookups, 4) if self.lookups else 0.0,
        }


def load_matched_encoder(tag: str, simulate_unavailable: bool = False) -> Candidate:
    """Load the exact intended ONNX graph and matched compact head for E1, C42, C17, or C73."""
    enc = Candidate(enable_cache=True, simulate_unavailable=simulate_unavailable)
    if tag == "E1":
        graph_path = Path(".tools/models/model_quint8_avx2.onnx")
        head_path = Path("results/e1/e1.json")
    else:
        graph_path = CKPT_DIR / f"{tag}-int8.onnx"
        head_path = E2C_DIR / f"{tag}-head.json"
    enc.head = obj(head_path)
    enc._tag = tag
    enc._head_sha12 = short_sha(head_path.read_bytes())
    enc._graph_path = str(graph_path.resolve())
    enc._vcache = VersionedEmbeddingCache(max_entries=256, ttl_minutes=180.0)
    if not simulate_unavailable:
        cfg = ort.SessionOptions()
        cfg.intra_op_num_threads = 2
        cfg.inter_op_num_threads = 1
        cfg.add_session_config_entry("session.intra_op.allow_spinning", "0")
        enc.session = ort.InferenceSession(str(graph_path), cfg, providers=["CPUExecutionProvider"])
        enc.simulate_unavailable = False
    enc.clear_cache()
    return enc


def embed_with_versioned_cache(
    enc: Candidate,
    text: str,
    now_minute: float,
    cal_sha12: str,
    goal_rev: int,
    perm_epoch: int,
) -> list[float] | None:
    """Embed a single text using the versioned LRU+TTL cache; falls back safely if unavailable."""
    if enc.simulate_unavailable or enc.session is None or enc.tok is None or enc.np is None:
        enc.stats.fallbacks += 1
        return None
    norm = clean_topic(text).strip().lower()
    key = (enc._tag, enc._head_sha12, cal_sha12, goal_rev, perm_epoch, norm)
    cached = enc._vcache.get(key, now_minute)
    if cached is not None:
        enc.stats.cache_lookups += 1
        enc.stats.cache_hits += 1
        return cached
    enc.stats.cache_lookups += 1
    try:
        np_ = enc.np
        enc.stats.tokenizer_calls += 1
        tokens = enc.tok.encode_batch([text])
        ids = np_.array([t.ids for t in tokens], dtype=np_.int64)
        mask = np_.array([t.attention_mask for t in tokens], dtype=np_.int64)
        seq = enc.session.run(
            None,
            {"input_ids": ids, "attention_mask": mask, "token_type_ids": np_.zeros_like(ids)},
        )[0]
        enc.stats.forward_calls += 1
        enc.stats.texts_embedded += 1
        pooled = (seq * mask[:, :, None]).sum(axis=1)
        denom = np_.maximum(np_.linalg.norm(pooled, axis=1, keepdims=True), 1e-9)
        vec = (pooled / denom)[0].tolist()
        enc._vcache.put(key, vec, now_minute)
        return vec
    except Exception:
        enc.stats.fallbacks += 1
        return None


@dataclass
class D1EpisodeState:
    goal: str = ""
    goal_rev: int = 1
    perm_epoch: int = 1
    prev_minute: float | None = None
    prev_state: str | None = None  # aligned | unrelated | uncertain | neutral | None
    prev_topic: str = ""
    prev_is_browser: bool = False
    off_goal_min: float = 0.0
    pending_review_min: float = 0.0
    recovery_hold_active: bool = False
    recovery_hold_steps: int = 0
    recovery_hold_start_min: float | None = None
    unrel_confirmations: int = 0
    topic_changes: int = 0
    episode_delivered: bool = False
    last_delivered_min: float | None = None
    delivered_count: int = 0
    pending_followup: PendingFollowUp | None = None
    recent_p_rel: deque[float] = field(default_factory=lambda: deque(maxlen=3))
    last_reason: str = "init"


class D1EpisodeTracker:
    """
    D1 evidence-based episode tracker.
    Strictly separates observed unrelated time, pending review time, recovery hold,
    and confirmed recovery. Never retroactively charges uncertain, blocked, or recovery time.
    """

    def __init__(
        self,
        max_gap_minutes: float = 45.0,
        recovery_hold_limit_steps: int = 1,
        recovery_hold_max_min: float = 5.0,
    ) -> None:
        self.max_gap_minutes = max_gap_minutes
        self.recovery_hold_limit_steps = recovery_hold_limit_steps
        self.recovery_hold_max_min = recovery_hold_max_min
        self.s = D1EpisodeState()

    def reset_for_session(self, goal: str) -> None:
        self.s = D1EpisodeState(goal=goal, goal_rev=1, perm_epoch=1)

    def check_goal_change(self, goal: str) -> bool:
        if goal != self.s.goal:
            self.s.goal = goal
            self.s.goal_rev += 1
            self._reset_drift("goal_change_reset")
            self.s.prev_minute = None
            self.s.prev_state = None
            self.s.prev_topic = ""
            self.s.pending_followup = None
            return True
        return False

    def clear_sensitive_and_stop(self, cancel_followup: bool = False, reason: str = "privacy_or_break_reset") -> None:
        self.s.perm_epoch += 1
        self._reset_drift(reason)
        self.s.prev_minute = None
        self.s.prev_state = None
        self.s.prev_topic = ""
        if cancel_followup:
            self.s.pending_followup = None

    def _reset_drift(self, reason: str) -> None:
        self.s.off_goal_min = 0.0
        self.s.pending_review_min = 0.0
        self.s.recovery_hold_active = False
        self.s.recovery_hold_steps = 0
        self.s.recovery_hold_start_min = None
        self.s.unrel_confirmations = 0
        self.s.topic_changes = 0
        self.s.episode_delivered = False
        self.s.recent_p_rel.clear()
        self.s.last_reason = reason

    def close_previous_interval(self, t: float) -> float:
        """Close [prev_minute, t] strictly using previous state only."""
        if self.s.prev_minute is None or self.s.prev_state is None:
            return 0.0
        raw_dt = t - self.s.prev_minute
        if raw_dt <= 0.0:
            self.s.last_reason = "non_positive_dt_ignored"
            return 0.0
        dt = min(raw_dt, self.max_gap_minutes)
        if raw_dt > self.max_gap_minutes:
            self.s.last_reason = f"gap_capped:{raw_dt:.1f}->{dt:.1f}"

        if self.s.prev_state == "unrelated" and not self.s.recovery_hold_active:
            self.s.off_goal_min += dt
        elif self.s.prev_state in ("uncertain", "neutral"):
            # Never charge uncertain or neutral time to off_goal_min!
            self.s.pending_review_min += dt
        elif self.s.prev_state == "aligned" and self.s.recovery_hold_active:
            # Check if pending recovery hold has expired -> confirm recovery & reset!
            elapsed_hold = t - (self.s.recovery_hold_start_min or t)
            if elapsed_hold > self.recovery_hold_max_min:
                self._reset_drift(f"recovery_hold_expired:{elapsed_hold:.1f}m")
        return dt

    def update(
        self,
        t: float,
        app: str,
        topic: str,
        sem_state: str,
        p_rel: float | None,
    ) -> str:
        """Update episode state with current verified observation at time t."""
        topic_norm = topic.strip().lower()
        subj_changed = (self.s.prev_topic != "" and topic_norm != self.s.prev_topic)

        if p_rel is not None:
            self.s.recent_p_rel.append(float(p_rel))

        if sem_state == "aligned":
            if self.recovery_hold_limit_steps > 0 and self.s.off_goal_min >= 10.0 and not self.s.recovery_hold_active:
                # Suspend accumulation & delivery while checking whether return to work is sustained
                self.s.recovery_hold_active = True
                self.s.recovery_hold_steps = 1
                self.s.recovery_hold_start_min = t
                self.s.last_reason = "recovery_hold_enter"
            elif self.s.recovery_hold_active:
                elapsed_hold = t - (self.s.recovery_hold_start_min or t)
                if self.s.recovery_hold_steps >= self.recovery_hold_limit_steps or elapsed_hold > self.recovery_hold_max_min:
                    self._reset_drift("recovery_confirmed_reset")
                else:
                    self.s.recovery_hold_steps += 1
                    self.s.last_reason = "recovery_hold_continue"
            else:
                self._reset_drift("aligned_reset")
        elif sem_state == "unrelated":
            if self.s.recovery_hold_active:
                # Returned to drift inside bounded hold: resume WITHOUT charging pending recovery interval!
                self.s.recovery_hold_active = False
                self.s.recovery_hold_steps = 0
                self.s.recovery_hold_start_min = None
                self.s.unrel_confirmations += 1
                if subj_changed:
                    self.s.topic_changes += 1
                self.s.last_reason = "resumed_after_brief_check"
            elif self.s.prev_state == "unrelated" or self.s.off_goal_min > 0.0:
                self.s.unrel_confirmations += 1
                if subj_changed:
                    self.s.topic_changes += 1
                self.s.last_reason = "continued_unrelated"
            else:
                # Fresh episode starts at 0.0 minutes (never inherits aligned time)
                self.s.off_goal_min = 0.0
                self.s.pending_review_min = 0.0
                self.s.unrel_confirmations = 1
                self.s.topic_changes = 0
                self.s.episode_delivered = False
                self.s.last_reason = "fresh_unrelated"
        else:
            # uncertain / neutral -> hold without inflating or wiping drift
            self.s.last_reason = f"hold_{sem_state}"

        self.s.prev_minute = t
        self.s.prev_state = sem_state
        self.s.prev_topic = topic_norm
        self.s.prev_is_browser = is_browser(app)
        return self.s.last_reason


def extract_d2_features(
    off_goal_min: float,
    p_rel: float | None,
    recent_p_rel: deque[float] | list[float],
    unrel_confirmations: int,
    topic_changes: int,
    is_passive: bool,
    browser: bool,
    recovery_hold_active: bool,
    min_since_ping: float | None,
) -> list[float]:
    """Interpretable observable-only numeric feature vector for D2. Zero IDs/future/gold."""
    has_p = p_rel is not None
    p_cur = float(p_rel) if has_p else 0.5
    p_mean3 = sum(recent_p_rel) / len(recent_p_rel) if recent_p_rel else p_cur
    has_ping = min_since_ping is not None
    msp = min(float(min_since_ping) / 60.0, 2.0) if has_ping else 2.0
    return [
        min(off_goal_min / 30.0, 2.0),
        float(off_goal_min >= 20.0),
        p_cur,
        p_mean3,
        min(unrel_confirmations / 4.0, 2.0),
        min(topic_changes / 4.0, 2.0),
        float(is_passive),
        float(browser),
        float(recovery_hold_active),
        msp,
        float(has_ping),
        float(not has_p),
    ]


def score_d2_logreg(model: dict, feats: list[float]) -> float:
    z = float(model["bias"]) + sum(w * x for w, x in zip(model["weights"], feats, strict=True))
    return sigmoid(z)


def safety_wrapper(
    x: dict,
    proposal: str,
    sem_state: str,
    off_goal_min: float,
    has_open_fu: bool,
    episode_delivered: bool,
    recovery_hold_active: bool,
) -> tuple[str, str]:
    """Common non-negotiable final safety wrapper for all experimental paths."""
    if proposal == "Remind":
        if recovery_hold_active:
            return "Silence", "safety_veto:recovery_hold_active"
        if episode_delivered:
            return "Silence", "safety_veto:episode_already_delivered"
        if sem_state != "unrelated":
            return "Silence", f"safety_veto:non_unrelated_sem={sem_state}"
        if off_goal_min < 20.0:
            return "Silence", f"safety_veto:off_goal_below_20m={off_goal_min:.1f}"
    return candidate_delivery_gate(x, proposal, sem_state, off_goal_min, has_open_fu)


def run_e2d_variant(
    name: str,
    sessions: list[dict],
    config: dict,
    cal: dict,
    lr_enc: FrozenTextEncoder,
    enc: Candidate,
    use_d1: bool,
    d2_mode: str,             # "frozen_head" | "rule" | "logreg"
    use_d3: bool,
    d2_model: dict | None = None,
    always_int8: bool = False,
    use_safety_wrapper: bool = True,
    d1_recovery_steps: int = 1,
    d1_recovery_max_min: float = 5.0,
    d3_review_timer_min: float = 15.0,
    d2_threshold: float | None = None,
    collect_features_for: set[str] | None = None,
) -> tuple[list[dict], dict]:
    """
    Unified E2-D runner supporting all 8 CRT combinations of (D1, D2, D3),
    plus D1+rule+D3, Full-AlwaysINT8, and wrapper-only controls.
    """
    lr_enc.stats.reset()
    enc.stats.reset()
    enc._vcache.clear()
    enc._vcache.reset_stats()

    cal_sha12 = short_sha(json.dumps(cal, sort_keys=True).encode("utf8"))

    d1 = D1EpisodeTracker(max_gap_minutes=45.0, recovery_hold_limit_steps=d1_recovery_steps, recovery_hold_max_min=d1_recovery_max_min)
    crt_t = BoundedEpisodeTracker(max_gap_minutes=45.0)

    rows: list[dict] = []
    route_counts = Counter()
    veto_counts = Counter()
    latencies: list[float] = []
    routed_latencies: list[float] = []
    cpu0 = time.process_time()
    t0_wall = time.perf_counter()

    for s in sessions:
        base_goal = s["Goal"]
        d1.reset_for_session(base_goal)
        crt_t.reset_for_session(base_goal)
        enc._vcache.clear()
        review_timer_start = 0.0
        prev_topic_norm = ""
        crt_ep_delivered = False
        crt_perm_epoch = 1

        for v in s["Steps"]:
            ts = time.perf_counter()
            t = float(v["MinuteOffset"])
            goal = v.get("GoalOverride") or base_goal
            app = v["App"]
            topic = clean_topic(v["Topic"])
            is_passive = bool(v["IsPassiveMedia"])
            is_break = bool(v["IsInPlannedBreak"])
            is_check_in = bool(v.get("AtCheckIn", False))
            media_ended = bool(v["MediaJustEnded"])
            switched_build = bool(v["SwitchedToBuilding"])
            cont_work = float(v["ContinuousWorkMinutes"])
            has_explicit_ping = "MinutesSinceReminder" in v

            # Explicit mid-session goal change invalidates affected state
            if use_d1:
                if d1.check_goal_change(goal):
                    review_timer_start = t
                d1.close_previous_interval(t)
                cur_goal_rev = d1.s.goal_rev
                cur_perm_epoch = d1.s.perm_epoch
                cur_off = d1.s.off_goal_min
                cur_last_ping = d1.s.last_delivered_min
                cur_deliv_cnt = d1.s.delivered_count
                cur_fu = d1.s.pending_followup
            else:
                if crt_t.check_goal_change(goal):
                    crt_ep_delivered = False
                    review_timer_start = t
                crt_t.close_previous_interval(t)
                cur_goal_rev = crt_t.state.goal_revision
                cur_perm_epoch = crt_perm_epoch
                cur_off = crt_t.state.off_goal_duration
                cur_last_ping = crt_t.state.last_delivered_minute
                cur_deliv_cnt = crt_t.state.delivered_count
                cur_fu = crt_t.state.pending_followup

            # Hard privacy / permission / pause gates BEFORE any cache lookup or inference
            if legacy_blocked(v):
                if v.get("IsPaused") or v.get("PrivateWindow") or v.get("ExcludedApp") or v.get("SiteDenied"):
                    if use_d1:
                        d1.clear_sensitive_and_stop(cancel_followup=bool(v.get("IsPaused")))
                    else:
                        crt_t.clear_sensitive_and_stop(cancel_followup=bool(v.get("IsPaused")))
                        crt_ep_delivered = False
                        crt_perm_epoch += 1
                    enc._vcache.clear()
                    review_timer_start = t
                elif v.get("MissingContext"):
                    if use_d1:
                        d1.s.prev_minute = None
                        d1.s.prev_state = None
                    else:
                        crt_t.state.prev_obs = None
                elif v.get("UserInput"):
                    if cur_fu is not None:
                        cur_fu.asked = True
                        cur_fu.cancelled = True
                    if use_d1:
                        d1.s.prev_minute = None
                        d1.s.prev_state = None
                    else:
                        crt_t.state.prev_obs = None
                route_counts["blocked"] += 1
                lat_ms = (time.perf_counter() - ts) * 1000.0
                latencies.append(lat_ms)
                rows.append({
                    "id": s["Id"], "minute": v["MinuteOffset"], "raw": "Silence", "proposal": "Silence",
                    "event": "Silence", "semantic": None, "mini": False, "route_reason": "blocked",
                    "gate_reason": "blocked", "off_goal_min": round(cur_off, 2),
                    "p_rel": None, "d2_prob": None, "ep_reason": "blocked", "latency_ms": round(lat_ms, 4),
                })
                continue

            if is_break:
                if use_d1:
                    d1.clear_sensitive_and_stop(cancel_followup=False, reason="planned_break_reset")
                else:
                    crt_t.clear_sensitive_and_stop(cancel_followup=False)
                    crt_ep_delivered = False
                review_timer_start = t
                prev_topic_norm = ""
                route_counts["planned_break"] += 1
                lat_ms = (time.perf_counter() - ts) * 1000.0
                latencies.append(lat_ms)
                rows.append({
                    "id": s["Id"], "minute": v["MinuteOffset"], "raw": "Silence", "proposal": "Silence",
                    "event": "Silence", "semantic": "neutral", "mini": False, "route_reason": "planned_break",
                    "gate_reason": "planned_break", "off_goal_min": 0.0,
                    "p_rel": None, "d2_prob": None, "ep_reason": "planned_break_reset", "latency_ms": round(lat_ms, 4),
                })
                continue

            if media_ended:
                if cur_fu is None or cur_fu.cancelled:
                    new_fu = PendingFollowUp(topic, t, switched_build)
                    if use_d1:
                        d1.s.pending_followup = new_fu
                    else:
                        crt_t.state.pending_followup = new_fu
                    cur_fu = new_fu
                elif switched_build:
                    cur_fu.deferred_for_coding = True

            has_open_fu = cur_fu is not None and not cur_fu.asked and not cur_fu.cancelled
            x: dict = {
                "goal": goal, "app": app, "topic": topic,
                "minutes": cur_off, "passive": is_passive, "planned_break": is_break,
                "at_check_in": is_check_in, "continuous_work_minutes": cont_work,
                "delivered_today": cur_deliv_cnt,
            }
            if v.get("QuietHours"):
                x["quiet_hours"] = True
            if media_ended:
                x.update(lesson_left=True, building_now=switched_build, seconds_since_exit=120 if is_check_in else 0)
            elif is_check_in and has_open_fu:
                x.update(lesson_left=True, building_now=switched_build, seconds_since_exit=max(120, int((t - cur_fu.exit_minute) * 60)))
            if cur_last_ping is not None:
                x["minutes_since_ping"] = t - cur_last_ping
            if has_explicit_ping:
                x["minutes_since_ping"] = v["MinutesSinceReminder"]

            # Cheap LR first (unless always_int8)
            lr_raw, lr_logits, lr_sem, lr_unrel = "Silence", {}, None, 0.0
            if not always_int8:
                res_lr = lr_enc.encode_pair_uncached_exact(goal, topic)
                tf_lr = res_lr[0] if res_lr else {}
                lr_raw, lr_logits, lr_sem, lr_unrel = lr_enc.predict_heads(x, tf_lr)

            browser = is_browser(app)
            topic_norm = topic.strip().lower()
            subj_changed = topic_norm != prev_topic_norm
            prev_topic_norm = topic_norm
            review_elapsed = t - review_timer_start

            do_route = False
            route_reason = "cheap_lr"
            if always_int8:
                do_route = True
                route_reason = "always_int8"
            elif not use_d3:
                # Original CRT routing (identical to run_e1_hybrid.py)
                if not x.get("lesson_left"):
                    if is_check_in:
                        do_route = True
                        route_reason = "check_in"
                    elif browser and cur_off >= 12:
                        do_route = True
                        route_reason = "off_goal_proximity"
                    elif browser and review_elapsed >= 20 and ((d1.s.prev_state if use_d1 else (crt_t.state.prev_obs.alignment if crt_t.state.prev_obs else None)) != "aligned"):
                        do_route = True
                        route_reason = "review_timer_20m"
                    elif browser and subj_changed:
                        g_toks, t_toks = topic_tokens(goal), topic_tokens(topic)
                        if jaccard(g_toks, t_toks) < 0.20 and len(t_toks) >= 2:
                            do_route = True
                            route_reason = "browser_new_subject_low_overlap"
            else:
                # D3 selective routing with independent bounded review timer & topic-change gating
                if not x.get("lesson_left"):
                    if is_check_in:
                        do_route = True
                        route_reason = "d3_check_in"
                    elif browser and cur_off >= 12:
                        do_route = True
                        route_reason = "d3_off_goal_proximity"
                    elif browser and review_elapsed >= d3_review_timer_min:
                        do_route = True
                        route_reason = "d3_review_timer"
                    elif browser and subj_changed:
                        g_toks, t_toks = topic_tokens(goal), topic_tokens(topic)
                        s_log = sorted(lr_logits.values(), reverse=True)
                        margin = (s_log[0] - s_log[1]) if len(s_log) >= 2 else 99.0
                        if jaccard(g_toks, t_toks) < 0.20 and len(t_toks) >= 2:
                            do_route = True
                            route_reason = "d3_subject_low_overlap"
                        elif margin < 1.2 or lr_raw in ("Remind", "Clarify"):
                            do_route = True
                            route_reason = "d3_uncertainty_or_cue"

            raw = lr_raw
            sem_state = "uncertain"
            p_rel: float | None = None
            if do_route:
                va = embed_with_versioned_cache(enc, goal, t, cal_sha12, cur_goal_rev, cur_perm_epoch)
                vb = embed_with_versioned_cache(enc, topic, t, cal_sha12, cur_goal_rev, cur_perm_epoch)
                if va is not None and vb is not None:
                    enc.stats.int8_routed_steps += 1
                    tf = {f"g{k}": val for k, val in enumerate(va)}
                    tf.update({f"t{k}": val for k, val in enumerate(vb)})
                    sim_val = sum(a * b for a, b in zip(va, vb))
                    tf["similarity"] = 3.0 * sim_val
                    raw, _, _, _ = enc.predict_heads(x, tf)
                    raw_l = logit(enc.head, x, tf)
                    sem_state, score_v, _ = classify_semantic("calibrated", goal, topic, raw_l, sim_val, cal)
                    p_rel = None if sem_state == "neutral" else float(score_v)
                else:
                    sem_state = "uncertain"
                    route_reason = "encoder_unavailable_fallback"
            else:
                if is_neutral_navigation(goal, topic):
                    sem_state = "neutral"
                else:
                    sem_state = lr_sem or "uncertain"

            route_counts[route_reason] += 1

            # Update episode clock
            if use_d1:
                ep_reason = d1.update(t, app, topic, sem_state, p_rel)
                if sem_state == "aligned" and not d1.s.recovery_hold_active:
                    review_timer_start = t
                eff_off = d1.s.off_goal_min
                ep_deliv = d1.s.episode_delivered
                rec_hold = d1.s.recovery_hold_active
                unrel_conf = d1.s.unrel_confirmations
                t_changes = d1.s.topic_changes
                rec_p = d1.s.recent_p_rel
            else:
                prev_al = crt_t.state.prev_obs.alignment if crt_t.state.prev_obs else None
                if sem_state == "aligned":
                    crt_t.update_after_classification(t, app, topic, is_passive, False, "aligned", False, None)
                    crt_ep_delivered = False
                    review_timer_start = t
                    ep_reason = "crt_aligned_reset"
                elif sem_state == "unrelated":
                    same_ep = (prev_al == "unrelated") or (prev_al == "unknown" and crt_t.state.off_goal_duration > 0)
                    crt_t.update_after_classification(t, app, topic, is_passive, False, "unrelated", same_ep, None)
                    ep_reason = "crt_unrelated"
                else:
                    crt_t.update_after_classification(t, app, topic, is_passive, False, "unknown", True, None)
                    ep_reason = f"crt_hold_{sem_state}"
                eff_off = crt_t.state.off_goal_duration
                ep_deliv = crt_ep_delivered
                rec_hold = False
                unrel_conf = 1 if sem_state == "unrelated" else 0
                t_changes = 0
                rec_p = [p_rel] if p_rel is not None else []

            # Reset review timer after a fresh verification run in D3 so timer measures time since last MiniLM check
            if use_d3 and do_route:
                review_timer_start = t

            msp = x.get("minutes_since_ping")
            d2_feats = extract_d2_features(eff_off, p_rel, rec_p, unrel_conf, t_changes, is_passive, browser, rec_hold, msp)

            # D2 drift proposal (only controls drift Remind proposals; preserves FollowUp/Clarify/SuggestBreak!)
            proposal = raw
            d2_prob: float | None = None
            if not x.get("lesson_left") and browser and not ep_deliv:
                if d2_mode == "rule":
                    if (
                        sem_state == "unrelated"
                        and eff_off >= 20.0
                        and unrel_conf >= 2
                        and not rec_hold
                        and (p_rel is not None and p_rel <= cal["t_unrelated"])
                    ):
                        proposal = "Remind"
                    elif proposal == "Remind":
                        proposal = "Silence"
                elif d2_mode == "logreg" and d2_model is not None:
                    d2_prob = score_d2_logreg(d2_model, d2_feats)
                    thr = d2_threshold if d2_threshold is not None else float(d2_model["threshold"])
                    if d2_prob >= thr and sem_state == "unrelated" and eff_off >= 20.0 and not rec_hold:
                        proposal = "Remind"
                    elif proposal == "Remind":
                        proposal = "Silence"

            x_gate = dict(x, minutes=eff_off)
            if use_safety_wrapper:
                event, gate_reason = safety_wrapper(x_gate, proposal, sem_state, eff_off, has_open_fu, ep_deliv, rec_hold)
            else:
                if proposal == "Remind" and (sem_state != "unrelated" or eff_off < 20.0 or ep_deliv):
                    event, gate_reason = "Silence", f"affirmative_veto:sem={sem_state},off={eff_off:.1f}"
                else:
                    event, gate_reason = candidate_delivery_gate(x_gate, proposal, sem_state, eff_off, has_open_fu)

            if "veto" in gate_reason or "suppressed" in gate_reason:
                veto_counts[gate_reason.split(":")[0]] += 1

            # Track changes to REAL delivery only!
            if event not in ("Silence", "Defer"):
                if use_d1:
                    d1.s.last_delivered_min = t
                    d1.s.delivered_count += 1
                    if event == "Remind":
                        d1.s.episode_delivered = True
                    if event == "FollowUp" and d1.s.pending_followup is not None:
                        d1.s.pending_followup.asked = True
                else:
                    crt_t.state.last_delivered_minute = t
                    crt_t.state.delivered_count += 1
                    if event == "Remind":
                        crt_ep_delivered = True
                    if event == "FollowUp" and crt_t.state.pending_followup is not None:
                        crt_t.state.pending_followup.asked = True

            lat_ms = (time.perf_counter() - ts) * 1000.0
            latencies.append(lat_ms)
            if do_route:
                routed_latencies.append(lat_ms)

            rec = {
                "id": s["Id"], "minute": v["MinuteOffset"], "raw": raw, "proposal": proposal,
                "event": event, "semantic": sem_state, "mini": do_route, "route_reason": route_reason,
                "gate_reason": gate_reason, "off_goal_min": round(eff_off, 2),
                "p_rel": round(p_rel, 4) if p_rel is not None else None,
                "d2_prob": round(d2_prob, 4) if d2_prob is not None else None,
                "ep_reason": ep_reason, "latency_ms": round(lat_ms, 4),
            }
            if collect_features_for is not None and s["Id"] in collect_features_for:
                rec["d2_features"] = d2_feats
            rows.append(rec)

    cpu_s = time.process_time() - cpu0
    wall_s = time.perf_counter() - t0_wall
    sl = sorted(latencies)
    rl = sorted(routed_latencies)
    n = len(sl)
    rn = len(rl)
    stats = {
        "variant": name,
        "steps": n,
        "wall_s": round(wall_s, 4),
        "cpu_s": round(cpu_s, 4),
        "p50_ms": round(sl[n // 2], 4) if n else 0.0,
        "p95_ms": round(sl[min(n - 1, int(0.95 * n))], 4) if n else 0.0,
        "p99_ms": round(sl[min(n - 1, int(0.99 * n))], 4) if n else 0.0,
        "worst_ms": round(sl[-1], 4) if n else 0.0,
        "routed_p50_ms": round(rl[rn // 2], 4) if rn else 0.0,
        "routed_p95_ms": round(rl[min(rn - 1, int(0.95 * rn))], 4) if rn else 0.0,
        "routed_p99_ms": round(rl[min(rn - 1, int(0.99 * rn))], 4) if rn else 0.0,
        "routed_worst_ms": round(rl[-1], 4) if rn else 0.0,
        "int8_stats": enc.stats.to_dict(),
        "cache_stats": enc._vcache.to_dict(),
        "route_counts": dict(route_counts),
        "veto_counts": dict(veto_counts),
    }
    return rows, stats
