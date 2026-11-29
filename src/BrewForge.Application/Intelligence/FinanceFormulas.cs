namespace BrewForge.Application.Intelligence;

/// <summary>
/// Writes out, with their values, the formulas the finance overview uses. The numbers are the same
/// ones the overview computed; nothing here changes them.
/// </summary>
public static class FinanceFormulas
{
    public sealed record Facts(
        int HistoryDays,
        int Cups,
        decimal Revenue,
        decimal Cogs,
        decimal Waste,
        decimal Labor,
        decimal Fixed,
        decimal AvgPricePerCup,
        decimal AvgBomPerCup,
        decimal AvgLaborPerCup,
        decimal DailyFixed,
        double SpoilageRatePct,
        bool SpoilageFromModel,
        bool HistoryEstimated,
        int ForecastDays,
        decimal ForecastInflow,
        decimal ForecastNet);

    public static IReadOnlyList<FinanceFormulaDto> Build(Facts f)
    {
        var sales = f.HistoryEstimated ? "Ước tính (chưa có bán hàng)" : "Dữ liệu bán hàng";
        var spoilageSource = f.SpoilageFromModel ? "Model hao hụt" : "Công thức dự phòng";
        var days = Math.Max(1, f.HistoryDays);
        var grossProfit = f.Revenue - f.Cogs - f.Waste;
        var net = grossProfit - f.Labor - f.Fixed;
        var marginPct = f.Revenue > 0 ? (double)(grossProfit / f.Revenue) * 100 : 0;
        var contribution = Math.Max(1000m, f.AvgPricePerCup - f.AvgBomPerCup - f.AvgLaborPerCup);
        var breakEven = Math.Ceiling(f.DailyFixed / contribution);
        var avgDailyCups = (double)f.Cups / days;
        var safety = avgDailyCups > 0 ? (avgDailyCups - (double)breakEven) / avgDailyCups * 100 : 0;
        var health = Math.Clamp(Math.Round(45.0 + Math.Round(marginPct, 2) * 0.45 + (net > 0 ? 20.0 : -15.0)
            - f.SpoilageRatePct * 2.5), 15, 99);

        static FormulaInputDto In(string key, string label, decimal value, string unit, string source) =>
            new(key, label, (double)Math.Round(value, 2), unit, source);
        static FormulaInputDto InD(string key, string label, double value, string unit, string source) =>
            new(key, label, Math.Round(value, 2), unit, source);

        return
        [
            new("revenue", "Doanh thu", "Doanh thu",
                "Số ly bán × Giá bán trung bình mỗi ly",
                [In("cups", "Số ly bán", f.Cups, "ly", sales), In("price", "Giá bán TB/ly", f.AvgPricePerCup, "đ", "Bảng giá công thức")],
                (double)f.Revenue, "đ", $"Tiền thu vào trong {days} ngày."),
            new("cogs", "Chi phí", "Giá vốn nguyên liệu (COGS)",
                "Số ly bán × Giá vốn trung bình mỗi ly (định mức BOM + bao bì + điện nước)",
                [In("cups", "Số ly bán", f.Cups, "ly", sales), In("bom", "Giá vốn TB/ly", f.AvgBomPerCup, "đ", "Định mức công thức × giá nguyên liệu")],
                (double)f.Cogs, "đ", "Phần tiền nguyên liệu đi vào ly bán được."),
            new("waste", "Chi phí", "Hao hụt",
                "Giá vốn × Tỷ lệ hao hụt",
                [In("cogs", "Giá vốn", f.Cogs, "đ", "Công thức Giá vốn"), InD("spoilagePct", "Tỷ lệ hao hụt", f.SpoilageRatePct, "%", spoilageSource)],
                (double)f.Waste, "đ", "Nguyên liệu hỏng, quá hạn hoặc làm hỏng phải bỏ."),
            new("grossProfit", "Lợi nhuận", "Lãi gộp",
                "Doanh thu − Giá vốn − Hao hụt",
                [In("revenue", "Doanh thu", f.Revenue, "đ", "Công thức Doanh thu"), In("cogs", "Giá vốn", f.Cogs, "đ", "Công thức Giá vốn"), In("waste", "Hao hụt", f.Waste, "đ", "Công thức Hao hụt")],
                (double)grossProfit, "đ", "Tiền còn lại sau nguyên liệu, trước nhân công và mặt bằng."),
            new("grossMargin", "Lợi nhuận", "Biên lợi nhuận gộp",
                "Lãi gộp ÷ Doanh thu × 100",
                [In("grossProfit", "Lãi gộp", grossProfit, "đ", "Công thức Lãi gộp"), In("revenue", "Doanh thu", f.Revenue, "đ", "Công thức Doanh thu")],
                Math.Round(marginPct, 2), "%", "Ngành đồ uống thường nhắm 60-70%."),
            new("netCashflow", "Dòng tiền", "Dòng tiền ròng",
                "Lãi gộp − Nhân công − Chi phí cố định",
                [In("grossProfit", "Lãi gộp", grossProfit, "đ", "Công thức Lãi gộp"), In("labor", "Nhân công", f.Labor, "đ", "Giây thao tác × đơn giá nhân công"), In("fixed", "Chi phí cố định", f.Fixed, "đ", "Mặt bằng, khấu hao theo chi nhánh")],
                (double)net, "đ", "Âm nghĩa là chi nhiều hơn thu trong kỳ."),
            new("contribution", "Hòa vốn", "Lãi góp mỗi ly",
                "Giá bán TB − Giá vốn TB − Nhân công TB (tối thiểu 1.000 đ)",
                [In("price", "Giá bán TB/ly", f.AvgPricePerCup, "đ", "Bảng giá công thức"), In("bom", "Giá vốn TB/ly", f.AvgBomPerCup, "đ", "Định mức công thức"), In("laborPerCup", "Nhân công TB/ly", f.AvgLaborPerCup, "đ", "Giây thao tác × đơn giá")],
                (double)Math.Round(contribution, 0), "đ", "Mỗi ly bán thêm góp bao nhiêu để trả chi phí cố định."),
            new("breakEven", "Hòa vốn", "Điểm hòa vốn mỗi ngày",
                "⌈Chi phí cố định mỗi ngày ÷ Lãi góp mỗi ly⌉",
                [In("dailyFixed", "Chi phí cố định/ngày", f.DailyFixed, "đ", "Cấu hình chi nhánh"), In("contribution", "Lãi góp/ly", contribution, "đ", "Công thức Lãi góp")],
                (double)breakEven, "ly/ngày", "Bán ít hơn số này mỗi ngày là lỗ."),
            new("safetyMargin", "Hòa vốn", "Biên an toàn",
                "(Số ly TB/ngày − Điểm hòa vốn) ÷ Số ly TB/ngày × 100",
                [InD("avgDailyCups", "Số ly TB/ngày", avgDailyCups, "ly", sales), In("breakEven", "Điểm hòa vốn", breakEven, "ly/ngày", "Công thức Điểm hòa vốn")],
                Math.Round(safety, 1), "%", "Doanh số có thể giảm bao nhiêu phần trăm trước khi lỗ."),
            new("health", "Tổng hợp", "Điểm sức khỏe dòng tiền",
                "45 + 0,45 × Biên gộp% + (20 nếu dòng tiền dương, −15 nếu âm) − 2,5 × Hao hụt%, giới hạn 15-99",
                [InD("grossMargin", "Biên gộp", marginPct, "%", "Công thức Biên gộp"), In("netCashflow", "Dòng tiền ròng", net, "đ", "Công thức Dòng tiền ròng"), InD("spoilagePct", "Tỷ lệ hao hụt", f.SpoilageRatePct, "%", spoilageSource)],
                health, "điểm", "Quy tắc chấm điểm của BrewForge, không phải chuẩn ngành."),
            new("forecastNet", "Dòng tiền", $"Dòng tiền {f.ForecastDays} ngày tới",
                "Σ mỗi ngày dự báo: Số ly × (Giá − Giá vốn − Nhân công) − Hao hụt − Chi phí cố định/ngày",
                [In("forecastInflow", "Doanh thu dự báo", f.ForecastInflow, "đ", "Số ly dự báo × Giá TB"), In("dailyFixed", "Chi phí cố định/ngày", f.DailyFixed, "đ", "Cấu hình chi nhánh"), InD("spoilagePct", "Tỷ lệ hao hụt", f.SpoilageRatePct, "%", spoilageSource)],
                (double)f.ForecastNet, "đ", "Số ly dự báo lấy từ mức trung bình lịch sử và nhịp tuần."),
        ];
    }
}
