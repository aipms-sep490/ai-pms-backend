# Báo cáo Huấn luyện & Đánh giá Mô hình ML Dự báo Rủi ro Tiến độ AI-PMS

- **Model Version**: `ONNX_ENSEMBLE_V1` (`SoftVotingEnsemble: LogisticRegression + RandomForest + GradientBoosting`)
- **Feature Version**: `FEATURE_SET_2.0` (14 đặc trưng vận hành)
- **Data Augmentation**: `Borderline-SMOTE + BoundedGaussianJitter` *(áp dụng nghiêm ngặt trong training fold của 5-Fold Stratified CV — zero data leakage)*
- **ONNX Artifact**: `progress_risk_ensemble.onnx` (2583.7 KB, parity max diff = `1.9e-07`)

## 1. Phân bố tập dữ liệu
- Tổng mẫu: **2400** (Train/CV 80%: **1920**, Held-Out Test 20%: **480**)
- Phân bố lớp (Imbalanced thực tế): `{'LOW': 1008, 'MEDIUM': 720, 'HIGH': 432, 'CRITICAL': 240}`

## 2. So sánh hiệu năng trên tập Held-Out Test (480 mẫu độc lập)

| Mô hình | Accuracy | Macro-F1 | Weighted-F1 | ROC-AUC (OvR) | Brier Score |
| :--- | :---: | :---: | :---: | :---: | :---: |
| RuleBasedBaseline | 0.6542 | 0.5953 | 0.6544 | — | — |
| LogisticRegression | 0.9083 | 0.9009 | 0.9089 | 0.9895 | 0.1307 |
| RandomForest | 0.9062 | 0.9013 | 0.9079 | 0.9866 | 0.1519 |
| GradientBoosting | 0.9271 | 0.9228 | 0.9278 | 0.9903 | 0.1219 |
| HistGradientBoosting | 0.9250 | 0.9185 | 0.9261 | 0.9903 | 0.1249 |
| XGBoost | 0.9208 | 0.9136 | 0.9218 | 0.9911 | 0.1170 |
| LightGBM | 0.9104 | 0.9025 | 0.9118 | 0.9900 | 0.1379 |
| **SoftVotingEnsemble** | **0.9125** | **0.9074** | **0.9137** | **0.9909** | **0.1192** |

> **Kết quả cải thiện cốt lõi**: Champion `SoftVotingEnsemble` vượt `RuleBasedBaseline` **+0.3121 Macro-F1** và **+0.2583 Accuracy**, đạt **ROC-AUC = 0.9909** và **Brier Score = 0.1192**.

## 3. Kết quả chi tiết từng lớp rủi ro (Champion Ensemble)

| Mức rủi ro | Precision | Recall | F1-Score | Support |
| :--- | :---: | :---: | :---: | :---: |
| `LOW` | 0.9895 | 0.9307 | 0.9592 | 202 |
| `MEDIUM` | 0.8699 | 0.8819 | 0.8759 | 144 |
| `HIGH` | 0.8125 | 0.9070 | 0.8571 | 86 |
| `CRITICAL` | 0.9375 | 0.9375 | 0.9375 | 48 |

## 4. Độ quan trọng đặc trưng (SHAP Global Feature Importance)

| Hạng | Feature | Ý nghĩa nghiệp vụ | Mean \|SHAP\| | Trọng số chuẩn hóa |
| :---: | :--- | :--- | :---: | :---: |
| 1 | `task_completion_rate` | Tỉ lệ hoàn thành tổng thể công việc | 0.05648 | 13.6% |
| 2 | `missing_deliverable_ratio` | Tỉ lệ hạng mục đến hạn chưa có phiên bản | 0.05304 | 12.8% |
| 3 | `overdue_task_ratio` | Tỉ lệ công việc quá hạn | 0.04740 | 11.4% |
| 4 | `milestone_completion_rate` | Tỉ lệ hoàn thành mốc tiến độ | 0.04450 | 10.7% |
| 5 | `repeated_return_ratio` | Tỉ lệ công việc bị trả lại >= 2 lần | 0.04232 | 10.2% |
| 6 | `stale_task_ratio` | Tỉ lệ công việc không cập nhật quá 7 ngày | 0.04153 | 10.0% |
| 7 | `blocked_task_ratio` | Tỉ lệ công việc bị vướng mắc (BLOCKED) | 0.03490 | 8.4% |
| 8 | `meeting_frequency_count` | Tần suất họp nhóm trong 30 ngày | 0.03055 | 7.4% |
| 9 | `milestone_delay_days` | Số ngày trễ của mốc tiến độ | 0.02898 | 7.0% |
| 10 | `unassigned_task_ratio` | Tỉ lệ công việc chưa phân công | 0.01055 | 2.5% |
| 11 | `average_task_delay_days` | Số ngày trễ trung bình của công việc | 0.00971 | 2.3% |
| 12 | `deadline_coverage_ratio` | Độ phủ thiết lập hạn hoàn thành công việc | 0.00658 | 1.6% |
| 13 | `missed_meeting_count` | Số buổi họp ghi nhận vắng mặt | 0.00431 | 1.0% |
| 14 | `milestone_near_due_count` | Số mốc tiến độ sắp đến hạn (<= 7 ngày) | 0.00403 | 1.0% |

## 5. Phân tích sai sót (Error Analysis)
- Tổng mẫu dự đoán sai trên Held-Out Test: **42 / 480**.
- Sai sót ở **ranh giới liền kề** (vd `MEDIUM ↔ HIGH`, `LOW ↔ MEDIUM`): **42** (100.0% tổng số lỗi).
- Sai sót nhảy cách ≥ 2 bậc (nghiêm trọng): **0**.
- Các cặp nhầm lẫn phổ biến: `{'MEDIUM -> HIGH': 15, 'LOW -> MEDIUM': 14, 'HIGH -> MEDIUM': 5, 'HIGH -> CRITICAL': 3, 'CRITICAL -> HIGH': 3, 'MEDIUM -> LOW': 2}`.
- **Nguyên nhân gốc & Biện pháp kiểm soát trong hệ thống**: Phần lớn lỗi nằm ở vùng biên khi rủi ro tiềm ẩn sát ngưỡng chuyển lớp (do phương sai tự nhiên của dự án sinh viên). Trong production (.NET `ProgressRiskEnricher`), AI-PMS áp dụng cơ chế **Hybrid Safety Guardrail** (không cho phép hạ xuống `LOW` khi `blocked_task_ratio >= 0.40` hoặc `overdue_task_ratio >= 0.50`) và hiển thị trực tiếp **phân bố xác suất 4 lớp** thay vì chỉ 1 nhãn cứng.

## 6. Kiểm chứng trên dữ liệu đồ án thật từ SQL Staging (`AI_PMS`)
- Số đồ án thật trích xuất: **10**
- Phân bố dự đoán ML Ensemble trên đồ án thật: `{'LOW': 3, 'MEDIUM': 1, 'HIGH': 5, 'CRITICAL': 1}`
- Phân bố Rule Baseline trên cùng đồ án thật: `{'LOW': 2, 'MEDIUM': 1, 'HIGH': 0, 'CRITICAL': 7}`
- Tỉ lệ đồng thuận nhãn giữa ML và Rule trên tập thật: **40.0%**
