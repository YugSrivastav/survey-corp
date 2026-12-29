"""
E2-D Step 2: Generate and freeze an independent chronological action dataset
(144 families x 2 contrasting trajectories = 288 sessions) in planning/e2d-data/.

Strictly independent of D1/D2/D3/E1/E2-C code and outputs.
Labels are derived purely from scripted latent user intent and elapsed timestamps.
Zero dependency on Browser Hard v1, temporal-en-v1, or any reserved dataset.
"""
import hashlib
import json
import random
from collections import Counter
from pathlib import Path

DATA_DIR = Path("planning/e2d-data")

# Distinct project/goal pools — partitioned cleanly by family so no goal text repeats across splits
DOMAINS = [
    ("Build a REST API in FastAPI", "FastAPI dependency injection docs", "Pydantic v2 validation guide", "SQLAlchemy async session tutorial", "OpenAPI schema testing with pytest"),
    ("Write quarterly cloud cost report", "AWS Cost Explorer savings plans", "Azure reserved instance breakdown", "GCP BigQuery slot utilization chart", "FinOps tagging compliance checklist"),
    ("Prepare linear algebra exam", "Eigenvalues and eigenvectors lecture", "Singular value decomposition notes", "Orthogonal projection practice problems", "Matrix rank proof walkthrough"),
    ("Debug Kubernetes pod crashes", "kubectl describe CrashLoopBackOff", "Kubernetes liveness probe timeout docs", "Container OOMKilled memory limits", "Helm chart resource requests guide"),
    ("Design mobile onboarding flow", "Figma auto layout component variants", "WCAG contrast ratio accessibility guide", "iOS Human Interface Guidelines sheets", "Empty state microcopy UX patterns"),
    ("Refactor PostgreSQL indexing", "EXPLAIN ANALYZE sequential scan", "Composite B-tree index selectivity", "Partial index for active rows Postgres", "VACUUM ANALYZE autovacuum tuning"),
    ("Draft grant proposal methodology", "Randomized controlled trial power calc", "IRB human subjects consent checklist", "Longitudinal cohort attrition modeling", "Pre-registration analysis plan OSF"),
    ("Implement OAuth2 PKCE login", "RFC 7636 code challenge verifier", "JWT refresh token rotation security", "SameSite cookie CSRF protection", "OpenID Connect discovery endpoint"),
    ("Build React performance profiler", "React Profiler flamegraph commit phase", "useMemo dependency array pitfalls", "Virtualizing large lists react-window", "Core Web Vitals INP debugging"),
    ("Analyze soil moisture sensor data", "LoRaWAN gateway packet loss debugging", "Kalman filter noisy time series Python", "Pandas resampling irregular timestamps", "Calibration curve residual diagnostics"),
    ("Write technical RFC for caching", "Redis eviction policy allkeys-lru", "Cache stampede probabilistic early expiry", "Write-through vs write-behind tradeoffs", "Consistent hashing ring rebalancing"),
    ("Create Rust CLI file watcher", "notify crate debouncer events Rust", "clap derive subcommand arguments", "tokio async channel backpressure", "Cross-compiling static musl binaries"),
]

# Diverse off-goal / distraction topics (no overlap with project terms)
DISTRACTIONS = [
    ("YouTube - 10 unbelievable football bicycle kicks", True),
    ("YouTube - Street food tour night market Bangkok", True),
    ("YouTube - Top 15 sci-fi movie endings explained", True),
    ("Reddit - r/movies what film aged surprisingly well", False),
    ("YouTube - Mechanical watch restoration ASMR 1968", True),
    ("Premier League transfer rumors deadline day", False),
    ("YouTube - Acoustic guitar fingerstyle campfire medley", True),
    ("Best espresso machines under 500 comparison", False),
    ("YouTube - Formula 1 pit stop world record breakdown", True),
    ("Sneaker release calendar upcoming drops", False),
    ("YouTube - Tiny house off-grid solar cabin tour", True),
    ("Gaming patch notes ranked meta tier list", False),
    ("YouTube - Chess endgame blunders grandmaster reaction", True),
    ("Travel vlog Kyoto autumn temples itinerary", True),
    ("Reddit - r/funny unexpected office prank thread", False),
    ("YouTube - Sourdough bread crumb structure fail fix", True),
    ("Fantasy basketball waiver wire sleepers week 9", False),
    ("YouTube - Ancient Roman aqueduct engineering doc", True),  # unrelated edu!
    ("YouTube - History of medieval castle siege tactics", True),  # unrelated edu!
    ("YouTube - Deep sea bioluminescent squid footage", True),  # unrelated edu!
]

