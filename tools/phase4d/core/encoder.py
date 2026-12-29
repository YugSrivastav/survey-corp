import json
import math
import os
import re
import sys
import time
from collections import Counter, OrderedDict
from pathlib import Path

sys.path.insert(0, str(Path(".tools/mlbench").resolve()))
os.environ.setdefault("OPENBLAS_NUM_THREADS", "1")
os.environ.setdefault("RAYON_NUM_THREADS", "1")

WEIGHTS_DIR = Path(".tools/models")
PILOT_DIR = Path("results/mini-pilot")


def words(text: str) -> list[str]:
    tokens = re.findall(r"\w+", text.lower())
    return tokens + [" ".join(pair) for pair in zip(tokens, tokens[1:])]


def tfidf(text: str, idf: dict[str, float]) -> dict[str, float]:
    vec = {w: c * idf[w] for w, c in Counter(words(text)).items() if w in idf}
    norm = math.sqrt(sum(v * v for v in vec.values())) or 1.0
    return {k: v / norm for k, v in vec.items()}


def topic_tokens(text: str) -> set[str]:
    stop = {
        "the", "and", "for", "with", "that", "this", "from", "into", "about",
        "your", "how", "what", "when", "where", "why", "part", "one", "two",
        "three", "new", "best", "top", "video", "youtube", "shorts", "clip",
        "watch", "official", "full", "live", "free", "guide", "page", "site",
        "thread", "post", "search", "results", "episode", "chapter", "day"
    }
    return {t for t in re.findall(r"[a-z0-9]{3,}", text.lower()) if t not in stop}


def jaccard(a: set[str], b: set[str]) -> float:
    if not a or not b:
        return 0.0
    inter = len(a & b)
    union = len(a | b)
    return inter / union if union else 0.0


def structured_features(x: dict) -> dict[str, float]:
    """Exact mirror of frozen bench.features()."""
    f: dict[str, float] = {}
    for k, v in x.items():
        if k in ("goal", "topic", "app", "source") or not v:
            continue
        if isinstance(v, bool):
            f[k] = 1.0
        elif isinstance(v, (int, float)):
            denom = {"delivered_today": 4, "seconds_since_exit": 180, "continuous_work_minutes": 90}.get(k, 30)
            f[k] = min(v / denom, 3.0)
        else:
            f[f"{k}={v}"] = 1.0
    return f


def score_head(head: dict, f: dict[str, float]) -> dict[str, float]:
    """Exact mirror of frozen bench.score()."""
    return {k: b + sum(v * w.get(i, 0.0) for i, v in f.items()) for k, (b, w) in head.items()}


class EncoderStats:
    def __init__(self) -> None:
        self.reset()

    def reset(self) -> None:
        self.tokenizer_calls = 0
        self.cache_lookups = 0
        self.cache_hits = 0
        self.forward_calls = 0
        self.texts_embedded = 0
        self.model_loads = 0
        self.fallbacks = 0
        self.int8_routed_steps = 0
        self.continuity_embed_calls = 0
        self.encode_ms = 0.0

    def to_dict(self) -> dict:
        return {
            "tokenizer_calls": self.tokenizer_calls,
            "cache_lookups": self.cache_lookups,
            "cache_hits": self.cache_hits,
            "forward_calls": self.forward_calls,
            "texts_embedded": self.texts_embedded,
            "model_loads": self.model_loads,
            "fallbacks": self.fallbacks,
            "int8_routed_steps": self.int8_routed_steps,
            "continuity_embed_calls": self.continuity_embed_calls,
            "encode_ms": round(self.encode_ms, 3),
            "cache_hit_rate": round(self.cache_hits / self.cache_lookups, 4) if self.cache_lookups else 0.0,
        }


