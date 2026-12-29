# Phase 4D | Repair behavioral continuity and benchmark the frozen hybrid

Start in the existing Survey Corp workspace and carry this through implementation, replay, measurement and a decision report. This is the final engineering comparison before deciding whether to fine-tune MiniLM. The owner wants an English-only, offline, lightweight Windows discipline companion. Keep productive work quiet, recognize sustained drift across browser changes, and ask when intent is genuinely unclear.

**Deliver a runnable evaluation candidate and measured comparison.** Work in a new `tools/phase4d/` and `results/phase4d/` or equivalent isolated paths. Keep the installed app, published builds, personal database and old experiments intact. The candidate is for offline replay and shadow evaluation. Leave production activation and training for separate decisions. Proceed through all checkpoints autonomously. Record unfinished checks explicitly.

## 1. Establish exactly what is being compared

Read these files before changing code.

- `planning/phase4/browser-hard-v1/README.md` and `results/browser-hard-v1/REPORT.md` define the challenge and previous findings.
- `results/mini-pilot/bench.py` contains the actual frozen Python hybrid. Inspect features, Text.encode, score, gate, run and replay. The fitted weights are `lr.json` and `int8.json` beside it. The encoder and tokenizer live under `.tools/models/`. The local Python dependencies are in `.tools/mlbench/`.
- `results/browser-hard-v1/{frozen.json,run-lock.json,replay.py,score.py,summary.json}` establish model hashes, locked data, scoring and reference results.
- Read the existing C# evaluator under `tools/SurveyCorp.Eval/TemporalEn/`, the production ContextClassifier, DecisionRouter and Desktop Platform/TrackerCoordinator. The shipped C# rules and Python hybrid are different systems. Use the Python hybrid for the primary comparison.

Verify all hashes, freeze a manifest of source, environment and configuration, and reproduce the baseline before implementing changes. The old scripts write in place, and invoking bench.py without arguments refits weights. Use a scratch mirror or redirect file I/O to a new run directory. Never run fit, overwrite an earlier result, or update a lock to make a mismatch disappear. Use the exact frozen inference logic. If there is a mismatch, diagnose it and label comparisons provisional until resolved.

| Browser Hard v1 reference | Frozen hybrid | Always INT8 |
|---|---:|---:|
| Correct visible cues / issued | 21/32 | 22/32 |
| Correct / required | 21/34 | 22/34 |
| Wrong or mistimed / missed | 11 / 13 | 10 / 12 |
| Sustained distractions reached | 13/24 | 13/24 |
| Tutorial follow-ups | 4/5 | 5/5 |
| Clarifications / breaks | 4/4 and 0/1 | 4/4 and 0/1 |
| Required internal deferrals | 3/3 | 3/3 |
| Quiet sessions respected | 21/26 | 21/26 |
| Fully correct sessions / matched pairs | 41/60 and 3/12 | 42/60 and 3/12 |
| MiniLM routing | 112/477 | 477/477 |

There are 493 checkpoints. Preserve all 16 gated replies, pauses and missing-context steps. The old mini flag counts only optional routing. Instrument real encoder calls, including any new ones needed for continuity.

## 2. Freeze the experiment before reading candidate results

Use the known hard set for regression. It has already informed this design. Keep its labels, windows, denominators and exact scoring code fixed. Feed only each blind session's goal and permitted chronological prefix. Strip IDs from features. Run inference to a predictions file before joining the key in a separate scoring step. Preserve order. Never pass future observations, session length, group, expected events, reason text, stored baseline decisions or answer-derived counters into a model.

Build a separate small development suite of synthetic micro-sessions to exercise boundaries. Use these for choosing thresholds. Before running the challenge, write the candidate configuration, ablation matrix, metrics and hashes to a manifest. Count every run. Report post-hoc changes separately. No scenario-specific branching, memorized phrases, title lists derived from errors, app-specific exceptions to individual examples or per-fixture thresholds. Do not open english-v1/test_candidate.jsonl, use calibration data for fitting, or turn browser-hard-v1 into training examples.

Freeze every classifier weight, tokenizer, feature transform and embedding normalization. No additional model, remote inference, Qwen, retraining, distillation, adapter or quantization change in this milestone.

## 3. Implement a bounded episode tracker

The existing timer uses (app, passive media, planned break). It both loses related activity at switches and combines different activities in the same tab. Maintain separate factual foreground time, current subject duration, and accumulated supported off-goal time. The tracking layer must leave factual elapsed totals unchanged.

