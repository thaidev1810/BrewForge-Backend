using BrewForge.Application.Common;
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
        var sales = f.HistoryEstimated ? Lang.T("Ước tính (chưa có bán hàng)", "Estimated (no sales yet)") : Lang.T("Dữ liệu bán hàng", "Sales data");
        var spoilageSource = f.SpoilageFromModel ? Lang.T("Model hao hụt", "Waste model") : Lang.T("Công thức dự phòng", "Fallback formula");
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
            new("revenue", Lang.T("Doanh thu", "Revenue"), Lang.T("Doanh thu", "Revenue"),
                Lang.T("Số ly bán × Giá bán trung bình mỗi ly", "Cups sold × average price per cup"),
                [In("cups", Lang.T("Số ly bán", "Cups sold"), f.Cups, Lang.T("ly", "cups"), sales), In("price", Lang.T("Giá bán TB/ly", "Avg price/cup"), f.AvgPricePerCup, "đ", Lang.T("Bảng giá công thức", "Recipe price list"))],
                (double)f.Revenue, "đ", Lang.T($"Tiền thu vào trong {days} ngày.", $"Money taken in over {days} days.")),
            new("cogs", Lang.T("Chi phí", "Costs"), Lang.T("Giá vốn nguyên liệu (COGS)", "Ingredient cost (COGS)"),
                Lang.T("Số ly bán × Giá vốn trung bình mỗi ly (định mức BOM + bao bì + điện nước)", "Cups sold × average cost per cup (BOM + packaging + utilities)"),
                [In("cups", Lang.T("Số ly bán", "Cups sold"), f.Cups, Lang.T("ly", "cups"), sales), In("bom", Lang.T("Giá vốn TB/ly", "Avg cost/cup"), f.AvgBomPerCup, "đ", Lang.T("Định mức công thức × giá nguyên liệu", "Recipe quantities × ingredient prices"))],
                (double)f.Cogs, "đ", Lang.T("Phần tiền nguyên liệu đi vào ly bán được.", "Ingredient money that went into cups sold.")),
            new("waste", Lang.T("Chi phí", "Costs"), Lang.T("Hao hụt", "Waste"),
                Lang.T("Giá vốn × Tỷ lệ hao hụt", "COGS × waste rate"),
                [In("cogs", Lang.T("Giá vốn", "COGS"), f.Cogs, "đ", Lang.T("Công thức Giá vốn", "COGS formula")), InD("spoilagePct", Lang.T("Tỷ lệ hao hụt", "Waste rate"), f.SpoilageRatePct, "%", spoilageSource)],
                (double)f.Waste, "đ", Lang.T("Nguyên liệu hỏng, quá hạn hoặc làm hỏng phải bỏ.", "Ingredients spoiled, expired or spilt and thrown away.")),
            new("grossProfit", Lang.T("Lợi nhuận", "Profit"), Lang.T("Lãi gộp", "Gross profit"),
                Lang.T("Doanh thu − Giá vốn − Hao hụt", "Revenue − COGS − Waste"),
                [In("revenue", Lang.T("Doanh thu", "Revenue"), f.Revenue, "đ", Lang.T("Công thức Doanh thu", "Revenue formula")), In("cogs", Lang.T("Giá vốn", "COGS"), f.Cogs, "đ", Lang.T("Công thức Giá vốn", "COGS formula")), In("waste", Lang.T("Hao hụt", "Waste"), f.Waste, "đ", Lang.T("Công thức Hao hụt", "Waste formula"))],
                (double)grossProfit, "đ", Lang.T("Tiền còn lại sau nguyên liệu, trước nhân công và mặt bằng.", "What is left after ingredients, before labour and rent.")),
            new("grossMargin", Lang.T("Lợi nhuận", "Profit"), Lang.T("Biên lợi nhuận gộp", "Gross margin"),
                Lang.T("Lãi gộp ÷ Doanh thu × 100", "Gross profit ÷ Revenue × 100"),
                [In("grossProfit", Lang.T("Lãi gộp", "Gross profit"), grossProfit, "đ", Lang.T("Công thức Lãi gộp", "Gross profit formula")), In("revenue", Lang.T("Doanh thu", "Revenue"), f.Revenue, "đ", Lang.T("Công thức Doanh thu", "Revenue formula"))],
                Math.Round(marginPct, 2), "%", Lang.T("Ngành đồ uống thường nhắm 60-70%.", "Drink businesses usually aim for 60-70%.")),
            new("netCashflow", Lang.T("Dòng tiền", "Cashflow"), Lang.T("Dòng tiền ròng", "Net cashflow"),
                Lang.T("Lãi gộp − Nhân công − Chi phí cố định", "Gross profit − Labour − Fixed costs"),
                [In("grossProfit", Lang.T("Lãi gộp", "Gross profit"), grossProfit, "đ", Lang.T("Công thức Lãi gộp", "Gross profit formula")), In("labor", Lang.T("Nhân công", "Labour"), f.Labor, "đ", Lang.T("Giây thao tác × đơn giá nhân công", "Hands-on seconds × labour rate")), In("fixed", Lang.T("Chi phí cố định", "Fixed costs"), f.Fixed, "đ", Lang.T("Mặt bằng, khấu hao theo chi nhánh", "Rent and depreciation per branch"))],
                (double)net, "đ", Lang.T("Âm nghĩa là chi nhiều hơn thu trong kỳ.", "Negative means more went out than came in.")),
            new("contribution", Lang.T("Hòa vốn", "Break-even"), Lang.T("Lãi góp mỗi ly", "Contribution per cup"),
                Lang.T("Giá bán TB − Giá vốn TB − Nhân công TB (tối thiểu 1.000 đ)", "Avg price − Avg cost − Avg labour (at least 1,000 đ)"),
                [In("price", Lang.T("Giá bán TB/ly", "Avg price/cup"), f.AvgPricePerCup, "đ", Lang.T("Bảng giá công thức", "Recipe price list")), In("bom", Lang.T("Giá vốn TB/ly", "Avg cost/cup"), f.AvgBomPerCup, "đ", Lang.T("Định mức công thức", "Recipe quantities")), In("laborPerCup", Lang.T("Nhân công TB/ly", "Avg labour/cup"), f.AvgLaborPerCup, "đ", Lang.T("Giây thao tác × đơn giá", "Hands-on seconds × rate"))],
                (double)Math.Round(contribution, 0), "đ", Lang.T("Mỗi ly bán thêm góp bao nhiêu để trả chi phí cố định.", "How much each extra cup puts towards fixed costs.")),
            new("breakEven", Lang.T("Hòa vốn", "Break-even"), Lang.T("Điểm hòa vốn mỗi ngày", "Daily break-even"),
                Lang.T("⌈Chi phí cố định mỗi ngày ÷ Lãi góp mỗi ly⌉", "⌈Daily fixed costs ÷ Contribution per cup⌉"),
                [In("dailyFixed", Lang.T("Chi phí cố định/ngày", "Fixed costs/day"), f.DailyFixed, "đ", Lang.T("Cấu hình chi nhánh", "Branch settings")), In("contribution", Lang.T("Lãi góp/ly", "Contribution/cup"), contribution, "đ", Lang.T("Công thức Lãi góp", "Contribution formula"))],
                (double)breakEven, Lang.T("ly/ngày", "cups/day"), Lang.T("Bán ít hơn số này mỗi ngày là lỗ.", "Selling fewer than this a day loses money.")),
            new("safetyMargin", Lang.T("Hòa vốn", "Break-even"), Lang.T("Biên an toàn", "Safety margin"),
                Lang.T("(Số ly TB/ngày − Điểm hòa vốn) ÷ Số ly TB/ngày × 100", "(Avg cups/day − Break-even) ÷ Avg cups/day × 100"),
                [InD("avgDailyCups", Lang.T("Số ly TB/ngày", "Avg cups/day"), avgDailyCups, Lang.T("ly", "cups"), sales), In("breakEven", Lang.T("Điểm hòa vốn", "Break-even"), breakEven, Lang.T("ly/ngày", "cups/day"), Lang.T("Công thức Điểm hòa vốn", "Break-even formula"))],
                Math.Round(safety, 1), "%", Lang.T("Doanh số có thể giảm bao nhiêu phần trăm trước khi lỗ.", "How far sales can fall before a loss.")),
            new("health", Lang.T("Tổng hợp", "Overall"), Lang.T("Điểm sức khỏe dòng tiền", "Cashflow health score"),
                Lang.T("45 + 0,45 × Biên gộp% + (20 nếu dòng tiền dương, −15 nếu âm) − 2,5 × Hao hụt%, giới hạn 15-99", "45 + 0.45 × Gross margin% + (20 if cashflow is positive, −15 if negative) − 2.5 × Waste%, capped 15-99"),
                [InD("grossMargin", Lang.T("Biên gộp", "Gross margin"), marginPct, "%", Lang.T("Công thức Biên gộp", "Gross margin formula")), In("netCashflow", Lang.T("Dòng tiền ròng", "Net cashflow"), net, "đ", Lang.T("Công thức Dòng tiền ròng", "Net cashflow formula")), InD("spoilagePct", Lang.T("Tỷ lệ hao hụt", "Waste rate"), f.SpoilageRatePct, "%", spoilageSource)],
                health, Lang.T("điểm", "pts"), Lang.T("Quy tắc chấm điểm của BrewForge, không phải chuẩn ngành.", "BrewForge's own scoring rule, not an industry standard.")),
            new("forecastNet", Lang.T("Dòng tiền", "Cashflow"), Lang.T($"Dòng tiền {f.ForecastDays} ngày tới", $"Cashflow, next {f.ForecastDays} days"),
                Lang.T("Σ mỗi ngày dự báo: Số ly × (Giá − Giá vốn − Nhân công) − Hao hụt − Chi phí cố định/ngày", "Σ over forecast days: Cups × (Price − Cost − Labour) − Waste − Fixed costs/day"),
                [In("forecastInflow", Lang.T("Doanh thu dự báo", "Forecast revenue"), f.ForecastInflow, "đ", Lang.T("Số ly dự báo × Giá TB", "Forecast cups × avg price")), In("dailyFixed", Lang.T("Chi phí cố định/ngày", "Fixed costs/day"), f.DailyFixed, "đ", Lang.T("Cấu hình chi nhánh", "Branch settings")), InD("spoilagePct", Lang.T("Tỷ lệ hao hụt", "Waste rate"), f.SpoilageRatePct, "%", spoilageSource)],
                (double)f.ForecastNet, "đ", Lang.T("Số ly dự báo lấy từ mức trung bình lịch sử và nhịp tuần.", "Forecast cups come from the historical average and the weekly rhythm.")),
        ];
    }
}
