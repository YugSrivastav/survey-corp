from collections import deque
from dataclasses import dataclass, field
from typing import Callable

from .encoder import cosine_sim, jaccard, topic_tokens

BROWSERS = {"Chrome", "Edge", "Firefox", "Brave"}


def clean_topic(raw: str) -> str:
    t = raw.strip()
    if t.startswith("YouTube - "):
        t = t[len("YouTube - "):]
    return t.strip()


def is_browser(app: str) -> bool:
    return app in BROWSERS


@dataclass
class PrevObservation:
    minute: float
    app: str
    topic: str
    tokens: set[str]
    is_passive: bool
    is_planned_break: bool
    alignment: str  # "aligned" | "unrelated" | "unknown"
    is_browser: bool
    embedding: list[float] | None = None


@dataclass
class PendingFollowUp:
    lesson_topic: str
    exit_minute: float
    deferred_for_coding: bool = False
    asked: bool = False
    cancelled: bool = False


@dataclass
class EpisodeState:
    goal: str = ""
    goal_revision: int = 0
    last_minute: float | None = None
    prev_obs: PrevObservation | None = None
    factual_foreground_minutes: float = 0.0
    subject_duration: float = 0.0
    off_goal_duration: float = 0.0
    episode_start_minute: float | None = None
    anchor_topic: str | None = None
    anchor_tokens: set[str] = field(default_factory=set)
    anchor_embedding: list[float] | None = None
    recent_topics: deque[str] = field(default_factory=lambda: deque(maxlen=4))
    last_delivered_minute: float | None = None
    delivered_count: int = 0
    pending_followup: PendingFollowUp | None = None
    last_cue_reason: str = ""


