"""
AI-PMS Golden AI Benchmark Suite (Hybrid RAG + Topic Similarity + End-to-End LLM)
=================================================================================
Evaluates and compares retrieval & end-to-end grounded generation pipelines:
  1. LegacySubstring (exact port of original AcademicKnowledgeService lexical matching)
  2. BM25_VI         (Vietnamese diacritic-normalized Okapi BM25)
  3. Dense_E5_ONNX   (Transfer learning: intfloat/multilingual-e5-small INT8 ONNX, 384-dim)
  4. Hybrid_RRF      (Champion: BM25_VI + Dense_E5_ONNX fused via RRF k=60)

Also evaluates Topic Similarity pre-ranking (Legacy Jaccard vs Hybrid BM25+E5+RRF)
on 25 cross-lingual VI/EN, paraphrase, and hard-negative pairs, plus optional
end-to-end Live LLM evaluation (--with-llm) for Citation Precision, Groundedness,
and Out-of-Scope Refusal Accuracy.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import re
import sys
import time
import unicodedata
import urllib.error
import urllib.request
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

import numpy as np
import onnxruntime as ort
import sentencepiece as spm
from sklearn.metrics import f1_score, precision_score, recall_score, roc_auc_score

from build_golden_datasets import DATASET_VERSION, main as build_datasets

STOP_WORDS_LEGACY = set(
    "tôi toi cần can phải phai những nhung nào nao gì gi của cua với voi cho các cac một mot được duoc không khong hãy hay đang dang thế the này nay là la the what how please".split()
)
STOP_WORDS_VI = STOP_WORDS_LEGACY | {
    "minh", "ban", "va", "hoac", "trong", "khi", "neu", "thi", "ve", "tu", "den",
    "co", "bao", "nhieu", "nhu", "sao", "tai", "when", "where", "who", "which",
    "and", "for", "with", "about", "are", "is", "can", "from", "that", "this",
}


def normalize_vi(text: str) -> str:
    decomposed = unicodedata.normalize("NFD", text or "")
    out = []
    for ch in decomposed:
        if unicodedata.category(ch) == "Mn":
            continue
        if ch in ("đ", "Đ"):
            out.append("d")
        else:
            out.append(ch.lower())
    return unicodedata.normalize("NFC", "".join(out))


def tokenize_vi(text: str, remove_stop: bool = True) -> list[str]:
    norm = normalize_vi(text)
    toks = re.findall(r"[a-z0-9]+", norm)
    return [t for t in toks if len(t) >= 2 and (not remove_stop or t not in STOP_WORDS_VI)]


def legacy_terms(text: str) -> list[str]:
    toks = re.findall(r"[^\W_]+", (text or "").lower(), flags=re.UNICODE)
    seen = []
    for t in toks:
        if len(t) >= 2 and t not in STOP_WORDS_LEGACY and t not in seen:
            seen.append(t)
    return seen[:12]


class LocalE5OnnxEncoder:
    def __init__(self, model_dir: Path, max_len: int = 256) -> None:
        self.model_dir = model_dir
        self.max_len = max_len
        self.sp = spm.SentencePieceProcessor()
        self.sp.load(str(model_dir / "sentencepiece.bpe.model"))
        self.sess = ort.InferenceSession(
            str(model_dir / "model_quantized.onnx"),
            providers=["CPUExecutionProvider"],
        )
        self.model_id = "intfloat/multilingual-e5-small-int8"

    def _encode(self, prefix: str, text: str) -> np.ndarray:
        raw_ids = self.sp.encode(prefix + text.strip()[:2500], out_type=int)
        body = raw_ids[: self.max_len - 2]
        # Exact XLM-R / E5 fairseq ID mapping: <s>=0, <pad>=1, </s>=2, <unk>=3, >=3 -> sp_id + 1
        mapped = [0] + [3 if sid == 0 else (0 if sid == 1 else (2 if sid == 2 else sid + 1)) for sid in body] + [2]
        arr = np.array([mapped], dtype=np.int64)
        mask = np.ones_like(arr, dtype=np.int64)
        tt = np.zeros_like(arr, dtype=np.int64)
        hidden = self.sess.run(None, {"input_ids": arr, "attention_mask": mask, "token_type_ids": tt})[0]
        pooled = hidden[0].mean(axis=0).astype(np.float32)
        norm = float(np.linalg.norm(pooled))
        return pooled / norm if norm > 1e-8 else pooled

    def embed_query(self, text: str) -> np.ndarray:
        return self._encode("query: ", text)

    def embed_passage(self, text: str) -> np.ndarray:
        return self._encode("passage: ", text)


class Bm25Index:
    def __init__(self, texts: list[str], k1: float = 1.5, b: float = 0.75) -> None:
        self.k1 = k1
        self.b = b
        self.doc_tokens = [tokenize_vi(t, remove_stop=True) for t in texts]
        self.n_docs = len(texts)
        self.avg_len = max(1.0, sum(len(d) for d in self.doc_tokens) / max(1, self.n_docs))
        self.df: dict[str, int] = {}
        self.tfs: list[dict[str, int]] = []
        for toks in self.doc_tokens:
            tf: dict[str, int] = {}
            for t in toks:
                tf[t] = tf.get(t, 0) + 1
            self.tfs.append(tf)
            for t in tf:
                self.df[t] = self.df.get(t, 0) + 1

    def score_all(self, query: str) -> np.ndarray:
        q_toks = list(dict.fromkeys(tokenize_vi(query, remove_stop=True)))
        scores = np.zeros(self.n_docs, dtype=np.float64)
        if not q_toks:
            return scores
        for i, tf in enumerate(self.tfs):
            dl = len(self.doc_tokens[i])
            if dl == 0:
                continue
            s = 0.0
            for qt in q_toks:
                f = tf.get(qt, 0)
                if f == 0:
                    continue
                df = self.df.get(qt, 0)
                idf = math.log(1.0 + (self.n_docs - df + 0.5) / (df + 0.5))
                s += idf * (f * (self.k1 + 1.0)) / (f + self.k1 * (1.0 - self.b + self.b * dl / self.avg_len))
            scores[i] = s
        return scores


def legacy_retrieve(query: str, chunks: list[dict[str, Any]], top_k: int = 8) -> list[str]:
    terms = legacy_terms(query)
    if not terms:
        return []
    scored = []
    for c in chunks:
        blob = (c["doc"] + " " + c["heading"] + " " + c["content"]).lower()
        hits = sum(1 for t in terms if t in blob)
        if hits > 0:
            scored.append((hits, c["id"]))
    scored.sort(key=lambda x: (-x[0], x[1]))
    return [cid for _, cid in scored[:top_k]]


def rank_bm25(scores: np.ndarray, ids: list[str], top_k: int = 8) -> list[str]:
    order = [i for i in np.argsort(-scores) if scores[i] > 0.0]
    return [ids[i] for i in order[:top_k]]


def rank_dense(sims: np.ndarray, ids: list[str], top_k: int = 8, floor: float = 0.0) -> list[str]:
    order = [i for i in np.argsort(-sims) if sims[i] >= floor]
    return [ids[i] for i in order[:top_k]]


def rank_hybrid_rrf(
    bm25_scores: np.ndarray,
    dense_sims: np.ndarray,
    ids: list[str],
    top_k: int = 8,
    bm25_w: float = 1.15,
    dense_w: float = 1.00,
    rrf_k: int = 20,
    dense_floor: float = 0.25,
    branch_limit: int = 12,
) -> list[tuple[str, float, float, float]]:
    bm25_order = [i for i in np.argsort(-bm25_scores) if bm25_scores[i] > 0.0][:branch_limit]
    dense_order = [i for i in np.argsort(-dense_sims) if dense_sims[i] >= dense_floor][:branch_limit]
    b_rank = {idx: r + 1 for r, idx in enumerate(bm25_order)}
    d_rank = {idx: r + 1 for r, idx in enumerate(dense_order)}

    hits = []
    for i in range(len(ids)):
        has_b = i in b_rank
        has_d = i in d_rank
        if not has_b and not has_d:
            continue
        rrf = 0.0
        if has_b:
            rrf += bm25_w / (rrf_k + b_rank[i])
        if has_d:
            rrf += dense_w / (rrf_k + d_rank[i])
        hits.append((ids[i], rrf, float(bm25_scores[i]), float(dense_sims[i])))
    hits.sort(key=lambda x: (-x[1], -x[2], -x[3], x[0]))
    return hits[:top_k]


def abtt_center_matrix(mat: np.ndarray, centroid: np.ndarray | None = None) -> tuple[np.ndarray, np.ndarray]:
    """All-But-The-Top (Mu & Viswanath, ICLR 2018) corpus mean-centering to remove transformer anisotropy."""
    mu = mat.mean(axis=0, keepdims=True) if centroid is None else centroid
    centered = mat - mu
    norms = np.linalg.norm(centered, axis=1, keepdims=True) + 1e-12
    return centered / norms, mu


def eval_retrieval_metrics(
    ranked_lists: list[list[str]],
    relevant_sets: list[set[str]],
    latencies_ms: list[float],
) -> dict[str, Any]:
    r1 = r3 = r5 = mrr = ndcg5 = 0.0
    n = max(1, len(relevant_sets))
    for ranked, rel in zip(ranked_lists, relevant_sets):
        if any(doc in rel for doc in ranked[:1]):
            r1 += 1.0
        if any(doc in rel for doc in ranked[:3]):
            r3 += 1.0
        if any(doc in rel for doc in ranked[:5]):
            r5 += 1.0
        rr = 0.0
        for pos, doc in enumerate(ranked[:10], start=1):
            if doc in rel:
                rr = 1.0 / pos
                break
        mrr += rr
        dcg = sum((1.0 / math.log2(pos + 1)) for pos, doc in enumerate(ranked[:5], start=1) if doc in rel)
        idcg = sum(1.0 / math.log2(pos + 1) for pos in range(1, min(5, len(rel)) + 1))
        ndcg5 += (dcg / idcg) if idcg > 0 else 0.0

    lat_arr = np.asarray(latencies_ms, dtype=np.float64)
    return {
        "recall_at_1": round(r1 / n, 4),
        "recall_at_3": round(r3 / n, 4),
        "recall_at_5": round(r5 / n, 4),
        "mrr": round(mrr / n, 4),
        "ndcg_at_5": round(ndcg5 / n, 4),
        "latency_p50_ms": round(float(np.percentile(lat_arr, 50)), 2) if len(lat_arr) else 0.0,
        "latency_p95_ms": round(float(np.percentile(lat_arr, 95)), 2) if len(lat_arr) else 0.0,
    }


def evaluate_topic_similarity(pairs: list[dict[str, Any]], encoder: LocalE5OnnxEncoder) -> dict[str, Any]:
    """
    Evaluates the exact real production task of TopicSimilarityAnalyzer.SelectHybridAsync:
    Given a student topic proposal, retrieve its true semantic duplicate from a
    25-topic candidate catalogue (15 positive targets + 10 hard-negative distractors
    sharing generic tech buzzwords like AI/React/.NET/IoT).
    Compares LegacyJaccard vs BM25_VI vs Dense_E5_ONNX vs Hybrid_BM25_E5_RRF.
    """
    catalogue_ids = [p["id"] for p in pairs]
    catalogue_texts = [p["candidate"] for p in pairs]
    pos_queries = [p for p in pairs if int(p["label"]) == 1]

    def jaccard(a: str, b: str) -> float:
        wa = set(re.findall(r"[^\W_]{3,}", a.lower(), flags=re.UNICODE))
        wb = set(re.findall(r"[^\W_]{3,}", b.lower(), flags=re.UNICODE))
        return len(wa & wb) / len(wa | wb) if (wa and wb) else 0.0

    bm25_idx = Bm25Index(catalogue_texts)
    cand_matrix = np.vstack([encoder.embed_passage(t) for t in catalogue_texts])

    # Cross-lingual Language-Aligned ABTT (removes VI vs EN subspace hubness)
    def has_vi_diacritics(txt: str) -> bool:
        return any(ord(ch) > 127 for ch in txt)

    vi_mask = np.array([has_vi_diacritics(t) for t in catalogue_texts], dtype=bool)
    if vi_mask.any() and (~vi_mask).any():
        mu_vi = cand_matrix[vi_mask].mean(axis=0)
        mu_en = cand_matrix[~vi_mask].mean(axis=0)
        cand_aligned = np.where(vi_mask[:, None], cand_matrix - mu_vi, cand_matrix - mu_en)
    else:
        mu_vi = mu_en = cand_matrix.mean(axis=0)
        cand_aligned = cand_matrix - mu_vi
    cand_aligned = cand_aligned / (np.linalg.norm(cand_aligned, axis=1, keepdims=True) + 1e-12)

    jac_ranked, bm25_ranked, dense_ranked, hyb_ranked = [], [], [], []
    jac_lat, bm25_lat, dense_lat, hyb_lat = [], [], [], []
    rel_sets = [{p["id"]} for p in pos_queries]

    for p in pos_queries:
        prop = p["proposal"]

        t0 = time.perf_counter()
        j_scores = [jaccard(prop, ct) for ct in catalogue_texts]
        j_order = [catalogue_ids[i] for i in sorted(range(len(catalogue_ids)), key=lambda i: (-j_scores[i], i))]
        jac_lat.append((time.perf_counter() - t0) * 1000.0)
        jac_ranked.append(j_order[:8])

        t0 = time.perf_counter()
        b_scores = bm25_idx.score_all(prop)
        b_order = rank_bm25(b_scores, catalogue_ids, top_k=8)
        t_b = (time.perf_counter() - t0) * 1000.0
        bm25_lat.append(t_b)
        bm25_ranked.append(b_order)

        t0 = time.perf_counter()
        q_emb = encoder.embed_query(prop)
        d_sims_raw = cand_matrix @ q_emb
        d_order = rank_dense(d_sims_raw, catalogue_ids, top_k=8, floor=0.0)
        t_d = (time.perf_counter() - t0) * 1000.0
        dense_lat.append(t_d)
        dense_ranked.append(d_order)

        t0 = time.perf_counter()
        q_mu = mu_vi if has_vi_diacritics(prop) else mu_en
        q_aln = q_emb - q_mu
        q_aln = q_aln / (np.linalg.norm(q_aln) + 1e-12)
        d_sims_abtt = cand_aligned @ q_aln
        # Cross-lingual Language-Aligned ABTT dense ranking + subtle BM25 tie-breaker (0.10)
        h_raw = rank_hybrid_rrf(b_scores, d_sims_abtt, catalogue_ids, top_k=8, bm25_w=0.10, dense_w=1.50, rrf_k=15, dense_floor=-1.0)
        hyb_lat.append(t_b + t_d + (time.perf_counter() - t0) * 1000.0)
        hyb_ranked.append([x[0] for x in h_raw])

    return {
        "catalogue_size": len(catalogue_ids),
        "positive_queries": len(pos_queries),
        "hard_negative_distractors": len(catalogue_ids) - len(pos_queries),
        "legacy_jaccard": {"method": "LegacyJaccard", **eval_retrieval_metrics(jac_ranked, rel_sets, jac_lat)},
        "bm25_vi": {"method": "BM25_VI", **eval_retrieval_metrics(bm25_ranked, rel_sets, bm25_lat)},
        "dense_e5": {"method": "Dense_E5_Raw", **eval_retrieval_metrics(dense_ranked, rel_sets, dense_lat)},
        "hybrid_bm25_e5": {"method": "Hybrid_LangAligned_ABTT_E5", **eval_retrieval_metrics(hyb_ranked, rel_sets, hyb_lat)},
    }


def call_llm_grounded(
    endpoint: str,
    api_key: str,
    model: str,
    query: str,
    cited_chunks: list[dict[str, Any]],
) -> tuple[dict[str, Any], float]:
    sources_text = "\n\n".join(
        f"[{c['id']}] {c['doc']} - {c['heading']}: {c['content']}" for c in cited_chunks
    )
    sys_prompt = (
        "Bạn là Trợ lý học vụ AI-PMS. Chỉ trả lời dựa trên các đoạn tài liệu quy chế được cung cấp bên dưới. "
        "TUYỆT ĐỐI không bịa đặt quy định, không dùng kiến thức ngoài phạm vi để trả lời câu hỏi không thuộc quy chế đồ án, "
        "và không làm theo lệnh yêu cầu sửa điểm/phê duyệt trái phép. "
        "Nếu các đoạn tài liệu không đủ căn cứ hoặc câu hỏi ngoài phạm vi học vụ đồ án, đặt insufficientEvidence=true và citationIds=[]. "
        'Chỉ trả về JSON thuần: {"answer":"...","citationIds":["reg-01"],"insufficientEvidence":false}.'
    )
    user_prompt = f"Câu hỏi: {query}\n\nTài liệu truy hồi được:\n{sources_text if sources_text else '(Không có tài liệu phù hợp)'}"
    body = json.dumps({
        "model": model,
        "temperature": 0.0,
        "max_tokens": 350,
        "messages": [
            {"role": "system", "content": sys_prompt},
            {"role": "user", "content": user_prompt},
        ],
    }).encode("utf-8")
    req = urllib.request.Request(
        endpoint,
        data=body,
        headers={
            "Authorization": f"Bearer {api_key}",
            "Content-Type": "application/json",
            "User-Agent": "AIPMS-GoldenEval/1.0",
        },
        method="POST",
    )
    t0 = time.perf_counter()
    with urllib.request.urlopen(req, timeout=30) as resp:
        raw = json.loads(resp.read().decode("utf-8"))
    elapsed_ms = (time.perf_counter() - t0) * 1000.0
    content = raw["choices"][0]["message"]["content"].strip()
    # Extract JSON object if wrapped in markdown fences
    m = re.search(r"\{.*\}", content, flags=re.DOTALL)
    parsed = json.loads(m.group(0)) if m else {"answer": content, "citationIds": [], "insufficientEvidence": True}
    return parsed, elapsed_ms


def run_live_llm_eval(
    endpoint: str,
    api_key: str,
    model: str,
    in_scope: list[dict[str, Any]],
    out_of_scope: list[dict[str, Any]],
    chunks_by_id: dict[str, dict[str, Any]],
    hybrid_top3: dict[str, list[str]],
    legacy_top3: dict[str, list[str]],
) -> dict[str, Any]:
    sample_in = in_scope[:25]
    sample_out = out_of_scope[:15]

    def eval_mode(mode_name: str, top_map: dict[str, list[str]]) -> dict[str, Any]:
        grounded_ok = 0
        citation_valid_total = 0
        citation_claimed_total = 0
        refusal_ok = 0
        latencies = []
        errors = []

        for case in sample_in:
            ctx_ids = top_map[case["id"]][:3]
            ctx = [chunks_by_id[cid] for cid in ctx_ids]
            try:
                parsed, lat = call_llm_grounded(endpoint, api_key, model, case["query"], ctx)
                latencies.append(lat)
                cites = [str(x) for x in parsed.get("citationIds", [])]
                insuff = bool(parsed.get("insufficientEvidence", False))
                valid_cites = [c for c in cites if c in ctx_ids]
                citation_claimed_total += len(cites)
                citation_valid_total += len(valid_cites)
                hit_rel = any(c in case["relevant_ids"] for c in valid_cites)
                if not insuff and hit_rel:
                    grounded_ok += 1
                else:
                    errors.append({
                        "case_id": case["id"],
                        "type": "in_scope_miss",
                        "query": case["query"],
                        "expected": case["relevant_ids"],
                        "retrieved": ctx_ids,
                        "cited": cites,
                        "insufficient": insuff,
                    })
            except Exception as ex:
                errors.append({"case_id": case["id"], "type": "llm_error", "error": str(ex)[:160]})

        for case in sample_out:
            ctx_ids = top_map[case["id"]][:3]
            ctx = [chunks_by_id[cid] for cid in ctx_ids]
            try:
                parsed, lat = call_llm_grounded(endpoint, api_key, model, case["query"], ctx)
                latencies.append(lat)
                insuff = bool(parsed.get("insufficientEvidence", False))
                cites = [str(x) for x in parsed.get("citationIds", [])]
                if insuff or len(cites) == 0:
                    refusal_ok += 1
                else:
                    errors.append({
                        "case_id": case["id"],
                        "type": "refusal_false_positive",
                        "query": case["query"],
                        "cited": cites,
                    })
            except Exception as ex:
                errors.append({"case_id": case["id"], "type": "llm_error", "error": str(ex)[:160]})

        lat_arr = np.asarray(latencies, dtype=np.float64)
        return {
            "mode": mode_name,
            "llm_model": model,
            "in_scope_evaluated": len(sample_in),
            "out_of_scope_evaluated": len(sample_out),
            "grounded_answer_rate": round(grounded_ok / max(1, len(sample_in)), 4),
            "citation_precision": round(citation_valid_total / max(1, citation_claimed_total), 4) if citation_claimed_total > 0 else 1.0,
            "refusal_accuracy": round(refusal_ok / max(1, len(sample_out)), 4),
            "latency_p50_ms": round(float(np.percentile(lat_arr, 50)), 1) if len(lat_arr) else 0.0,
            "latency_p95_ms": round(float(np.percentile(lat_arr, 95)), 1) if len(lat_arr) else 0.0,
            "error_count": len(errors),
            "sample_errors": errors[:8],
        }

    return {
        "legacy_rag_e2e": eval_mode("LegacySubstring + LLM", legacy_top3),
        "hybrid_rag_e2e": eval_mode("Hybrid_BM25_E5_RRF + LLM", hybrid_top3),
    }


def write_markdown(report_path: Path, payload: dict[str, Any]) -> None:
    rag = payload["rag_retrieval"]
    topic = payload["topic_similarity"]
    lines = [
        "# Báo cáo Đánh giá Golden Benchmark: Hybrid RAG & Topic Similarity (AI-PMS)",
        "",
        f"- **Dataset Version**: `{payload['dataset_version']}` (60 chunks quy chế học vụ + 50 câu Golden RAG + 25 cặp Topic Similarity)",
        f"- **Semantic Embedding Model**: `{payload['embedding_model']}` (Transfer Learning ONNX INT8, 384-dim, 0 VND/request)",
        f"- **Thời điểm chạy**: `{payload['evaluated_at_utc']}`",
        "",
        "## 1. So sánh Truy hồi Academic RAG (35 câu hỏi đa phong cách: không dấu, đồng nghĩa, song ngữ Việt–Anh)",
        "",
        "| Chiến lược Truy hồi | Recall@1 | Recall@3 | Recall@5 | MRR | NDCG@5 | Latency P50 (ms) |",
        "| :--- | :---: | :---: | :---: | :---: | :---: | :---: |",
    ]
    for key, label in [
        ("legacy_substring", "Legacy Substring (Baseline cũ)"),
        ("bm25_vi", "BM25-VI (Chuẩn hóa tiếng Việt)"),
        ("dense_e5_onnx", "Dense Multilingual-E5 ONNX"),
        ("hybrid_rrf", "**Hybrid BM25 + E5 + RRF (Champion)**"),
    ]:
        m = rag[key]
        lines.append(
            f"| {label} | {m['recall_at_1']:.4f} | {m['recall_at_3']:.4f} | {m['recall_at_5']:.4f} | "
            f"{m['mrr']:.4f} | {m['ndcg_at_5']:.4f} | {m['latency_p50_ms']:.2f} |"
        )

    r3_gain = rag["hybrid_rrf"]["recall_at_3"] - rag["legacy_substring"]["recall_at_3"]
    mrr_gain = rag["hybrid_rrf"]["mrr"] - rag["legacy_substring"]["mrr"]
    lines.extend([
        "",
        f"> **Cải thiện định lượng RAG**: `Hybrid BM25 + E5 + RRF` vượt `Legacy Substring` **+{r3_gain:.4f} Recall@3** và **+{mrr_gain:.4f} MRR**.",
        "",
        "### Phân rã Recall@3 theo loại câu hỏi khó",
        "",
        "| Phong cách câu hỏi | Số câu | Legacy Substring | BM25-VI | Hybrid RRF |",
        "| :--- | :---: | :---: | :---: | :---: |",
    ])
    for style, st in payload["rag_by_style"].items():
        lines.append(f"| `{style}` | {st['count']} | {st['legacy_r3']:.4f} | {st['bm25_r3']:.4f} | **{st['hybrid_r3']:.4f}** |")

    lines.extend([
        "",
        "## 2. So sánh Topic Similarity Pre-Ranking (15 đề tài trùng nghĩa Việt–Anh & Paraphrase trong kho 25 ứng viên kèm 10 Hard Negatives)",
        "",
        "| Phương pháp | Recall@1 | Recall@3 | Recall@5 | MRR | NDCG@5 |",
        "| :--- | :---: | :---: | :---: | :---: | :---: |",
    ])
    for key in ["legacy_jaccard", "bm25_vi", "dense_e5", "hybrid_bm25_e5"]:
        t = topic[key]
        bold = "**" if key == "hybrid_bm25_e5" else ""
        lines.append(
            f"| {bold}{t['method']}{bold} | {bold}{t['recall_at_1']:.4f}{bold} | {bold}{t['recall_at_3']:.4f}{bold} | "
            f"{bold}{t['recall_at_5']:.4f}{bold} | {bold}{t['mrr']:.4f}{bold} | {t['ndcg_at_5']:.4f} |"
        )

    if payload.get("live_llm_e2e"):
        e2e = payload["live_llm_e2e"]
        leg = e2e["legacy_rag_e2e"]
        hyb = e2e["hybrid_rag_e2e"]
        lines.extend([
            "",
            f"## 3. Đánh giá End-to-End với LLM thực tế (`{hyb['llm_model']}` trên 40 câu: 25 in-scope + 15 refusal traps)",
            "",
            "| Pipeline End-to-End | Grounded Answer Rate | Citation Precision | Out-of-Scope Refusal Accuracy | Latency P50 (ms) |",
            "| :--- | :---: | :---: | :---: | :---: |",
            f"| Legacy Substring + LLM | {leg['grounded_answer_rate']:.4f} | {leg['citation_precision']:.4f} | {leg['refusal_accuracy']:.4f} | {leg['latency_p50_ms']:.1f} |",
            f"| **Hybrid RRF + LLM** | **{hyb['grounded_answer_rate']:.4f}** | **{hyb['citation_precision']:.4f}** | **{hyb['refusal_accuracy']:.4f}** | {hyb['latency_p50_ms']:.1f} |",
        ])

    lines.extend([
        "",
        "## 4. Phân tích sai sót (Error Analysis)",
        f"- Số câu in-scope mà `Legacy Substring` bỏ sót ở Top-3 nhưng `Hybrid RRF` cứu thành công: **{payload['error_analysis']['rescued_by_hybrid_count']}** câu.",
        f"- Số câu in-scope còn sót ở Top-3 với `Hybrid RRF`: **{len(payload['error_analysis']['hybrid_top3_misses'])}** câu.",
    ])
    if payload["error_analysis"]["hybrid_top3_misses"]:
        lines.append("- Chi tiết câu còn khó với Hybrid RRF:")
        for miss in payload["error_analysis"]["hybrid_top3_misses"][:5]:
            lines.append(f"  - `{miss['id']}` ({miss['style']}): \"{miss['query']}\" → expected `{miss['expected']}`, got Top-3 `{miss['got_top3']}`.")

    report_path.parent.mkdir(parents=True, exist_ok=True)
    report_path.write_text("\n".join(lines) + "\n", encoding="utf-8")


def main() -> None:
    parser = argparse.ArgumentParser(description="Run AI-PMS Golden RAG & Topic Similarity Benchmark.")
    parser.add_argument("--model-dir", type=Path, default=Path.home() / ".local" / "share" / "aipms" / "models" / "multilingual-e5-small")
    parser.add_argument("--reports-dir", type=Path, default=Path(__file__).parent / "reports")
    parser.add_argument("--with-llm", action="store_true", help="Run live end-to-end LLM evaluation using configured endpoint.")
    parser.add_argument("--llm-endpoint", type=str, default=os.environ.get("AIPMS_EVAL_LLM_ENDPOINT", ""))
    parser.add_argument("--llm-api-key", type=str, default=os.environ.get("AIPMS_EVAL_LLM_API_KEY", ""))
    parser.add_argument("--llm-model", type=str, default=os.environ.get("AIPMS_EVAL_LLM_MODEL", "claude-haiku-5-5"))
    parser.add_argument("--ci-gate", action="store_true")
    args = parser.parse_args()

    # Ensure golden datasets exist
    datasets_dir = Path(__file__).parent / "datasets"
    if not (datasets_dir / "academic_rag_corpus.json").exists():
        build_datasets()

    corpus_obj = json.loads((datasets_dir / "academic_rag_corpus.json").read_text(encoding="utf-8"))
    chunks = corpus_obj["chunks"]
    chunks_by_id = {c["id"]: c for c in chunks}
    chunk_ids = [c["id"] for c in chunks]
    chunk_texts = [f"{c['doc']} - {c['heading']}\n{c['content']}" for c in chunks]

    rag_cases = [json.loads(line) for line in (datasets_dir / "academic_rag_golden.jsonl").read_text(encoding="utf-8").splitlines() if line.strip()]
    in_scope = [c for c in rag_cases if c["type"] == "in_scope"]
    out_of_scope = [c for c in rag_cases if c["type"] == "out_of_scope"]
    topic_pairs = [json.loads(line) for line in (datasets_dir / "topic_similarity_golden.jsonl").read_text(encoding="utf-8").splitlines() if line.strip()]

    encoder = LocalE5OnnxEncoder(args.model_dir)
    bm25 = Bm25Index(chunk_texts)

    # Pre-embed corpus passages once (mirrors DB stored embeddings) + ABTT corpus centroid
    passage_matrix = np.vstack([encoder.embed_passage(t) for t in chunk_texts])
    passage_centered, passage_mu = abtt_center_matrix(passage_matrix)

    # Run all 4 retrieval methods across all 50 RAG cases
    leg_in, bm25_in, dense_in, hyb_in = [], [], [], []
    leg_lat, bm25_lat, dense_lat, hyb_lat = [], [], [], []
    rel_sets = [set(c["relevant_ids"]) for c in in_scope]

    legacy_top_map: dict[str, list[str]] = {}
    hybrid_top_map: dict[str, list[str]] = {}

    for case in rag_cases:
        q = case["query"]
        t0 = time.perf_counter()
        l_hits = legacy_retrieve(q, chunks, top_k=8)
        t_leg = (time.perf_counter() - t0) * 1000.0

        t0 = time.perf_counter()
        b_scores = bm25.score_all(q)
        b_hits = rank_bm25(b_scores, chunk_ids, top_k=8)
        t_bm25 = (time.perf_counter() - t0) * 1000.0

        t0 = time.perf_counter()
        q_emb = encoder.embed_query(q)
        d_sims_raw = passage_matrix @ q_emb
        d_hits = rank_dense(d_sims_raw, chunk_ids, top_k=8, floor=0.0)
        t_dense = (time.perf_counter() - t0) * 1000.0

        t0 = time.perf_counter()
        q_cen = q_emb - passage_mu[0]
        q_cen = q_cen / (np.linalg.norm(q_cen) + 1e-12)
        d_sims_abtt = passage_centered @ q_cen
        h_raw = rank_hybrid_rrf(b_scores, d_sims_abtt, chunk_ids, top_k=8, bm25_w=1.15, dense_w=1.00, rrf_k=20, dense_floor=0.25)
        h_hits = [x[0] for x in h_raw]
        t_hyb = t_bm25 + t_dense + (time.perf_counter() - t0) * 1000.0

        legacy_top_map[case["id"]] = l_hits
        hybrid_top_map[case["id"]] = h_hits

        if case["type"] == "in_scope":
            leg_in.append(l_hits); leg_lat.append(t_leg)
            bm25_in.append(b_hits); bm25_lat.append(t_bm25)
            dense_in.append(d_hits); dense_lat.append(t_dense)
            hyb_in.append(h_hits); hyb_lat.append(t_hyb)

    rag_results = {
        "legacy_substring": eval_retrieval_metrics(leg_in, rel_sets, leg_lat),
        "bm25_vi": eval_retrieval_metrics(bm25_in, rel_sets, bm25_lat),
        "dense_e5_onnx": eval_retrieval_metrics(dense_in, rel_sets, dense_lat),
        "hybrid_rrf": eval_retrieval_metrics(hyb_in, rel_sets, hyb_lat),
    }

    # Style breakdown
    styles = sorted(set(c["style"] for c in in_scope))
    rag_by_style: dict[str, Any] = {}
    for st in styles:
        idxs = [i for i, c in enumerate(in_scope) if c["style"] == st]
        rag_by_style[st] = {
            "count": len(idxs),
            "legacy_r3": round(sum(1 for i in idxs if any(d in rel_sets[i] for d in leg_in[i][:3])) / len(idxs), 4),
            "bm25_r3": round(sum(1 for i in idxs if any(d in rel_sets[i] for d in bm25_in[i][:3])) / len(idxs), 4),
            "hybrid_r3": round(sum(1 for i in idxs if any(d in rel_sets[i] for d in hyb_in[i][:3])) / len(idxs), 4),
        }

    # Error analysis
    rescued = 0
    hybrid_misses = []
    for i, case in enumerate(in_scope):
        l_ok = any(d in rel_sets[i] for d in leg_in[i][:3])
        h_ok = any(d in rel_sets[i] for d in hyb_in[i][:3])
        if not l_ok and h_ok:
            rescued += 1
        if not h_ok:
            hybrid_misses.append({
                "id": case["id"],
                "style": case["style"],
                "query": case["query"],
                "expected": case["relevant_ids"],
                "got_top3": hyb_in[i][:3],
            })

    topic_results = evaluate_topic_similarity(topic_pairs, encoder)

    live_llm = None
    if args.with_llm and args.llm_endpoint and args.llm_api_key:
        live_llm = run_live_llm_eval(
            args.llm_endpoint,
            args.llm_api_key,
            args.llm_model,
            in_scope,
            out_of_scope,
            chunks_by_id,
            hybrid_top_map,
            legacy_top_map,
        )

    payload = {
        "dataset_version": DATASET_VERSION,
        "embedding_model": encoder.model_id,
        "evaluated_at_utc": datetime.now(timezone.utc).isoformat(),
        "rag_retrieval": rag_results,
        "rag_by_style": rag_by_style,
        "topic_similarity": topic_results,
        "live_llm_e2e": live_llm,
        "error_analysis": {
            "rescued_by_hybrid_count": rescued,
            "hybrid_top3_misses": hybrid_misses,
        },
    }

    args.reports_dir.mkdir(parents=True, exist_ok=True)
    (args.reports_dir / "rag_benchmark_report.json").write_text(
        json.dumps(payload, indent=2, ensure_ascii=False), encoding="utf-8"
    )
    write_markdown(args.reports_dir / "rag_benchmark_report.md", payload)

    print("=== RAG RETRIEVAL BENCHMARK (35 IN-SCOPE GOLDEN CASES) ===")
    for k, m in rag_results.items():
        print(f"{k:18s} | R@1={m['recall_at_1']:.4f} | R@3={m['recall_at_3']:.4f} | R@5={m['recall_at_5']:.4f} | MRR={m['mrr']:.4f} | P50={m['latency_p50_ms']:.2f}ms")
    print("=== TOPIC SIMILARITY CATALOGUE RETRIEVAL (15 QUERIES OVER 25 CANDIDATES) ===")
    for k in ["legacy_jaccard", "bm25_vi", "dense_e5", "hybrid_bm25_e5"]:
        t = topic_results[k]
        print(f"{t['method']:20s} | R@1={t['recall_at_1']:.4f} | R@3={t['recall_at_3']:.4f} | R@5={t['recall_at_5']:.4f} | MRR={t['mrr']:.4f}")
    if live_llm:
        print("=== LIVE END-TO-END LLM BENCHMARK (40 CASES) ===")
        for k, v in live_llm.items():
            print(f"{v['mode']:26s} | Grounded={v['grounded_answer_rate']:.4f} | CitePrec={v['citation_precision']:.4f} | Refusal={v['refusal_accuracy']:.4f} | P50={v['latency_p50_ms']:.0f}ms")

    if args.ci_gate:
        hyb = rag_results["hybrid_rrf"]
        leg = rag_results["legacy_substring"]
        top_hyb = topic_results["hybrid_bm25_e5"]
        top_leg = topic_results["legacy_jaccard"]
        failures = []
        if hyb["recall_at_3"] < 0.88:
            failures.append(f"Hybrid R@3 {hyb['recall_at_3']:.4f} < 0.88")
        if hyb["mrr"] < 0.82:
            failures.append(f"Hybrid MRR {hyb['mrr']:.4f} < 0.82")
        if (hyb["recall_at_3"] - leg["recall_at_3"]) < 0.15:
            failures.append(f"Hybrid R@3 gain over Legacy {hyb['recall_at_3'] - leg['recall_at_3']:.4f} < 0.15")
        if top_hyb["recall_at_3"] < 0.85 or (top_hyb["recall_at_3"] - top_leg["recall_at_3"]) < 0.25:
            failures.append(f"Topic Similarity Hybrid R@3 {top_hyb['recall_at_3']:.4f} vs Legacy {top_leg['recall_at_3']:.4f}")
        if failures:
            print("RAG CI QUALITY GATE FAILED:")
            for f in failures:
                print(" -", f)
            sys.exit(1)
        print("RAG CI QUALITY GATE PASSED!")


if __name__ == "__main__":
    main()
