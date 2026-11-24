# BrewForge Machine Learning Pipeline (`BrewForge-FinOpt-v2.1` & `BrewForge-SensoryTwin-v2.0`)

Thư mục này chứa pipeline dữ liệu và file huấn luyện mô hình học máy phục vụ thống kê tài chính, dự báo cầu, kiểm soát hao hụt nguyên liệu và tối ưu hóa dòng tiền / chi phí BOM cho chuỗi đồ uống BrewForge.

## Cấu Trúc Thư Mục
- `generate_dataset.py`: Sinh bộ dữ liệu giao dịch & vận hành chuỗi đa chi nhánh (3 chi nhánh × 10 món × 108 ngày = **3.240 dòng**) lưu tại `ml/data/brewforge_financial_dataset.csv` cùng bảng giá nguyên liệu `ml/data/ingredient_cost_catalog.json`.
- `train_cost_cashflow_model.py`: Huấn luyện 3 đầu mô hình hồi quy chính quy hóa (Multi-Head Ridge Regression) + Bộ tối ưu định giá & mẻ sơ chế:
  1. `demandPredictor`: Dự báo sản lượng ly bán ra theo lưu lượng chi nhánh, thời tiết, cuối tuần, giá bán và tỷ lệ nhân sự đạt chứng chỉ.
  2. `spoilageWastePredictor`: Dự báo tỷ lệ hao hụt/hủy nguyên liệu theo hạn sử dụng (`shelf_life_hours`), số lần chia mẻ sơ chế (`batch_prep_count`) và tay nghề nhân sự.
  3. `cashflowForecaster`: Dự báo dòng tiền ròng (Net Cashflow) theo doanh thu, COGS, hao hụt, nhân công và định phí.
  4. `bomOptimizations`: Tính toán giá bán tối ưu theo độ co giãn cầu-giá và số mẻ sơ chế tối ưu để cắt giảm 8–18% chi phí hủy hàng.
- `artifacts/brewforge_finopt_model.json`: Trọng số mô hình sau khi huấn luyện (được đồng bộ tự động vào Backend tại `BrewForge-Backend/src/BrewForge.Infrastructure/Persistence/Seed/brewforge_finopt_model.json`).
- `artifacts/training_metrics_report.json`: Báo cáo các chỉ số đánh giá ($R^2$, MAE, RMSE, MAPE) trên tập Train/Test.

## Cách Chạy Huấn Luyện Lại Mô Hình
```bash
# 1. Sinh dữ liệu vận hành mới
python3 ml/generate_dataset.py

# 2. Huấn luyện mô hình & xuất trọng số sang Backend
python3 ml/train_cost_cashflow_model.py
```

