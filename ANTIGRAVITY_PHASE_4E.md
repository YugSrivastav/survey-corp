# Phase 4E | Specialize MiniLM for Survey Corp

Planning and data preparation are complete enough for review. Begin fitting only after the Phase 4D handoff, approval to train, and a reviewed training batch. Work in isolated tools/phase4e and results/phase4e directories. Preserve all published executables, models, prior runs, fixtures and original splits. No cloud upload or live user monitoring. English only.

## 4E.1 — Freeze the comparison

Read planning/phase4/minilm-en-v1/README.md, its baseline.json, the final Phase 4D report, config, encoder, policy and runner. Adopt the actual selected 4D candidate or incumbent if none was promoted. Save hashes of weights, code, configuration, tokenizer, review batches and versions. Freeze routing, continuity, gates, fallback behavior and time budgets. Identify every place cosine or individual embedding dimensions affect decisions, including cached vectors. A 384-dimensional output can still move into a different coordinate system.

Use the same sentence-transformers/all-MiniLM-L6-v2 source revision as the frozen ONNX pilot, 1110a243fdf4706b3f48f1d95db1a4f5529b4d41. Obtain the trainable FP32 checkpoint from the original source in a separate local environment. Check CPU and GPU compatibility there. Never modify the ONNX artifacts under .tools/models. Establish parity on a fixed text sample with masked mean pooling, normalized 384-dimensional vectors, existing casing and truncation at 128 tokens. Record cosine differences, token mismatches and behavior with single-text versus batched inference. Investigate material discrepancies before training.

## 4E.2 — Review and lock the corpus

Use prepare.py with reviewer copies. Review a full family at a time. Start with the priority sheet, then cover all 70 train families. Run a plumbing pilot on at least ten reviewed families containing both classes. For checkpoint selection aim for coverage of all training and development families. Publish actual counts after exclusions. Inspect training-only hard negatives and remove plausible secondary matches. Never relabel from a model prediction. Report uncertainty, reviewer disagreements and missing coverage. Build development and calibration keys independently using reviewed judgments. Keep training triples within the training manifest. Use only text as input. Exclude earlier temporal sessions, Browser Hard, mini-pilot contrast pairs, calibration and test candidates from all gradient updates. Retain ambiguous examples exclusively for deciding when to abstain.

## 4E.3 — Minimal contrastive experiment

Train a shared encoder. For goal g, useful activity p and distractor n, minimize max(0, margin + cosine(g,n) - cosine(g,p)). Explicitly configure cosine distance and margin 0.10. Only backpropagate through reviewed triples. Do not treat all other items in a batch as negatives. Shared relevant topics and alternate goals can otherwise turn into false negatives. This dataset is intentionally small.

1. Establish E0 frozen reference, then E1 with only the final transformer block trainable. Keep pooling and size identical. Use a seeded family-balanced sampler with at most one comparison per goal in a microbatch. Rotate over positives and negatives. Cap each family's contribution. Retain optimizer and seed metadata.
2. Proposed first settings are AdamW, learning rate 0.00001, weight decay 0.01, warm-up 10% of optimizer updates, gradient norm cap 1, 128 tokens, microbatch 4 triples, accumulate four steps for an effective 16, one epoch. On the 4 GB RTX 3050 profile one forward/backward/update cycle before scaling, use supported mixed precision if stable. Reduce microbatch and increase accumulation or use FP32 CPU if needed. Log peak VRAM, RAM, elapsed time, gradient norm, effective updates and loss. Never assume CUDA is available.
3. Compare epoch 0, 1 and at most 2. Stop on deterioration. Try unfreezing the last two blocks as a separate E2 only if E1 is stable and still underfits. Repeat promising settings with seeds 17, 42 and 73. Include failed attempts. Do not use Browser Hard results for checkpoint choice. Choose on reviewed development goal rankings with continuity as a regression guard. Keep E0 on inconclusive evidence. If most losses are already zero, inspect training-only margins before adding reviewed, more confusing examples.

## 4E.4 — Separate semantic gains from policy changes

Keep raw ranking, absolute relevance, continuity, and intervention timing distinct. Record wins, ties, full goal rankings, score distributions and error examples. Measure all 32 continuation pairs with the prior topic as anchor. Score open-world cases where both or neither goal fits. Estimate uncertainty with family-level resampling. The development set has only 15 independent families.

The Phase 4D code currently includes hand-set or experiment-specific similarity thresholds, logistic heads over vector coordinates, and context caches. Tag caches with encoder revision, tokenizer and quantization. Flush between experiments. Never assume the previous threshold or head transfers. Run these comparisons:

| Variant | Purpose |
|---|---|
| A | Exact 4D incumbent with its original INT8 weights, heads and thresholds |
| B | Frozen encoder plus fresh heads fitted on the same permitted rows as D |
| C | Tuned encoder with frozen policy and heads, diagnostic for compatibility only |
| D | Tuned encoder with the same head-fitting procedure as B |
| E | Best candidate exported to FP32 ONNX then dynamically quantized INT8 AVX2 |

Fit semantic heads only on reviewed relevant/unrelated training judgments. If a downstream action head consumes the changed coordinates, refit B and D on identical original permitted English action training rows, feature transformations and regularization. Keep the TF-IDF path frozen. Retain existing gates. For B and D use the same prespecified calibration procedure on their own scores. Keep calibrated comparisons separate from the frozen-threshold diagnostic. Do not calibrate continuity from relevance labels. Freeze continuity thresholds for the main comparison and record changes separately.

Use the calibration partition only after checkpoint selection. Estimate low/high relevance cutoffs, an abstention region and coverage. A low score alone cannot trigger a reminder. Require sufficient supporting evidence and policy eligibility. When uncertain, defer or ask only at an appropriate check-in. Compare the two models at comparable coverage and record wrong confident answers. With few independent groups, avoid claiming calibrated probabilities or precise error rates.

## 4E.5 — Deployment benchmark and decision

Export the selected encoder using the same interface as the 4D runner. Test Python versus ONNX and FP32 versus INT8 outputs, dimensions, token handling and near-threshold flips. Re-run the 90 development decisions, 40 original sessions, and 60 Browser Hard sessions with the locked scorers. Compare against the exact 4D reference on the same inputs. Include head-only gains versus true encoder gains. Preserve the independent reserved test split. No prompts sent to users.

Report false cues, missed windows, paired-goal success, cue precision and recall, quiet-session protection, follow-up timing, context breaks, cache hits and real encoder calls. Measure CPU-only cold setup, p50/p95, CPU seconds per replay, memory and size across at least three interleaved runs. Preserve a zero tolerance for privacy and policy violations. Favor improvements repeated across seeds, without a rise in wrong interruptions or loss of required follow-ups. Document cases lost after compression. An unsupported or uncertain gain means keep the incumbent and gather better evidence.

Deliver reproducible commands, checkpoint hashes, data lineage, per-family failure analysis, performance comparisons, and a recommendation. Stop before integration into the desktop app.

## Technical references

- [Source checkpoint](https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/tree/1110a243fdf4706b3f48f1d95db1a4f5529b4d41)
- [Sentence Transformers training](https://sbert.net/docs/sentence_transformer/training_overview.html)
- [Triplet loss and distance metrics](https://sbert.net/docs/package_reference/sentence_transformer/losses.html)
- [ONNX export and dynamic quantization](https://sbert.net/docs/sentence_transformer/usage/efficiency.html)