1. Define a small state per active user session. Include a goal revision, monotonic time, last permitted observation, recent subject evidence, estimated alignment, evidence quality, episode start, supported durations, last cue and outstanding follow-ups. Bound history, give caches an expiry and reset between independent sessions.
2. At each observation close the preceding interval using only evidence known at its start. Never give a newly seen topic the elapsed time of the previous topic. Never double-count simultaneous tabs or count wall time through missing context. Handle repeated timestamps, delayed signals, navigation, focus changes and sparse sampling. Document the maximum gap assumption and test its sensitivity. Decisions in the primary benchmark occur only at supplied checkpoints.
3. Start with cheap evidence such as normalized topic tokens, recent subject overlap, stable context and existing scoped preferences. Use the existing frozen INT8 encoder selectively when continuity or goal relevance is ambiguous and resolving it could change a decision. Compare against recent evidence and the original subject to avoid chaining weak similarities forever. Keep topic continuity separate from alignment with the current goal.
4. A related video, forum, search and product page can continue the same episode across Chrome and Edge. A recommendation can change subjects inside the same player. Several unrelated clips may still form one uninterrupted diversion. Support this when evidence warrants it. A genuine return to work ends drift. A brief detour followed by recovery must not accumulate toward a later independent diversion.
5. Planned rest is protected. Continuing entertainment after rest starts a fresh clock at the end of rest. Pause, exclusion, private browsing, lock, sleep, missing data and revocation stop accrual. Cancel stale work and clear sensitive state. A goal edit invalidates stale alignment and queued advice. Silence is valid with insufficient evidence. Avoid inferring intent from a site, app, passive playback, repeated seeking or absent input alone.
6. Use permitted ephemeral inputs. No raw titles, URLs, screenshots, user text or embeddings in persistent production storage. Log only synthetic IDs, timestamps, derived scalar evidence and reason codes needed for replay. Make all clock and resource inputs injectable.

## 4. Repair routing, delivery and feedback

- Keep hard privacy and eligibility gates ahead of inference. The original cascade calls INT8 at selected browser checkpoints after 20 minutes or at check-in. Evaluate uncertainty, substantial topic change, disagreement and proximity to a meaningful decision as additional triggers. A page switch must not postpone eligibility indefinitely. Resolve likely related work and familiar contexts cheaply. Treat classifier margins as uncalibrated scores.
- Cache reusable goal and topic vectors in bounded memory. Invalidate on relevant changes, privacy boundaries and expiry. Count tokenizer work, cache lookups, actual forwards, texts embedded, cache hits, model loads and fallback decisions independently. If the encoder fails, is unavailable or exceeds the budget, fall back conservatively. Maintain a CPU-only path.
- Keep the benchmark policy fixed at 20 minutes of supported diversion, 30-minute default cooldown, four delivered cues per day, 120-second follow-up delay and 90 minutes for a break opportunity. Respect explicit overrides in the fixture. Do not lower thresholds to catch more positives. Recheck current evidence immediately before delivery. Avoid spending the cooldown on false early reminders.
- Separate proposed, queued, deferred, cancelled, duplicate-suppressed and delivered actions. Only a delivered cue advances the cap and cooldown. Do not bypass cooldown for a second chance. After expiry re-evaluate the live situation and cancel obsolete reminders. Preserve established priorities and quiet hours. Each variant must run its own state.
- Keep a tutorial completion question associated with the correct lesson. Leaving a lesson for implementation defers the question. At an eligible check-in ask once if still unresolved. Expire or cancel after an answer, pause or goal change. Respect learned corrections within scope. Keep at-check-in and playback flags distinct from completion. Never manufacture a reply to an intervention your variant did not deliver.
- In the frozen browser fixtures, preserve the existing convention for media-end and check-in fields and explicit reminder deltas. Disclose fixture assumptions. Test real elapsed delay and restart behavior on separate micro-sessions. Never equate a synthetic check-in flag with production knowledge.

## 5. Explain the known failures with traces

Use these identifiers only during post-run analysis. For each show prior evidence, current evidence, clock changes, route and eligibility, proposed versus delivered cue, previous versus new outcome, and the first causal divergence.

| Diagnostic slice | Cases | What to check |
|---|---|---|
| Route never reached | WEB119, WEB120, WEB132, WEB140, WEB158 | Cross-browser and video/text switches can reset duration repeatedly |
| Premature warning consumes cooldown | WEB131, WEB141 | Trace both the early prompt and the later blocked opportunity |
| INT8 reached but stayed silent | WEB145, WEB150, WEB153, WEB154 | Identify failed relevance or insufficient evidence after timing changes |
| Relevant work interrupted | WEB105, WEB124, WEB130, WEB152, WEB160 | Identify false continuity or mistaken topic alignment |
| Other timing failures | WEB106, WEB112, WEB148 | Immediate warning after subject change, lost tutorial question, missed break |