class BoundedEpisodeTracker:
    """
    Phase 4D bounded episode tracker.
    Maintains THREE strictly separate clocks:
      1. factual_foreground_minutes (never altered by topic or alignment guesses)
      2. subject_duration (resets on genuine topic change; NEVER inherits previous topic's elapsed time)
      3. off_goal_duration (accumulates supported off-goal diversion across Chrome<->Edge and
         video<->text switches; resets on genuine aligned work, planned rest, or pause/privacy boundary)
    """

    def __init__(
        self,
        max_gap_minutes: float = 45.0,
        continuity_sim_low: float = 0.25,
        continuity_sim_high: float = 0.50,
    ) -> None:
        self.max_gap_minutes = max_gap_minutes
        self.continuity_sim_low = continuity_sim_low
        self.continuity_sim_high = continuity_sim_high
        self.state = EpisodeState()

    def reset_for_session(self, goal: str) -> None:
        self.state = EpisodeState(goal=goal, goal_revision=1)

    def check_goal_change(self, goal: str) -> bool:
        if goal != self.state.goal:
            self.state.goal = goal
            self.state.goal_revision += 1
            self.state.off_goal_duration = 0.0
            self.state.subject_duration = 0.0
            self.state.episode_start_minute = None
            self.state.anchor_topic = None
            self.state.anchor_tokens.clear()
            self.state.anchor_embedding = None
            self.state.recent_topics.clear()
            self.state.pending_followup = None
            self.state.prev_obs = None
            return True
        return False

    def clear_sensitive_and_stop(self, cancel_followup: bool = False) -> None:
        self.state.prev_obs = None
        self.state.subject_duration = 0.0
        self.state.off_goal_duration = 0.0
        self.state.episode_start_minute = None
        self.state.anchor_topic = None
        self.state.anchor_tokens.clear()
        self.state.anchor_embedding = None
        self.state.recent_topics.clear()
        if cancel_followup:
            self.state.pending_followup = None

    def close_previous_interval(self, t: float) -> float:
        """
        Close [prev_obs.minute, t] using ONLY evidence known at prev_obs.minute.
        Returns factual elapsed dt attributed (0.0 for repeated timestamps or after missing context).
        """
        prev = self.state.prev_obs
        if prev is None:
            return 0.0
        raw_dt = t - prev.minute
        if raw_dt <= 0.0:
            # Repeated or out-of-order timestamp: never double-count or go negative!
            return 0.0
        dt = min(raw_dt, self.max_gap_minutes)
        if prev.is_planned_break:
            return 0.0

        self.state.factual_foreground_minutes += dt
        if prev.alignment == "unrelated":
            self.state.off_goal_duration += dt
        elif prev.alignment == "aligned":
            # Genuine return to aligned work ends any active drift episode.
            self.state.off_goal_duration = 0.0
            self.state.episode_start_minute = None
            self.state.anchor_topic = None
            self.state.anchor_tokens.clear()
            self.state.anchor_embedding = None
        # Note: alignment == "unknown" holds off_goal_duration without inflating or wiping it!
        self.state.subject_duration += dt
        return dt

    def is_same_subject(
        self,
        new_topic: str,
        new_tokens: set[str],
        embed_fn: Callable[[str], list[float] | None] | None = None,
        allow_embedding: bool = False,
    ) -> tuple[bool, str, list[float] | None]:
        """
        Determine whether new_topic continues the preceding subject (cheap tokens first,
        optional frozen INT8 vector check comparing to BOTH previous and anchor subject
        to avoid chaining weak similarities forever!).
        """
        prev = self.state.prev_obs
        if prev is None:
            return False, "no_prev", None

        if new_topic.lower() == prev.topic.lower() and len(new_topic) > 0:
            return True, "exact_topic", prev.embedding

        tok_sim = jaccard(new_tokens, prev.tokens)
        anchor_tok_sim = jaccard(new_tokens, self.state.anchor_tokens)
        if tok_sim >= 0.34 or (len(new_tokens & prev.tokens) >= 2 and anchor_tok_sim >= 0.2):
            return True, f"token_overlap:{tok_sim:.2f}", None

        if not allow_embedding or embed_fn is None or not new_topic or not prev.topic:
            return False, f"token_disjoint:{tok_sim:.2f}", None

        # Only call encoder when lexical similarity is in the ambiguous zone or cross-app check.
        new_emb = embed_fn(new_topic)
        prev_emb = prev.embedding or embed_fn(prev.topic)
        if new_emb is None or prev_emb is None:
            return False, "embed_unavailable", None

        sim_prev = cosine_sim(new_emb, prev_emb)
        sim_anchor = cosine_sim(new_emb, self.state.anchor_embedding) if self.state.anchor_embedding else sim_prev
        if sim_prev >= self.continuity_sim_high and sim_anchor >= self.continuity_sim_low:
            return True, f"embed_cont:{sim_prev:.2f}/{sim_anchor:.2f}", new_emb
        return False, f"embed_shift:{sim_prev:.2f}/{sim_anchor:.2f}", new_emb

    def update_after_classification(
        self,
        t: float,
        app: str,
        topic: str,
        is_passive: bool,
        is_planned_break: bool,
        alignment: str,
        same_subject: bool,
        new_emb: list[float] | None,
    ) -> dict:
        """
        Update episode clocks using the newly classified observation at t.
        Never attributes [t_prev, t] to a brand-new topic.
        """
        prev = self.state.prev_obs
        tokens = topic_tokens(topic)
        browser = is_browser(app)

        if is_planned_break:
            # Protected rest resets drift clock so entertainment after rest starts fresh!
            self.clear_sensitive_and_stop(cancel_followup=False)
            self.state.last_minute = t
            return {
                "subject_changed": True,
                "episode_continued": False,
                "subject_minutes": 0.0,
                "off_goal_minutes": 0.0,
                "factual_foreground_minutes": round(self.state.factual_foreground_minutes, 3),
                "reason": "planned_break_reset",
            }

        subject_changed = not same_subject
        if subject_changed:
            self.state.subject_duration = 0.0

        episode_continued = False
        reason = "new_state"

        if alignment == "aligned":
            # Genuine return to aligned work terminates drift!
            self.state.off_goal_duration = 0.0
            self.state.episode_start_minute = None
            self.state.anchor_topic = topic
            self.state.anchor_tokens = set(tokens)
            self.state.anchor_embedding = new_emb
            self.state.recent_topics.clear()
            self.state.recent_topics.append(topic)
            reason = "aligned_reset"
        elif alignment == "unrelated":
            if prev is not None and prev.alignment == "unrelated":
                # Keep one continuous off-goal diversion across Chrome<->Edge and video<->text!
                # (Already accrued [prev.minute, t] to off_goal_duration in close_previous_interval!)
                episode_continued = True
                self.state.recent_topics.append(topic)
                reason = "continued_unrelated_episode" if (browser and prev.is_browser) else "continued_unrelated"
            elif prev is not None and prev.alignment == "unknown" and self.state.off_goal_duration > 0 and same_subject:
                episode_continued = True
                self.state.recent_topics.append(topic)
                reason = "resumed_same_unrelated_subject"
            else:
                # Fresh off-goal episode starts at t (0.0 minutes so far — NEVER inherits previous aligned time!).
                self.state.off_goal_duration = 0.0
                self.state.episode_start_minute = t
                self.state.anchor_topic = topic
                self.state.anchor_tokens = set(tokens)
                self.state.anchor_embedding = new_emb
                self.state.recent_topics.clear()
                self.state.recent_topics.append(topic)
                reason = "fresh_unrelated_episode"
        else:
            # Unknown alignment: do NOT start a drift clock and do NOT leak previous aligned time as drift.
            if not same_subject:
                self.state.anchor_topic = topic
                self.state.anchor_tokens = set(tokens)
                self.state.anchor_embedding = new_emb
            reason = "unknown_hold"

        self.state.prev_obs = PrevObservation(
            minute=t,
            app=app,
            topic=topic,
            tokens=tokens,
            is_passive=is_passive,
            is_planned_break=is_planned_break,
            alignment=alignment,
            is_browser=browser,
            embedding=new_emb,
        )
        self.state.last_minute = t

        return {
            "subject_changed": subject_changed,
            "episode_continued": episode_continued,
            "subject_minutes": round(self.state.subject_duration, 3),
            "off_goal_minutes": round(self.state.off_goal_duration, 3),
            "factual_foreground_minutes": round(self.state.factual_foreground_minutes, 3),
            "reason": reason,
        }
