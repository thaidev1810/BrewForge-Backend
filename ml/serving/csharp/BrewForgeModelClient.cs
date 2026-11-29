using System.Net.Http.Json;

namespace BrewForge.ModelApi;

// Client gọi model API. Chép file này vào BrewForge.Infrastructure rồi đăng ký:
//
//   services.AddHttpClient<BrewForgeModelClient>(http =>
//   {
//       http.BaseAddress = new Uri(config["ModelApi:BaseUrl"]!);            // https://model.example.com
//       http.DefaultRequestHeaders.Add("X-API-Key", config["ModelApi:Key"]); // để trong secret, không commit
//       http.Timeout = TimeSpan.FromSeconds(10);
//   });
//
// API lỗi hoặc không tới được thì client ném HttpRequestException / TaskCanceledException:
// backend nên bắt và dùng giá trị dự phòng để trang Finance vẫn mở được.

public sealed record DemandItem(
    string? RecipeCode = null, string? BranchCode = null, DateOnly? Date = null, bool? IsWeekend = null,
    double? BaseDemand = null, bool? IsHot = null, double? TrafficIndex = null, double? CertifiedStaffRatio = null,
    double TemperatureC = 30.5, int DayIndex = 90);

public sealed record IngredientShelf(string Code, double ShelfLifeHours);

public sealed record SpoilageItem(
    string? RecipeCode = null, string? BranchCode = null, IReadOnlyList<IngredientShelf>? Ingredients = null,
    double? MinShelfLifeHours = null, double? BatchPrepCount = null, double? CertifiedStaffRatio = null);

public sealed record CashflowItem(
    double RevenueVnd, double CogsVnd, double WasteVnd, double LaborVnd,
    string? BranchCode = null, double? FixedOverheadVnd = null);

/// <summary>Một dòng kết quả. Ok = false thì xem Error; các dòng khác vẫn dùng được.</summary>
public abstract record ModelResult(int Index, bool Ok, string? Error, IReadOnlyList<string>? Warnings);

public sealed record DemandResult(int Index, bool Ok, string? Error, IReadOnlyList<string>? Warnings,
    double PredictedCups) : ModelResult(Index, Ok, Error, Warnings);

public sealed record SpoilageResult(int Index, bool Ok, string? Error, IReadOnlyList<string>? Warnings,
    double SpoilagePct, double ShelfLifeHoursUsed) : ModelResult(Index, Ok, Error, Warnings);

public sealed record CashflowResult(int Index, bool Ok, string? Error, IReadOnlyList<string>? Warnings,
    double GrossProfitVnd, double FixedOverheadVnd, double NetCashflowVnd) : ModelResult(Index, Ok, Error, Warnings);

public sealed class BrewForgeModelClient(HttpClient http)
{
    private const int BatchSize = 1000; // giới hạn của API

    public Task<IReadOnlyList<DemandResult>> PredictDemandAsync(IReadOnlyList<DemandItem> items,
        CancellationToken cancellationToken = default) =>
        PostAsync<DemandItem, DemandResult>("v1/demand", items, cancellationToken);

    public Task<IReadOnlyList<SpoilageResult>> PredictSpoilageAsync(IReadOnlyList<SpoilageItem> items,
        CancellationToken cancellationToken = default) =>
        PostAsync<SpoilageItem, SpoilageResult>("v1/spoilage", items, cancellationToken);

    public Task<IReadOnlyList<CashflowResult>> CashflowAsync(IReadOnlyList<CashflowItem> items,
        CancellationToken cancellationToken = default) =>
        PostAsync<CashflowItem, CashflowResult>("v1/cashflow", items, cancellationToken);

    /// <summary>Kết quả trả về đúng thứ tự đầu vào, Index tính trên toàn danh sách.</summary>
    private async Task<IReadOnlyList<TResult>> PostAsync<TItem, TResult>(string path, IReadOnlyList<TItem> items,
        CancellationToken cancellationToken)
        where TResult : ModelResult
    {
        var results = new List<TResult>(items.Count);
        var offset = 0;
        foreach (var batch in items.Chunk(BatchSize))
        {
            using var response = await http.PostAsJsonAsync(path, new Request<TItem>(batch), cancellationToken);
            response.EnsureSuccessStatusCode();
            var reply = await response.Content.ReadFromJsonAsync<Reply<TResult>>(cancellationToken)
                ?? throw new HttpRequestException("Model API trả về nội dung rỗng");
            results.AddRange(reply.Results.Select(r => (TResult)(r with { Index = r.Index + offset })));
            offset += batch.Length;
        }

        return results;
    }

    private sealed record Request<T>(IReadOnlyList<T> Items);

    private sealed record Reply<T>(string ModelVersion, IReadOnlyList<T> Results);
}
