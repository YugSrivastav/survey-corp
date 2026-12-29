# E2 pilot protocol

Run the preplanned FP32 A and B objectives, final transformer block only. Identical schedules, initialization, dropout seeds, optimizer settings and epoch-two rule from planning/e2/README.md. Use cached prefix outputs after parity checks. No other training examples, no reserved evaluation. Use one device across both arms. Verify hashes before fitting.

Primary comparison is matched epoch 1, step 270, averaged over seeds 42, 17 and 73. Report midpoint and conditional continuation separately. The 15 development families each have 8 comparisons. Report paired differences at family level, full ranking wins, and 32 continuity checks. A tiny lead without consistent gains or with continuity regression is inconclusive. Keep seed 42 as the fixed representative for runtime diagnostics. Use E1-H4 as current reference given the wrong-cue increase of E1.3 in run01. No deployment.

Secondary comparison uses identical INT8 export for the baseline and both arms, and re-estimates the six-feature logistic classifier on approved v4 binary pairs per encoder. Compare the original E1 decision boundary procedure on development. Check where quantization changes rankings and label direction. These are development tests only. Unchanged architecture does not prove equivalent full hybrid cost.
