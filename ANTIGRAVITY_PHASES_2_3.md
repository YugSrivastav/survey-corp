# Survey Corp | Combined Phases 2 and 3

Start now in the existing Survey Corp workspace. Deliver one working Windows release across the checkpoints below. Proceed through them in order without waiting for a handoff between phases. Preserve Phase 1 and its published build. This goal supersedes the Phase 1 scope limits for the features explicitly requested here.

## What the owner should experience

I set an ambition to become a software engineer and a goal to ship my portfolio. The app recognizes that a tutorial may help, lets me watch in peace, then asks whether I finished at a sensible moment. When I move from the tutorial into my editor, it defers that question. If I correct a guess, the report updates and similar future situations benefit. After several days it can point out a gap between learning and building, cite the evidence, ask what happened and suggest a smaller daily target. It independently adapts reminder timing, frequency and tone. I decide whether to change my goal.

The product observes, advises and motivates. It works offline, never blocks apps, and never does my work. Use deterministic rules, local statistics and short message templates for this release. Build the useful behaviors now. Model selection, inference, fine-tuning, a full coaching library, the LOCKED IN score and full weekly/monthly dashboards come later.

## Execution schedule

Use these checkpoints as a dependency schedule. Record progress, verification and remaining gaps in a short handoff file as you go. Each checkpoint ends with a working build. Continue independent work if an integration requires an owner action.

### 1. Establish the baseline and data boundaries

- Read README.md, ANTIGRAVITY_GOAL.md and the actual source. Reuse the pinned SDK, local package feed where needed, WPF, SurveyCorp.Core and SQLite. Run the existing suite first. Use a fresh SURVEYCORP_DATA_DIR for every development run. Leave the owner's profile, startup settings and browser installations alone.
- Keep ActivitySessionEngine and DayReportBuilder authoritative for elapsed time. Add transactional, versioned migrations using schema_meta. Preserve existing intervals, settings, exclusions and corrections. Prove migration on a populated v1 fixture and repeat it safely.
- Add separate, reversible opt-ins for richer app context, browser context and screen analysis, off on upgrade. Update ConsentWindow, SettingsWindow, tray status and README so the descriptions match enabled features. Keep Phase 1 usable with every new source disabled.
- Gate collection before reading content. Stop on pause, lock, sleep, exclusions, revoked permission and quit. Drop stale or in-flight results on state, window or tab change. Keep raw titles, URLs, query strings, page text, screenshots, OCR text, keystrokes and clipboard contents out of persistent storage, logs, diagnostics and training data. No audio, camera, network inference or telemetry. Use synthetic fixtures for automated checks.

### 2. Phase 2 — Understand the current activity

- Extend TrackerCoordinator through cancellable background work. Keep expensive work off the WPF dispatcher. Start with foreground events and transient titles or accessible headings from approved apps. Extract coarse topics and activity types locally. Skip sensitive fields and denied windows. Handle inaccessible apps gracefully.
- Deliver a working Manifest V3 extension for Chrome and Edge plus a local native messaging host. Provide explicit setup and removal instructions and scripts, restricted to the approved extension IDs. Support the focused browser window and active tab only. Use user-approved sites, minimal permissions and no private browsing. Process titles and permitted video playback state locally. Do not collect browsing history. Skip browser title, accessibility and screen fallback when site eligibility is unknown or denied. Disconnects must clear stale context. Never install or enable the extension silently.
- Implement selective Windows window capture and real offline OCR on explicitly allowed windows when cheaper signals are insufficient. Keep frames in memory, downscale, compare for change, limit frequency and release promptly. Skip unsupported or protected content. Choose an OCR backend compatible with the release packaging and license. If package identity is required, deliver and document that option alongside the existing standalone EXE. Show a clear unavailable state on unsupported setups. A mock provider alone does not complete this checkpoint.
- Save compact time-bounded observations with source, category, coarse topic and uncertainty. Support multiple activities inside one browser interval. Bind to the correct interval or time span, including after idle backdating. Never double-count overlapping signals. Passive video or reading can coexist with a no-input estimate. Neither proves attention or completion.

**Exit check** — Switch from a tutorial to entertainment within one browser process, then switch to the editor. Show three distinct contexts and unchanged elapsed totals. Verify an excluded site leaves no content in storage or logs. Test real OCR with a controlled sample window.

### 3. Phase 3A — Goals, memory and corrections

- Add a compact Goals view for a long-term ambition, optional dated goals, intended work periods, breaks and completion status. Support editing, archiving and deleting. Preserve which goal applied at the time. Use ambition as a weaker signal when there is no daily goal. Allow an unknown result.
- Add a detail view to Today showing the interpretation, evidence in plain language and correction controls. Reuse interval_corrections and extend it for sub-interval scope. Keep facts separate from interpretations. A correction affects only the selected span unless the user chooses to remember a preference for similar contexts. Allow undo, review and forgetting. Prefer recent explicit corrections over older inferred patterns.
- Derive short-term context, daily summaries and longer-term patterns from compact records. Recompute affected results after corrections. Provide deletion for learned associations and all local data, including derived summaries, pending prompts and queued jobs. Prevent deleted information being restored by background workers.

