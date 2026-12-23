namespace BrewForge.Application.Trends;

/// <summary>A season of the drinks calendar used for suggestions.</summary>
public sealed record Season(string Code, string Name, string Weather, string Leaning, IReadOnlyList<string> Keywords);

/// <summary>
/// The drinks calendar of northern Vietnam (Hà Nội), written by hand. It says what customers tend
/// to order in each season; it is not learnt from data.
/// </summary>
public static class SeasonCalendar
{
    public static readonly Season Tet = new("TET", "Tết & đầu xuân",
        "Lạnh, khách mua quà và đi chơi theo nhóm",
        "Đồ nóng, vị ấm, hương hoa và trái cây đỏ, hợp làm quà",
        ["tết", "xuân", "đào", "mật nhãn", "ô long", "quà tết"]);

    public static readonly Season Spring = new("SPRING", "Xuân, nồm ẩm",
        "Ấm dần, ẩm, mưa phùn",
        "Trà hoa nhẹ, vị chua thanh, cả nóng lẫn đá",
        ["hoa", "nhài", "chanh", "cascara", "kem mây"]);

    public static readonly Season Summer = new("SUMMER", "Hè nóng",
        "Nóng 33-38°C, nắng gắt",
        "Đồ đá và đá xay, trái cây nhiệt đới, ít ngọt, giải nhiệt",
        ["đá xay", "dừa", "chanh", "vải", "đào", "cold brew", "giải nhiệt", "matcha"]);

    public static readonly Season Autumn = new("AUTUMN", "Thu se lạnh",
        "Mát, hanh khô",
        "Vị rang, khói, vani, sữa; bắt đầu chuộng đồ nóng",
        ["vani", "khói", "rang", "latte", "cà phê kem", "cà phê muối"]);

    public static readonly Season Winter = new("WINTER", "Đông lạnh",
        "Lạnh 10-16°C, gió mùa",
        "Đồ nóng béo, trà sữa nóng, cà phê kem",
        ["nóng", "trà sữa", "trân châu", "khói", "cà phê muối", "kem"]);

    public static readonly IReadOnlyList<Season> All = [Tet, Spring, Summer, Autumn, Winter];

    /// <summary>English name, weather and leaning of each season, for clients that ask for English.</summary>
    private static readonly Dictionary<string, (string Name, string Weather, string Leaning)> English = new()
    {
        ["TET"] = ("Tết & early spring", "Cold; customers buy gifts and go out in groups", "Hot drinks, warm flavours, flowers and red fruit, good as gifts"),
        ["SPRING"] = ("Spring, humid", "Warming up, humid, drizzle", "Light floral teas, clean sour notes, hot and iced"),
        ["SUMMER"] = ("Hot summer", "Hot 33-38°C, strong sun", "Iced and blended drinks, tropical fruit, less sugar, cooling"),
        ["AUTUMN"] = ("Cool autumn", "Cool and dry", "Roasted, smoky, vanilla and milky notes; hot drinks start to sell"),
        ["WINTER"] = ("Cold winter", "Cold 10-16°C, monsoon wind", "Rich hot drinks, hot milk tea, cream coffee"),
    };

    /// <summary>The season in the language of the current request.</summary>
    public static Season Localized(Season s) =>
        BrewForge.Application.Common.Lang.IsEnglish && English.TryGetValue(s.Code, out var en)
            ? s with { Name = en.Name, Weather = en.Weather, Leaning = en.Leaning }
            : s;

    public static Season? Find(string? code) =>
        All.FirstOrDefault(s => string.Equals(s.Code, code?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The seasons a day falls in: mid-January to February is both winter and Tết.</summary>
    public static IReadOnlyList<Season> For(DateOnly day)
    {
        var seasons = day.Month switch
        {
            3 or 4 => new List<Season> { Spring },
            >= 5 and <= 8 => [Summer],
            >= 9 and <= 11 => [Autumn],
            _ => [Winter],
        };
        if ((day.Month == 1 && day.Day >= 15) || day.Month == 2) seasons.Insert(0, Tet);
        return seasons;
    }

    /// <summary>The season that starts after the ones <paramref name="day"/> is in, to plan ahead.</summary>
    public static Season Next(DateOnly day)
    {
        var current = For(day);
        for (var ahead = day.AddDays(7); ahead < day.AddDays(200); ahead = ahead.AddDays(7))
        {
            var season = For(ahead).FirstOrDefault(s => !current.Contains(s));
            if (season is not null) return season;
        }
        return current[0];
    }
}