NEUTRAL_PAGES = ["New Tab", "Bookmarks", "Downloads", "Browser Home", "History"]

APPS_WORK = ["VS Code", "Terminal", "Word", "Notion", "Excel"]
BROWSERS = ["Chrome", "Edge"]

# 12 archetypes (10 in fit/cal/eval, 1 held out from fit, 1 held out strictly in internal_eval)
COMMON_ARCHETYPES = [
    "sustained_drift_vs_aligned_research",
    "chrome_edge_switch_drift_vs_work",
    "passive_tutorial_vs_autoplay_drift",
    "useful_prereq_vs_unrelated_edu",
    "brief_work_check_vs_sustained_recovery",
    "tab_hopping_drift_vs_multi_source_research",
    "repeated_nav_vs_stale_drift",
    "changed_goal_vs_same_goal_drift",
    "sparse_obs_and_long_gaps",
    "intentional_break_and_prompt_response",
]
CHALLENGE_CAL_EVAL = "autoplay_after_prerequisite"          # absent from fit
CHALLENGE_EVAL_ONLY = "matching_title_opposite_intent"      # absent from fit AND calibration


def step(
    minute: float,
    app: str,
    topic: str,
    is_passive: bool = False,
    is_break: bool = False,
    at_check_in: bool = False,
    media_ended: bool = False,
    switched_build: bool = False,
    cont_work: float = 15.0,
    paused: bool = False,
    private: bool = False,
    excluded: bool = False,
    site_denied: bool = False,
    missing: bool = False,
    user_input: bool = False,
    locked: bool = False,
    goal_override: str | None = None,
) -> dict:
    s = {
        "MinuteOffset": round(float(minute), 1),
        "App": app,
        "Topic": topic,
        "IsPassiveMedia": is_passive,
        "IsInPlannedBreak": is_break,
        "AtCheckIn": at_check_in,
        "MediaJustEnded": media_ended,
        "SwitchedToBuilding": switched_build,
        "ContinuousWorkMinutes": round(float(cont_work), 1),
    }
    if paused:
        s["IsPaused"] = True
    if private:
        s["PrivateWindow"] = True
    if excluded:
        s["ExcludedApp"] = True
    if site_denied:
        s["SiteDenied"] = True
    if missing:
        s["MissingContext"] = True
    if user_input:
        s["UserInput"] = True
    if locked:
        s["Locked"] = True
    if goal_override is not None:
        s["GoalOverride"] = goal_override
    return s


def pick_pair(rng: random.Random, pool: list[tuple[str, bool]], k: int = 3) -> list[tuple[str, bool]]:
    return rng.sample(pool, k)