**Exit check** — Correct one video without relabeling every browser visit. Restart and verify the corrected report and preference, undo it, then verify deletion and unchanged Phase 1 time accounting.

### 4. Phase 3B — Decisions, follow-ups and adaptive reminders

- Route a situation through permission and timing checks, remembered context, then inexpensive rules. Return a decision with an evidence summary, uncertainty, action and next eligible time. Actions include silence, defer, clarify, remind, encourage and suggest a break. Missing evidence is a valid outcome. Keep a simple boundary for future small classifiers and Qwen. No model downloads, inactive model servers or fabricated model confidence.
- Build an in-app inbox with a discreet tray indicator and actionable replies. When a relevant tutorial ends or the user leaves, schedule one follow-up after a short delay or at the next check-in. Defer during focused work. Cancel duplicates and stale questions, including across restarts. Support finished, partly, stopped, unrelated and dismiss. Playback ending alone cannot mark a task complete.
- Independently adapt timing, frequency and tone within user preferences using feedback and observed returns to the goal. Start conservatively, use cooldowns and a daily cap, respect quiet hours and planned breaks, and back off after ignored or unhelpful reminders. Track delivery, responses, corrections and recovery separately. A return after a reminder is an association, not proof of causation. Show what changed and why, with reset and override controls. Never change targets without acceptance.

**Exit check** — Demonstrate a delayed follow-up, one suppressed during coding, one clarification for ambiguity and fewer interruptions after repeated negative feedback. Verify no repeated ping after restart.

### 5. Phase 3C — Resource-aware reflection

- During use, update cheap counters and queue changed periods for deeper analysis. Run heavier jobs only on AC power, after sustained inactivity, with sufficient available memory and sustained low system load. Start with five minutes idle, 30 seconds below 20% total CPU and at least 2 GB available RAM as tunable trial values. Defer during playback, presentations, gaming or unknown resource state. Explicit pause, lock, sleep and quit stop processing.
- Use one bounded, low-priority worker with short cancellable batches. Recheck eligibility between batches and promptly yield on input, unplugging or resource pressure. Checkpoint progress, resume safely and avoid duplicate findings. Work only from saved summaries and permitted records. Do not capture new screen content for reflection. Queue findings silently until an appropriate check-in.
- Compare recent days and weeks for learning versus application, repeated switches away from a particular task, planned versus confirmed completion, productive periods, recovery time and reminder effectiveness. Require multiple observations across days, report sample size and missing coverage, and avoid claims about motives, mental state or offline work. Downgrade or withdraw findings after corrections. Suppress repetitive observations.
- Initiate a short conversation about a supported pattern. Include the period, concrete figures, a tentative interpretation, a question and an optional change to tomorrow's plan. Offer accept, edit, dismiss and incorrect. Use an explicit confirmation before changing a daily target.

**Exit check** — Replay seven synthetic days with 21 hours of learning and 90 minutes of observed project work. Show a grounded question about applying what was learned. With sparse or contradictory evidence, suppress the conclusion. Simulate AC disconnect, user return, pause and restart mid-job to prove cancellation and safe resume.

### 6. Phase 3D — Evaluation and delivery

- Create a small, versioned synthetic benchmark with expected actions, reasons and acceptable uncertainty. Include paired cases where the same app or video has different meanings, planned rest, sparse evidence, reading, learning versus avoidance, and situations requiring silence. Keep a separate held-out set grouped by scenario. Report counts for false reminders, missed distractions, unnecessary questions and appropriate silence. Keep these fixtures separate from personal data and future training sets.
- Run regression, migration, privacy, decision, scheduler and end-to-end checks. Inspect a controlled run for raw data leakage. Distinguish simulated checks from real Windows, browser and OCR checks. Document specific integration gaps and owner-only steps. Do not claim an untested feature works.
- Compare Release performance on this machine for at least five minutes per available mode after warm-up, using the same measurement method for Phase 1 and the new build. Include tray only, dashboard open, active context, OCR bursts and reflection. Record working set, private bytes, CPU normalized across logical cores, peak use, child processes and time to yield. Report browser overhead separately where measurable. Phase 1's 15-second tray sample measured 68.89 MB working set and 16.58 MB private memory. Keep both figures visible. Report regressions and optimize the largest measured costs.
- Publish to a separate folder such as `publish/phase-2-3/win-x64`. Update README, include extension and OCR setup, provide the exact EXE path and a short walkthrough. Finish with checkpoint status, test results, benchmark results, unresolved issues and a list of anything requiring manual verification. Leave no test tracker, host registration or startup entry running.