class FrozenTextEncoder:
    """
    Read-only wrapper around frozen lr.json / int8.json and model_quint8_avx2.onnx.
    Supports optional bounded LRU+TTL vector caching and graceful fallback if model is unavailable.
    """

    def __init__(
        self,
        mode: str,
        enable_cache: bool = False,
        cache_max_entries: int = 256,
        cache_ttl_minutes: int = 180,
        simulate_unavailable: bool = False,
    ) -> None:
        self.mode = mode  # "lr" or "int8"
        self.enable_cache = enable_cache
        self.cache_max_entries = cache_max_entries
        self.cache_ttl_minutes = cache_ttl_minutes
        self.simulate_unavailable = simulate_unavailable
        self.stats = EncoderStats()
        self._cache: OrderedDict[str, tuple[float, list[float]]] = OrderedDict()

        params_path = PILOT_DIR / f"{mode}.json"
        self.params = json.loads(params_path.read_text(encoding="utf8"))
        self.idf: dict[str, float] = self.params["idf"]
        self.action_head: dict = self.params["action"]
        self.semantic_head: dict = self.params["semantic"]

        self.np = None
        self.tok = None
        self.session = None
        if mode == "int8" and not simulate_unavailable:
            self._load_int8()

    def _load_int8(self) -> None:
        try:
            import numpy as np
            import onnxruntime as ort
            from tokenizers import Padding, Tokenizer

            self.np = np
            tok = Tokenizer.from_file(str(WEIGHTS_DIR / "tokenizer.json"))
            tok.padding = Padding()
            self.tok = tok.compile()
            cfg = ort.SessionOptions()
            cfg.intra_op_num_threads = 2
            cfg.inter_op_num_threads = 1
            cfg.add_session_config_entry("session.intra_op.allow_spinning", "0")
            self.session = ort.InferenceSession(
                str(WEIGHTS_DIR / "model_quint8_avx2.onnx"),
                cfg,
                providers=["CPUExecutionProvider"],
            )
            self.stats.model_loads += 1
        except Exception:
            self.session = None
            self.simulate_unavailable = True

    def clear_cache(self) -> None:
        """Called on privacy boundaries, goal edits, or session resets."""
        self._cache.clear()

    @property
    def cache_size(self) -> int:
        return len(self._cache)

    def embed_single_int8(self, text: str, now_minute: float = 0.0, for_continuity: bool = False) -> list[float] | None:
        """Embed one string with frozen INT8 MiniLM, using LRU+TTL cache when enabled."""
        if self.mode != "int8" or self.simulate_unavailable or self.session is None or self.tok is None or self.np is None:
            self.stats.fallbacks += 1
            return None

        t0 = time.perf_counter()
        if self.enable_cache:
            self.stats.cache_lookups += 1
            entry = self._cache.get(text)
            if entry is not None:
                ts, vec = entry
                if (now_minute - ts) <= self.cache_ttl_minutes or now_minute < ts:
                    self._cache.move_to_end(text)
                    self.stats.cache_hits += 1
                    self.stats.encode_ms += (time.perf_counter() - t0) * 1000.0
                    return vec
                else:
                    del self._cache[text]

        try:
            np = self.np
            self.stats.tokenizer_calls += 1
            tokens = self.tok.encode_batch([text])
            ids = np.array([t.ids for t in tokens], dtype=np.int64)
            mask = np.array([t.attention_mask for t in tokens], dtype=np.int64)
            seq = self.session.run(
                None,
                {"input_ids": ids, "attention_mask": mask, "token_type_ids": np.zeros_like(ids)},
            )[0]
            self.stats.forward_calls += 1
            self.stats.texts_embedded += 1
            if for_continuity:
                self.stats.continuity_embed_calls += 1
            pooled = (seq * mask[:, :, None]).sum(axis=1)
            norm = np.maximum(np.linalg.norm(pooled, axis=1, keepdims=True), 1e-9)
            vec = (pooled / norm)[0].tolist()
            if self.enable_cache:
                self._cache[text] = (now_minute, vec)
                self._cache.move_to_end(text)
                while len(self._cache) > self.cache_max_entries:
                    self._cache.popitem(last=False)
            self.stats.encode_ms += (time.perf_counter() - t0) * 1000.0
            return vec
        except Exception:
            self.stats.fallbacks += 1
            self.stats.encode_ms += (time.perf_counter() - t0) * 1000.0
            return None

    def encode_pair_uncached_exact(self, goal: str, topic: str) -> tuple[dict[str, float], float] | None:
        """Exact mirror of bench.Text.encode() when caching is disabled (used by H0/I0)."""
        if self.mode == "lr":
            t0 = time.perf_counter()
            a, b = tfidf(goal, self.idf), tfidf(topic, self.idf)
            f = {f"g{k}": v for k, v in a.items()}
            f.update({f"t{k}": v for k, v in b.items()})
            sim = sum(v * b.get(k, 0.0) for k, v in a.items())
            f["similarity"] = 3.0 * sim
            self.stats.encode_ms += (time.perf_counter() - t0) * 1000.0
            return f, sim

        if self.simulate_unavailable or self.session is None or self.tok is None or self.np is None:
            self.stats.fallbacks += 1
            return None

        t0 = time.perf_counter()
        if self.enable_cache:
            va = self.embed_single_int8(goal)
            vb = self.embed_single_int8(topic)
            if va is None or vb is None:
                return None
            f = {f"g{k}": v for k, v in enumerate(va)}
            f.update({f"t{k}": v for k, v in enumerate(vb)})
            sim = sum(x * y for x, y in zip(va, vb))
            f["similarity"] = 3.0 * sim
            self.stats.encode_ms += (time.perf_counter() - t0) * 1000.0
            return f, sim

        np = self.np
        self.stats.tokenizer_calls += 1
        tokens = self.tok.encode_batch([goal, topic])
        ids = np.array([t.ids for t in tokens], dtype=np.int64)
        mask = np.array([t.attention_mask for t in tokens], dtype=np.int64)
        seq = self.session.run(
            None,
            {"input_ids": ids, "attention_mask": mask, "token_type_ids": np.zeros_like(ids)},
        )[0]
        self.stats.forward_calls += 1
        self.stats.texts_embedded += 2
        pooled = (seq * mask[:, :, None]).sum(axis=1)
        vec = pooled / np.maximum(np.linalg.norm(pooled, axis=1, keepdims=True), 1e-9)
        va, vb = vec[0].tolist(), vec[1].tolist()
        f = {f"g{k}": v for k, v in enumerate(va)}
        f.update({f"t{k}": v for k, v in enumerate(vb)})
        sim = sum(x * y for x, y in zip(va, vb))
        f["similarity"] = 3.0 * sim
        self.stats.encode_ms += (time.perf_counter() - t0) * 1000.0
        return f, sim

    def predict_heads(self, x: dict, text_features: dict[str, float]) -> tuple[str, dict[str, float], str | None, float]:
        """Returns (raw_action, action_logits, semantic_label, semantic_margin)."""
        action_logits = score_head(self.action_head, structured_features(x) | text_features)
        raw = max(action_logits, key=action_logits.get)
        if not self.semantic_head:
            return raw, action_logits, None, 0.0
        sem_logits = score_head(self.semantic_head, text_features)
        unrel = sem_logits.get("unrelated", 0.0)
        sem_label = "unrelated" if unrel > 0.0 else "aligned"
        return raw, action_logits, sem_label, float(unrel)


def cosine_sim(a: list[float], b: list[float]) -> float:
    return sum(x * y for x, y in zip(a, b))