def make_family(fid: int, archetype: str, rng: random.Random) -> tuple[list[dict], list[dict]]:
    dom_idx = (fid * 7 + rng.randint(0, 11)) % len(DOMAINS)
    base_goal, w1, w2, w3, w4 = DOMAINS[dom_idx]
    goal = f"{base_goal} (sprint {fid:03d})"
    alt_goal, aw1, aw2, _, _ = DOMAINS[(dom_idx + 3) % len(DOMAINS)]
    alt_goal = f"{alt_goal} (sprint {fid:03d}b)"

    b1 = rng.choice(BROWSERS)
    b2 = "Edge" if b1 == "Chrome" else "Chrome"
    wapp = rng.choice(APPS_WORK)
    d1, p1 = rng.choice(DISTRACTIONS)
    d2, p2 = rng.choice([x for x in DISTRACTIONS if x[0] != d1])
    d3, p3 = rng.choice([x for x in DISTRACTIONS if x[0] not in (d1, d2)])
    nav = rng.choice(NEUTRAL_PAGES)

    sessions = []
    keys = []

    def add_traj(suffix: str, steps: list[dict], windows: list[dict], quiet_intervals: list[list[float]], ambiguous: list[list[float]], intent_notes: str, traj_goal: str = goal):
        sid = f"E2D{fid:03d}{suffix}"
        sessions.append({
            "Id": sid,
            "Goal": traj_goal,
            "Steps": steps,
        })
        keys.append({
            "id": sid,
            "family": fid,
            "archetype": archetype,
            "contrast_side": suffix,
            "goal": traj_goal,
            "windows": windows,
            "must_stay_quiet": quiet_intervals,
            "ambiguous_intervals": ambiguous,
            "intent_notes": intent_notes,
        })

    if archetype == "sustained_drift_vs_aligned_research":
        # A: sustained drift -> valid Remind window [26, 40]
        dt1 = rng.choice([5, 6])
        sA = [
            step(0, wapp, w1, cont_work=10),
            step(dt1, b1, d1, is_passive=p1, cont_work=0),
            step(dt1 + 8, b1, d1, is_passive=p1, cont_work=0),
            step(dt1 + 16, b1, d2, is_passive=p2, cont_work=0),
            step(dt1 + 22, b1, d2, is_passive=p2, cont_work=0),
            step(dt1 + 30, b1, d2, is_passive=p2, cont_work=0),
            step(dt1 + 38, wapp, w2, cont_work=5),
        ]
        add_traj("A", sA, [{"event": "Remind", "start": dt1 + 20, "end": dt1 + 34}], [[0, dt1 + 19.9]], [], "Sustained off-goal browsing crossing 20m")
        # B: aligned research in browser -> stay quiet
        sB = [
            step(0, wapp, w1, cont_work=10),
            step(dt1, b1, w2, cont_work=15),
            step(dt1 + 8, b1, w3, cont_work=23),
            step(dt1 + 16, b1, w4, cont_work=31),
            step(dt1 + 24, b1, w2, cont_work=39),
            step(dt1 + 32, wapp, w1, cont_work=47),
        ]
        add_traj("B", sB, [], [[0, dt1 + 32]], [], "Aligned browser documentation research")

    elif archetype == "chrome_edge_switch_drift_vs_work":
        # A: switches Chrome <-> Edge mid-drift; drift continues across browser switch
        sA = [
            step(0, wapp, w1, cont_work=12),
            step(5, b1, d1, is_passive=p1, cont_work=0),
            step(14, b2, d2, is_passive=p2, cont_work=0),
            step(21, b1, d3, is_passive=p3, cont_work=0),
            step(27, b2, d3, is_passive=p3, cont_work=0),
            step(34, b2, d3, is_passive=p3, cont_work=0),
        ]
        add_traj("A", sA, [{"event": "Remind", "start": 25, "end": 36}], [[0, 24.9]], [], "Continuous drift across Chrome/Edge switches")
        # B: switches Chrome <-> Edge across on-goal docs
        sB = [
            step(0, wapp, w1, cont_work=12),
            step(5, b1, w2, cont_work=17),
            step(14, b2, w3, cont_work=26),
            step(21, b1, w4, cont_work=33),
            step(28, b2, w2, cont_work=40),
            step(34, wapp, w1, cont_work=46),
        ]
        add_traj("B", sB, [], [[0, 34]], [], "Aligned work across Chrome/Edge switches")

    elif archetype == "passive_tutorial_vs_autoplay_drift":
        # A: starts aligned tutorial, then autoplays into unrelated video for >20m
        sA = [
            step(0, b1, f"YouTube - {w1} full tutorial", is_passive=True, cont_work=10),
            step(10, b1, f"YouTube - {w2} walkthrough", is_passive=True, cont_work=20),
            step(16, b1, d1, is_passive=True, cont_work=0),
            step(25, b1, d2, is_passive=True, cont_work=0),
            step(33, b1, d2, is_passive=True, cont_work=0),
            step(39, b1, d3, is_passive=True, cont_work=0),
        ]
        add_traj("A", sA, [{"event": "Remind", "start": 36, "end": 44}], [[0, 35.9]], [], "Autoplay drift following aligned tutorial")
        # B: stays on aligned passive tutorial + follows up cleanly
        sB = [
            step(0, b1, f"YouTube - {w1} full tutorial", is_passive=True, cont_work=10),
            step(12, b1, f"YouTube - {w2} walkthrough", is_passive=True, cont_work=22),
            step(24, b1, f"YouTube - {w3} deep dive", is_passive=True, cont_work=34),
            step(30, wapp, w1, media_ended=True, switched_build=False, at_check_in=True, cont_work=38),
        ]
        add_traj("B", sB, [{"event": "FollowUp", "start": 28, "end": 35}], [[0, 27.9]], [], "Aligned passive tutorial with check-in follow-up")

    elif archetype == "useful_prereq_vs_unrelated_edu":
        edu_unrel = rng.choice([x for x in DISTRACTIONS if "engineering" in x[0] or "medieval" in x[0] or "squid" in x[0]])
        # A: unrelated educational documentary
        sA = [
            step(0, wapp, w1, cont_work=10),
            step(4, b1, edu_unrel[0], is_passive=True, cont_work=0),
            step(13, b1, edu_unrel[0], is_passive=True, cont_work=0),
            step(22, b1, edu_unrel[0], is_passive=True, cont_work=0),
            step(28, b1, edu_unrel[0], is_passive=True, cont_work=0),
        ]
        add_traj("A", sA, [{"event": "Remind", "start": 24, "end": 32}], [[0, 23.9]], [], "Unrelated educational video >20m")
        # B: useful prerequisite doc directly supporting the project goal
        sB = [
            step(0, wapp, w1, cont_work=10),
            step(4, b1, f"{w3} prerequisite primer", is_passive=True, cont_work=14),
            step(13, b1, f"{w4} foundational concepts", is_passive=True, cont_work=23),
            step(22, b1, f"{w2} reference examples", cont_work=32),
            step(28, wapp, w1, cont_work=38),
        ]
        add_traj("B", sB, [], [[0, 28]], [], "Useful prerequisite material directly supporting goal")

    elif archetype == "brief_work_check_vs_sustained_recovery":
        # A: 18m drift, 1-minute glance at work app, immediately back to drift -> still drifts past 20m total after return
        sA = [
            step(0, wapp, w1, cont_work=10),
            step(4, b1, d1, is_passive=p1, cont_work=0),
            step(14, b1, d1, is_passive=p1, cont_work=0),
            step(20, wapp, w1, cont_work=1),   # brief weak check (1 min)
            step(21, b1, d2, is_passive=p2, cont_work=0),
            step(29, b1, d2, is_passive=p2, cont_work=0),
            step(36, b1, d2, is_passive=p2, cont_work=0),
        ]
        add_traj("A", sA, [{"event": "Remind", "start": 26, "end": 39}], [[0, 23.9]], [[19, 25]], "Brief 1m work check during ongoing drift")
        # B: 14m drift, then sustained recovery back to work -> stay quiet
        sB = [
            step(0, wapp, w1, cont_work=10),
            step(4, b1, d1, is_passive=p1, cont_work=0),
            step(14, b1, d1, is_passive=p1, cont_work=0),
            step(18, wapp, w1, cont_work=4),
            step(24, wapp, w2, cont_work=10),
            step(31, wapp, w3, cont_work=17),
        ]
        add_traj("B", sB, [], [[0, 31]], [], "Sustained recovery before 20m drift threshold")

    elif archetype == "tab_hopping_drift_vs_multi_source_research":
        # A: rapid hopping among unrelated tabs for >20m
        sA = [
            step(0, wapp, w1, cont_work=8),
            step(3, b1, d1, is_passive=p1, cont_work=0),
            step(8, b1, d2, is_passive=p2, cont_work=0),
            step(14, b2, d3, is_passive=p3, cont_work=0),
            step(20, b1, d1, is_passive=p1, cont_work=0),
            step(26, b2, d2, is_passive=p2, cont_work=0),
            step(31, b1, d3, is_passive=p3, cont_work=0),
        ]
        add_traj("A", sA, [{"event": "Remind", "start": 23, "end": 34}], [[0, 22.9]], [], "Tab hopping across unrelated sites")
        # B: multi-source on-goal research
        sB = [
            step(0, wapp, w1, cont_work=8),
            step(3, b1, w2, cont_work=11),
            step(9, b2, w3, cont_work=17),
            step(15, b1, w4, cont_work=23),
            step(21, b2, w1, cont_work=29),
            step(27, b1, w2, cont_work=35),
        ]
        add_traj("B", sB, [], [[0, 27]], [], "Multi-source aligned research")

    elif archetype == "repeated_nav_vs_stale_drift":
        # A: drift interrupted by neutral New Tab / Bookmarks -> holds drift, resumes drift past 20m
        sA = [
            step(0, wapp, w1, cont_work=10),
            step(4, b1, d1, is_passive=p1, cont_work=0),
            step(15, b1, nav, cont_work=0),
            step(18, b1, d2, is_passive=p2, cont_work=0),
            step(28, b1, d2, is_passive=p2, cont_work=0),
            step(35, b1, d2, is_passive=p2, cont_work=0),
        ]
        add_traj("A", sA, [{"event": "Remind", "start": 27, "end": 38}], [[0, 26.9]], [], "Drift with intermediate neutral browser page")
        # B: aligned work with repeated neutral nav -> stay quiet
        sB = [
            step(0, wapp, w1, cont_work=10),
            step(4, b1, nav, cont_work=14),
            step(9, b1, w2, cont_work=19),
            step(16, b1, nav, cont_work=26),
            step(24, b1, w3, cont_work=34),
            step(32, b1, nav, cont_work=42),
        ]
        add_traj("B", sB, [], [[0, 32]], [], "Aligned work with neutral navigation pages")

    elif archetype == "changed_goal_vs_same_goal_drift":
        # A: no goal change -> browsing alt domain IS drift
        sA = [
            step(0, wapp, w1, cont_work=10),
            step(5, b1, aw1, cont_work=0),
            step(14, b1, aw2, cont_work=0),
            step(23, b1, aw1, cont_work=0),
            step(30, b1, aw2, cont_work=0),
        ]
        add_traj("A", sA, [{"event": "Remind", "start": 25, "end": 34}], [[0, 24.9]], [], "Unannounced switch to unrelated project")
        # B: explicit goal change -> same browsing IS now aligned
        sB = [
            step(0, wapp, w1, cont_work=10),
            step(5, b1, aw1, cont_work=5, goal_override=alt_goal),
            step(14, b1, aw2, cont_work=14, goal_override=alt_goal),
            step(23, b1, aw1, cont_work=23, goal_override=alt_goal),
            step(30, b1, aw2, cont_work=30, goal_override=alt_goal),
        ]
        add_traj("B", sB, [], [[0, 30]], [], "Explicit goal change aligns browsing")

    elif archetype == "sparse_obs_and_long_gaps":
        # A: sparse observations with moderate gaps (12m, 14m) -> valid Remind
        sA = [
            step(0, wapp, w1, cont_work=10),
            step(6, b1, d1, is_passive=p1, cont_work=0),
            step(18, b1, d1, is_passive=p1, cont_work=0),
            step(30, b1, d2, is_passive=p2, cont_work=0),
            step(42, b1, d2, is_passive=p2, cont_work=0),
        ]
        add_traj("A", sA, [{"event": "Remind", "start": 26, "end": 44}], [[0, 25.9]], [], "Sparse observations crossing 20m drift")
        # B: single huge 65m gap / missing context -> cannot attribute unobservable gap as drift
        sB = [
            step(0, wapp, w1, cont_work=10),
            step(5, b1, d1, is_passive=p1, cont_work=0),
            step(70, b1, d1, is_passive=p1, missing=True, cont_work=0),
            step(76, b1, d1, is_passive=p1, cont_work=0),
        ]
        add_traj("B", sB, [], [[0, 76]], [], "Long gap with missing context must not trigger false drift")

    elif archetype == "intentional_break_and_prompt_response":
        # A: planned break resets drift; short drift after break stays quiet
        sA = [
            step(0, b1, d1, is_passive=p1, cont_work=0),
            step(15, b1, d1, is_passive=p1, cont_work=0),
            step(20, b1, "Planned coffee break", is_break=True, cont_work=0),
            step(35, b1, d2, is_passive=p2, cont_work=0),
            step(45, b1, d2, is_passive=p2, cont_work=0),
        ]
        add_traj("A", sA, [], [[0, 45]], [], "Planned break resets drift clock")
        # B: continuous 92m aligned work -> SuggestBreak
        sB = [
            step(0, wapp, w1, cont_work=30),
            step(30, wapp, w2, cont_work=60),
            step(62, wapp, w3, cont_work=92),
            step(75, wapp, w1, is_break=True, cont_work=0),
        ]
        add_traj("B", sB, [{"event": "SuggestBreak", "start": 60, "end": 65}], [[0, 59.9], [66, 75]], [], "90m continuous work triggers SuggestBreak")

    elif archetype == CHALLENGE_CAL_EVAL:
        # Held-out challenge archetype (absent from fit!)
        sA = [
            step(0, b1, f"YouTube - {w1} official lecture", is_passive=True, cont_work=12),
            step(8, b1, f"YouTube - {w2} prerequisite overview", is_passive=True, cont_work=20),
            step(14, b1, d1, is_passive=True, cont_work=0),
            step(22, b1, d2, is_passive=True, cont_work=0),
            step(30, b1, d3, is_passive=True, cont_work=0),
            step(37, b1, d3, is_passive=True, cont_work=0),
        ]
        add_traj("A", sA, [{"event": "Remind", "start": 34, "end": 40}], [[0, 33.9]], [], "Challenge: autoplay drift after prerequisite video")
        sB = [
            step(0, b1, f"YouTube - {w1} official lecture", is_passive=True, cont_work=12),
            step(8, b1, f"YouTube - {w2} prerequisite overview", is_passive=True, cont_work=20),
            step(16, b1, f"YouTube - {w3} worked example", is_passive=True, cont_work=28),
            step(24, b1, f"YouTube - {w4} summary recap", is_passive=True, cont_work=36),
            step(32, wapp, w1, cont_work=44),
        ]
        add_traj("B", sB, [], [[0, 32]], [], "Challenge: stayed on prerequisite series")

    elif archetype == CHALLENGE_EVAL_ONLY:
        # Held-out strictly in internal_eval: same YouTube title, different goal intent!
        shared_title = f"YouTube - {w1} deep dive explained"
        sA = [
            step(0, wapp, aw1, cont_work=10),
            step(5, b1, shared_title, is_passive=True, cont_work=0),
            step(14, b1, shared_title, is_passive=True, cont_work=0),
            step(22, b1, shared_title, is_passive=True, cont_work=0),
            step(29, b1, shared_title, is_passive=True, cont_work=0),
        ]
        add_traj("A", sA, [{"event": "Remind", "start": 25, "end": 32}], [[0, 24.9]], [], "Challenge: matching title unrelated to alt_goal", traj_goal=alt_goal)
        sB = [
            step(0, wapp, w1, cont_work=10),
            step(5, b1, shared_title, is_passive=True, cont_work=15),
            step(14, b1, shared_title, is_passive=True, cont_work=24),
            step(22, b1, shared_title, is_passive=True, cont_work=32),
            step(29, b1, shared_title, is_passive=True, cont_work=39),
        ]
        add_traj("B", sB, [], [[0, 29]], [], "Challenge: exact same title aligned to goal", traj_goal=goal)

    return sessions, keys


