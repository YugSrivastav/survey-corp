import collections
import json
import random
from pathlib import Path

DATA_DIR = Path("planning/phase4/browser-hard-v1")


def load_jsonl(path: Path) -> list[dict]:
    return [json.loads(line) for line in path.read_text(encoding="utf8").splitlines() if line.strip()]


def score_predictions(predictions: list[dict], blind: list[dict], keys: dict[str, dict]) -> tuple[dict, list[dict]]:
    """
    Exact replica of locked results/browser-hard-v1/score.py semantics, plus
    precision/recall, timing errors (early/late/duplicate/unrelated), and paired 48-group bootstrap CI.
    """
    assert [(r["id"], r["minute"]) for r in predictions] == [
        (s["Id"], v["MinuteOffset"]) for s in blind for v in s["Steps"]
    ], "Prediction alignment mismatch!"

    totals = collections.Counter()
    ledger = []
    clean: dict[str, bool] = {}
    group_hits: dict[int, int] = collections.Counter()
    group_wrong: dict[int, int] = collections.Counter()
    group_required: dict[int, int] = collections.Counter()

    for s in blind:
        sid = s["Id"]
        k = keys[sid]
        grp = int(k["group"])
        requests = [dict(w) for w in k["windows"]]
        all_windows = [dict(w) for w in k["windows"]]
        events = [r for r in predictions if r["id"] == sid]

        wrong = []
        wrong_types = collections.Counter()
        expected = [w for w in requests if w["event"] != "Defer"]
        group_required[grp] += len(expected)
        hit = []
        matched_windows: list[dict] = []

        for r in events:
            a, t = r["event"], r["minute"]
            if a == "Silence":
                continue
            match = next((w for w in requests if w["event"] == a and w["start"] <= t <= w["end"]), None)
            if match:
                requests.remove(match)
                matched_windows.append(match)
            if a == "Defer":
                totals["defers"] += 1
                if match:
                    totals["right_defer"] += 1
                continue

            totals["issued"] += 1
            if match:
                hit.append((a, t))
                totals["hits"] += 1
                totals[a] += 1
                group_hits[grp] += 1
            else:
                wrong.append((a, t))
                group_wrong[grp] += 1
                # Classify timing error honestly
                same_ev_all = [w for w in all_windows if w["event"] == a]
                if any(w["event"] == a and w["start"] <= t <= w["end"] for w in matched_windows):
                    wrong_types["duplicate"] += 1
                elif same_ev_all and any(t < w["start"] for w in same_ev_all):
                    wrong_types["early"] += 1
                elif same_ev_all and any(t > w["end"] for w in same_ev_all):
                    wrong_types["late"] += 1
                else:
                    wrong_types["unrelated"] += 1

        missed = [w["event"] for w in requests if w["event"] != "Defer"]
        totals["wrong"] += len(wrong)
        totals["missed"] += len(missed)
        totals["early"] += wrong_types["early"]
        totals["late"] += wrong_types["late"]
        totals["duplicate"] += wrong_types["duplicate"]
        totals["unrelated"] += wrong_types["unrelated"]
        totals["quiet_ok"] += int(not expected and not wrong)
        totals["quiet"] += int(not expected)
        totals["affected"] += int(bool(wrong))
        is_clean = not missed and not wrong and not requests
        clean[sid] = is_clean
        totals["clean"] += int(is_clean)
        ledger.append({
            "id": sid,
            "goal": s["Goal"],
            "group": grp,
            "hits": hit,
            "wrong": wrong,
            "wrong_types": dict(wrong_types),
            "missed": missed,
            "clean": is_clean,
        })

    totals["pairs"] = sum(all(clean[k["id"]] for k in keys.values() if k["group"] == g) for g in range(1, 13))
    totals["mini"] = sum(bool(r.get("mini")) for r in predictions)
    totals["steps"] = len(predictions)
    totals["required"] = sum(1 for k in keys.values() for w in k["windows"] if w["event"] != "Defer")

    # Derived rates
    issued = totals["issued"]
    req = totals["required"]
    precision = round(totals["hits"] / issued, 4) if issued else None
    recall = round(totals["hits"] / req, 4) if req else None

    result = dict(totals)
    result["precision"] = precision
    result["recall"] = recall
    result["group_hits"] = {str(g): group_hits[g] for g in range(1, 49)}
    result["group_wrong"] = {str(g): group_wrong[g] for g in range(1, 49)}
    return result, ledger


def paired_bootstrap_delta(
    base_summary: dict,
    cand_summary: dict,
    metric: str = "hits",
    n_boot: int = 2000,
    seed: int = 42,
) -> dict:
    """Cluster-paired bootstrap over the 48 independent scenario groups."""
    rng = random.Random(seed)
    groups = [str(g) for g in range(1, 49)]
    key = "group_hits" if metric == "hits" else "group_wrong"
    deltas = []
    for _ in range(n_boot):
        sample = [rng.choice(groups) for _ in range(48)]
        d = sum(cand_summary[key][g] - base_summary[key][g] for g in sample)
        deltas.append(d)
    deltas.sort()
    point = sum(cand_summary[key][g] - base_summary[key][g] for g in groups)
    return {
        "metric": metric,
        "point_delta": point,
        "ci95_low": deltas[int(0.025 * n_boot)],
        "ci95_high": deltas[int(0.975 * n_boot)],
        "n_groups": 48,
        "n_boot": n_boot,
    }