Also list every new regression, even if the aggregate improves. Distinguish unsupported signals, episode errors, model routing, semantic classification, policy gating and delivery failures. Do not assume a change in one layer fixes the whole case.

## 6. Verification and ablations

Run the following variants independently on identical inputs. Record per-step outputs and use the locked scorer unchanged via isolated path mapping. Preserve the original required and optional event semantics.

| Variant | Change |
|---|---|
| H0 | Original frozen hybrid |
| H1 | New continuity only, old route and gate |
| H2 | Old clock, revised routing only |
| H3 | New continuity and routing with the original delivery layer |
| H4 | Full candidate including delivery fixes |
| I0 / I4 | Always INT8 with original logic and with candidate continuity and delivery |
| L0 / L4 | Logistic only with original and candidate logic, zero MiniLM calls including continuity |

If a variant needs common plumbing, document it. If continuity needs embeddings, measure that cost even when the decision head uses logistic regression. Include a genuinely model-free continuity comparison. Confirm H0 agrees with saved predictions checkpoint by checkpoint. Recheck the original 40 temporal sessions and 90 development snapshots with the same target semantics as their original scorers. Compare like with like. Avoid attributing a session-only change to a static snapshot.

Add focused checks covering 19:59/20:00, 29:59/30:00, 119/120 seconds, the fourth versus fifth cue, midnight, repeated timestamps, toggling passive playback, switching browser with unchanged topic, topic change without navigation, goal switch, recovery, paused data, unknown gaps, cache invalidation, duplicate follow-ups, late callbacks and an unavailable model. Include a prefix-invariance check showing identical histories give identical decisions until their inputs diverge. Verify no model call or visible cue on disallowed input. Verify duration never exceeds observed time.

## 7. Measure quality and cost

Report precision, recall, exact cue hits by type, timing errors, duplicates, missed windows, clean sessions, matched pairs, quiet-session errors, deferrals and interruption counts. Show denominators, every H0-to-H4 gain and loss, and paired uncertainty estimates by resampling the 48 groups together with their siblings. Report small samples honestly. A matched pair requires both sessions correct. A visible cue outside its allowed window counts as incorrect even if the type matches. Distinguish early, late, duplicate and unrelated cues.

Measure actual replay cost with a timer around the complete decision path. The old replay.py prints neutral warm-up timing, which is invalid for this comparison. Use the same CPU, model revisions and thread settings, fresh processes, at least three interleaved runs per finalist, and consistent cache resets between sessions. Record initialization, p50/p95 and worst latency, CPU seconds per replay, memory peak and steady state, encoder calls per 477 eligible checkpoints and per observed hour, cache size and hits. Separate startup from warm costs. Measure memory with both models loaded, and document any unload strategy. Use an identical trace for each comparison. Report energy only if measured.

### Proposed engineering targets

- Treat any privacy bypass, invalid time accounting, future leakage, cap violation, duplicate delivery or changed frozen artifact as a blocker.
- Aim for at least 17/24 sustained reminders, at most 8 wrong or mistimed cues, at least 24/34 correct visible actions, at least 21/26 protected quiet sessions, 4/4 clarifications and 3/3 required deferrals. Seek 5/5 follow-ups, 1/1 break and improvement over 3/12 matched pairs.
- Aim for INT8 use on at most 30% of eligible steps, including continuity work, and report total forward calls separately. Compare with I4 on both quality and cost. Investigate losses on previously correct sessions and the earlier temporal suite.
- These are research targets, not permission to fit the challenge. A reproducible negative result is a valid deliverable. Retain H0 as the reference if benefits are uncertain. Explain which remaining errors warrant a model change and which still require engineering.

## 8. Desktop feasibility and handoff

Inspect the production signal path separately. At planning time TrackerCoordinator passes IsInPlannedBreak=false and ContinuousWorkMinutes=0 to DecisionInput. Check current code and trace whether goal text, current topic, browser focus, check-ins, time since exit and actual delivery acknowledgements reach the router. Document each signal as available, derived, fixture-only or unavailable. Provide a practical mapping for a future C# integration, including privacy and lifetime boundaries. Demonstrate with a synthetic adapter if useful. Report replay improvements and desktop readiness separately.

Deliver under results/phase4d/ a concise REPORT.md, exact reproducible commands, hashes, configuration, result tables, resource measurements, per-variant traces, paired failure ledger, unresolved issues and a recommendation of keep, revise or advance to a separate tuning experiment. Include a clear breakdown of the 11 original missed distractions. Keep setup, harness and checks in tools/phase4d/. Use isolated temporary data and leave no inference process running. Stop after reporting Phase 4D. Preserve the fresh evaluation budget and the reserved test split for later.
