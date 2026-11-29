# Báo cáo Đánh giá Golden Benchmark: Hybrid RAG & Topic Similarity (AI-PMS)

- **Dataset Version**: `GOLDEN_EVAL_V1.0` (60 chunks quy chế học vụ + 50 câu Golden RAG + 25 cặp Topic Similarity)
- **Semantic Embedding Model**: `intfloat/multilingual-e5-small-int8` (Transfer Learning ONNX INT8, 384-dim, 0 VND/request)
- **Thời điểm chạy**: `2026-11-29T09:13:14.598682+00:00`

## 1. So sánh Truy hồi Academic RAG (35 câu hỏi đa phong cách: không dấu, đồng nghĩa, song ngữ Việt–Anh)

| Chiến lược Truy hồi | Recall@1 | Recall@3 | Recall@5 | MRR | NDCG@5 | Latency P50 (ms) |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: |
| Legacy Substring (Baseline cũ) | 0.5714 | 0.7429 | 0.7714 | 0.6533 | 0.6832 | 0.25 |
| BM25-VI (Chuẩn hóa tiếng Việt) | 0.7143 | 0.9143 | 0.9429 | 0.8167 | 0.8490 | 0.13 |
| Dense Multilingual-E5 ONNX | 0.8286 | 0.8286 | 0.8571 | 0.8405 | 0.8409 | 3.21 |
| **Hybrid BM25 + E5 + RRF (Champion)** | 0.8571 | 0.9143 | 0.9429 | 0.8929 | 0.9055 | 3.39 |

> **Cải thiện định lượng RAG**: `Hybrid BM25 + E5 + RRF` vượt `Legacy Substring` **+0.1714 Recall@3** và **+0.2396 MRR**.

### Phân rã Recall@3 theo loại câu hỏi khó

| Phong cách câu hỏi | Số câu | Legacy Substring | BM25-VI | Hybrid RRF |
| :--- | :---: | :---: | :---: | :---: |
| `bilingual` | 9 | 0.6667 | 0.6667 | **0.6667** |
| `no_diacritic` | 6 | 0.1667 | 1.0000 | **1.0000** |
| `paraphrase` | 20 | 0.9500 | 1.0000 | **1.0000** |

## 2. So sánh Topic Similarity Pre-Ranking (15 đề tài trùng nghĩa Việt–Anh & Paraphrase trong kho 25 ứng viên kèm 10 Hard Negatives)

| Phương pháp | Recall@1 | Recall@3 | Recall@5 | MRR | NDCG@5 |
| :--- | :---: | :---: | :---: | :---: | :---: |
| LegacyJaccard | 0.0667 | 0.2667 | 0.4000 | 0.2050 | 0.2474 |
| BM25_VI | 0.0667 | 0.3333 | 0.3333 | 0.1861 | 0.2175 |
| Dense_E5_Raw | 0.4667 | 0.7333 | 0.7333 | 0.5778 | 0.6175 |
| **Hybrid_LangAligned_ABTT_E5** | **0.4667** | **1.0000** | **1.0000** | **0.7333** | 0.8032 |

## 3. Đánh giá End-to-End với LLM thực tế (`claude-haiku-5-5` trên 40 câu: 25 in-scope + 15 refusal traps)

| Pipeline End-to-End | Grounded Answer Rate | Citation Precision | Out-of-Scope Refusal Accuracy | Latency P50 (ms) |
| :--- | :---: | :---: | :---: | :---: |
| Legacy Substring + LLM | 0.7200 | 1.0000 | 0.9333 | 1874.2 |
| **Hybrid RRF + LLM** | **0.9200** | **1.0000** | **0.9333** | 1809.7 |

## 4. Phân tích sai sót (Error Analysis)
- Số câu in-scope mà `Legacy Substring` bỏ sót ở Top-3 nhưng `Hybrid RRF` cứu thành công: **6** câu.
- Số câu in-scope còn sót ở Top-3 với `Hybrid RRF`: **3** câu.
- Chi tiết câu còn khó với Hybrid RRF:
  - `q14` (bilingual): "Maximum response SLA in working days for supervisors to review proposals and progress reports" → expected `['sup-06']`, got Top-3 `['gate-06', 'team-03', 'gate-01']`.
  - `q17` (bilingual): "Are students allowed to use ChatGPT or generative AI tools in their thesis?" → expected `['top-05']`, got Top-3 `['team-03', 'rep-04', 'eval-04']`.
  - `q30` (bilingual): "Final thesis grade weighting breakdown across supervisor, cold reviewer, and defense committee" → expected `['eval-01']`, got Top-3 `['eval-02', 'sup-01', 'sub-06']`.