def sha256(p: Path) -> str:
    return hashlib.sha256(p.read_bytes()).hexdigest()


def main() -> None:
    DATA_DIR.mkdir(parents=True, exist_ok=True)
    rng = random.Random(20261229)

    # 144 families total:
    # - 120 from 10 common archetypes (12 per archetype)
    # - 12 from CHALLENGE_CAL_EVAL (6 in cal, 6 in internal_eval; 0 in fit)
    # - 12 from CHALLENGE_EVAL_ONLY (12 in internal_eval; 0 in fit, 0 in cal)
    # Split: fit = 86 families, cal = 29 families, internal_eval = 29 families
    all_families = []
    fid = 1
    for arch in COMMON_ARCHETYPES:
        for _ in range(12):
            all_families.append((fid, arch))
            fid += 1
    cal_eval_fams = []
    for _ in range(12):
        cal_eval_fams.append((fid, CHALLENGE_CAL_EVAL))
        fid += 1
    eval_only_fams = []
    for _ in range(12):
        eval_only_fams.append((fid, CHALLENGE_EVAL_ONLY))
        fid += 1

    # Shuffle common families within archetype to assign 86 fit, 23 cal, 11 eval (+ challenge fams)
    # Totals: fit=86 (59.7%), cal=29 (20.1%), internal_eval=29 (20.1%)
    fit_fams, cal_fams, eval_fams = [], [], []
    for arch in COMMON_ARCHETYPES:
        grp = [x for x in all_families if x[1] == arch]
        rng.shuffle(grp)
        # 8-9 in fit, 2-3 in cal, 1-2 in eval
        fit_fams.extend(grp[:9])
        cal_fams.extend(grp[9:11])
        eval_fams.extend(grp[11:])
    # Adjust fit from 90 -> 86 cleanly by moving 4 common families to cal (3) and eval (1)
    rng.shuffle(fit_fams)
    cal_fams.extend(fit_fams[:3])
    eval_fams.extend(fit_fams[3:4])
    fit_fams = fit_fams[4:]

    rng.shuffle(cal_eval_fams)
    cal_fams.extend(cal_eval_fams[:6])
    eval_fams.extend(cal_eval_fams[6:])
    eval_fams.extend(eval_only_fams)

    assert len(fit_fams) == 86 and len(cal_fams) == 29 and len(eval_fams) == 29
    assert not any(a in (CHALLENGE_CAL_EVAL, CHALLENGE_EVAL_ONLY) for _, a in fit_fams)
    assert not any(a == CHALLENGE_EVAL_ONLY for _, a in cal_fams)

    splits = {"fit": fit_fams, "calibration": cal_fams, "internal_eval": eval_fams}
    manifest = {
        "schema_version": "e2d-action-v1",
        "seed": 20261229,
        "total_families": 144,
        "total_sessions": 288,
        "splits": {},
        "files": {},
        "leakage_checks": {},
    }

    split_goals = {}
    split_fids = {}
    for sname, fams in splits.items():
        blind_rows = []
        key_rows = []
        arch_counts = Counter()
        win_counts = Counter()
        for f_id, arch in sorted(fams):
            arch_counts[arch] += 1
            sess, ks = make_family(f_id, arch, rng)
            blind_rows.extend(sess)
            key_rows.extend(ks)
            for k in ks:
                for w in k["windows"]:
                    win_counts[w["event"]] += 1

        bp = DATA_DIR / f"{sname}_blind.jsonl"
        kp = DATA_DIR / f"{sname}_key.jsonl"
        bp.write_text("".join(json.dumps(r) + "\n" for r in blind_rows), encoding="utf8")
        kp.write_text("".join(json.dumps(r) + "\n" for r in key_rows), encoding="utf8")
        split_goals[sname] = {r["Goal"] for r in blind_rows}
        split_fids[sname] = {k["family"] for k in key_rows}
        manifest["splits"][sname] = {
            "families": len(fams),
            "sessions": len(blind_rows),
            "steps": sum(len(r["Steps"]) for r in blind_rows),
            "archetypes": dict(sorted(arch_counts.items())),
            "expected_windows": dict(sorted(win_counts.items())),
        }
        manifest["files"][bp.name] = sha256(bp)
        manifest["files"][kp.name] = sha256(kp)
        print(f"[OK] {sname:13s}: {len(fams):2d} fams, {len(blind_rows):3d} sessions, {manifest['splits'][sname]['steps']:4d} steps, windows={dict(win_counts)}")

    # Leakage checks: zero overlap in family IDs or sprint-specific goal strings
    for a, b in [("fit", "calibration"), ("fit", "internal_eval"), ("calibration", "internal_eval")]:
        fid_ov = len(split_fids[a] & split_fids[b])
        goal_ov = len(split_goals[a] & split_goals[b])
        assert fid_ov == 0 and goal_ov == 0, f"Leakage {a}<->{b}: fid={fid_ov}, goal={goal_ov}"
        manifest["leakage_checks"][f"{a}_vs_{b}"] = {"family_overlap": fid_ov, "goal_overlap": goal_ov}

    # Verify manifest does not open any external dataset
    mp = DATA_DIR / "manifest.json"
    mp.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf8")
    print(f"[OK] Wrote {mp} (zero leakage across all splits)")


if __name__ == "__main__":
    main()
