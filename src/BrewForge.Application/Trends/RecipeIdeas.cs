using BrewForge.Domain.Recipes;

namespace BrewForge.Application.Trends;

public sealed record IdeaIngredient(string Code, decimal Quantity, string Unit);

public sealed record IdeaStep(string Action, string? Equipment, string? Gate, int Seconds,
    IReadOnlyList<IdeaIngredient> Uses);

/// <summary>A drink the chain could add, with a complete draft recipe ready to put into the system.</summary>
public sealed record RecipeIdea(
    string Key,
    string Name,
    RecipeCategory Category,
    bool Hot,
    IReadOnlyList<string> Seasons,
    IReadOnlyList<string> Keywords,
    decimal SuggestedPriceVnd,
    string Pitch,
    IReadOnlyList<IdeaStep> Steps)
{
    public IEnumerable<IdeaIngredient> Ingredients => Steps.SelectMany(s => s.Uses);
}

/// <summary>
/// The ideas the trend page chooses from. Every ingredient is one of the chain's catalogue codes,
/// and every dose sits inside the equipment limits of the seed data (BR-10).
/// </summary>
public static class RecipeIdeas
{
    private static IdeaIngredient I(string code, decimal quantity, string unit) => new(code, quantity, unit);

    private static IdeaStep S(string action, string? equipment, string? gate, int seconds,
        params IdeaIngredient[] uses) => new(action, equipment, gate, seconds, uses);


    /// <summary>English name and pitch of each idea, for clients that ask for English. The draft recipe itself stays as written.</summary>
    public static readonly IReadOnlyDictionary<string, (string Name, string Pitch)> English = new Dictionary<string, (string, string)>
    {
        ["MATCHA-DUA-XAY"] = ("Coconut matcha frappé", "Matcha is rising and coconut cools down summer; blended for takeaway."),
        ["TRA-DEN-CHANH-SA"] = ("Black tea with lemon & lemongrass", "Clean sour notes and low cost, made for hot and humid days."),
        ["OLONG-DAO-COLDBREW"] = ("Cold-brew oolong with pink peach", "Cold brew is less bitter, and pink peach makes it photogenic."),
        ["CA-PHE-KEM"] = ("Phin coffee with whipped cream", "Rides the cream/salted-cream coffee trend with ingredients already in stock."),
        ["BAC-XIU-DUA"] = ("Coconut bạc xỉu", "A familiar bạc xỉu with coconut for summer."),
        ["TRA-SUA-KHOI-NONG"] = ("Hot smoky B'Lao milk tea", "Smoky tea and hot milk for the monsoon months."),
        ["LATTE-PHONG-LAN-VANI"] = ("Vanilla orchid latte", "Easy vanilla notes that reach guests who do not drink coffee."),
        ["CASCARA-CHANH-XANH"] = ("Cascara with lime", "Uses coffee cherry husks, a sustainability story with a light sour taste."),
        ["TRA-VAI-THACH"] = ("Lychee tea with jelly", "Lychee is in season May to July; an easy fruit drink to sell."),
        ["OLONG-MAT-NHAN-SUA"] = ("Hot longan-honey oolong milk tea", "Warm longan-honey sweetness that suits the Tết mood."),
        ["TRA-DEN-KEM-MAY"] = ("Black tea with matcha cloud cream", "A two-tone cloud cream layer made for social media."),
        ["AMERICANO-CAM-BUOI"] = ("Orange-pomelo americano", "A cool, low-calorie fruit coffee for office customers."),
        ["TRA-SUA-NHAI-TRAN-CHAU-NONG"] = ("Hot jasmine milk tea with pearls", "The hot version of a familiar milk tea for the cold season."),
        ["OLONG-XUAN-DAO-HONG"] = ("Spring oolong with pink peach", "Pink peach is the colour of Tết; spring oolong smells of flowers."),
    };

    public static readonly IReadOnlyList<RecipeIdea> All =
    [
        new("MATCHA-DUA-XAY", "Matcha dừa đá xay", RecipeCategory.Tea, false, ["SUMMER"],
            ["matcha", "dừa", "coconut", "đá xay", "giải nhiệt"], 59000m,
            "Matcha đang lên, dừa giải nhiệt mùa hè; đá xay cho khách mang đi.",
            [
                S("Đánh tan matcha với nước ấm", null, "Đánh chữ W đến khi mịn bọt, nước 75°C", 45,
                    I("ING-MATCHA", 5m, "g"), I("ING-WATER", 40m, "ml")),
                S("Xay cùng sữa dừa, sữa tươi, đường và đá", "BLENDER", "Xay 25 giây đến khi mịn, không còn hạt đá", 30,
                    I("ING-PL-SUADUA", 120m, "ml"), I("ING-MILK", 60m, "ml"), I("ING-SYRUP", 20m, "ml"),
                    I("ING-ICE", 200m, "g")),
            ]),
        new("TRA-DEN-CHANH-SA", "Trà đen chanh vàng sả", RecipeCategory.Tea, false, ["SUMMER", "SPRING"],
            ["chanh", "sả", "trà chanh", "lemon", "giải nhiệt"], 45000m,
            "Vị chua thanh, chi phí thấp, hợp trời nóng và nồm.",
            [
                S("Ủ trà đen", "TEA_BREWER", "Nước 95°C", 420, I("ING-BLACKTEA", 18m, "g"), I("ING-WATER", 300m, "ml")),
                S("Dập sả và ngâm cùng trà", null, "Dập thân sả bằng sống dao", 120, I("ING-LEMONGRASS", 1m, "pcs")),
                S("Lắc với cốt chanh vàng, đường và đá", "SHAKER", "Lắc đến khi bình lắc đọng sương", 15,
                    I("ING-PL-CHANHVANG", 20m, "ml"), I("ING-SYRUP", 25m, "ml"), I("ING-ICE", 180m, "g")),
            ]),
        new("OLONG-DAO-COLDBREW", "Ô long đào hồng ủ lạnh", RecipeCategory.Tea, false, ["SUMMER"],
            ["cold brew", "ủ lạnh", "đào", "ô long"], 55000m,
            "Cold brew ít đắng, đào hồng tạo màu đẹp để chụp ảnh.",
            [
                S("Rót trà ô long ủ lạnh vào ly", null, "Lắc nhẹ chai trước khi rót", 15, I("ING-PL-COLDBREW", 220m, "ml")),
                S("Thêm đào hồng dầm, đường và đá", "SHAKER", "Lắc nhẹ 6 lần để đào giữ khối", 15,
                    I("ING-PL-DAOHONG", 40m, "g"), I("ING-SYRUP", 15m, "ml"), I("ING-ICE", 150m, "g")),
            ]),
        new("CA-PHE-KEM", "Cà phê kem phin", RecipeCategory.Coffee, false, ["AUTUMN", "WINTER", "SPRING"],
            ["cà phê muối", "cà phê kem", "kem muối", "coffee", "kem"], 45000m,
            "Bắt nhịp xu hướng cà phê kem/kem muối, dùng nguyên liệu sẵn có.",
            [
                S("Pha phin cà phê", "PHIN_FILTER", "Ủ 30 giây rồi rót nước 95°C", 240,
                    I("ING-PHIN", 20m, "g"), I("ING-WATER", 90m, "ml")),
                S("Đánh bông kem với sữa đặc", null, "Đánh đến khi kem chảy chậm như ruy băng", 40,
                    I("ING-CREAM", 40m, "ml"), I("ING-CONDENSED", 15m, "ml")),
                S("Rót cà phê lên đá, phủ kem", null, "Rót kem qua mặt thìa để kem nổi thành lớp", 20,
                    I("ING-ICE", 120m, "g")),
            ]),
        new("BAC-XIU-DUA", "Bạc xỉu dừa", RecipeCategory.Coffee, false, ["SUMMER"],
            ["dừa", "bạc xỉu", "cà phê dừa", "coconut"], 49000m,
            "Bạc xỉu là món quen; thêm dừa cho mùa hè.",
            [
                S("Pha phin cà phê", "PHIN_FILTER", "Ủ 30 giây rồi rót nước 95°C", 240,
                    I("ING-PHIN", 18m, "g"), I("ING-WATER", 70m, "ml")),
                S("Lắc sữa dừa, sữa đặc và đá", "SHAKER", "Lắc 10 lần", 15,
                    I("ING-PL-SUADUA", 80m, "ml"), I("ING-CONDENSED", 25m, "ml"), I("ING-ICE", 150m, "g")),
                S("Rót cà phê lên trên thành lớp", null, "Rót chậm qua mặt thìa", 15),
            ]),
        new("TRA-SUA-KHOI-NONG", "Trà sữa khói B'Lao nóng", RecipeCategory.Tea, true, ["WINTER", "AUTUMN"],
            ["trà sữa", "nóng", "khói", "ô long"], 52000m,
            "Vị khói và sữa nóng hợp gió mùa.",
            [
                S("Đánh nóng sữa tươi", "MILK_STEAMER", "Đánh sữa đến 60-65°C", 40, I("ING-PL-MEIJI", 150m, "ml")),
                S("Rót cốt trà khói và đường, khuấy đều", null, "Rót cốt trà trước, sữa sau", 20,
                    I("ING-PL-TRA-KHOI", 120m, "ml"), I("ING-PL-DUONG", 15m, "g")),
            ]),
        new("LATTE-PHONG-LAN-VANI", "Latte phong lan vani", RecipeCategory.Tea, true, ["AUTUMN", "WINTER"],
            ["vani", "vanilla", "phong lan", "latte"], 55000m,
            "Hương vani dễ uống, mở rộng nhóm khách không uống cà phê.",
            [
                S("Đánh nóng sữa tươi", "MILK_STEAMER", "Đánh sữa đến 60-65°C, tạo lớp bọt mỏng", 40,
                    I("ING-MILK", 180m, "ml")),
                S("Rót cốt trà phong lan vani, rót sữa lên", null, "Rót từ độ cao 5 cm thành dòng đều", 20,
                    I("ING-PL-PHONGLAN", 100m, "ml"), I("ING-SYRUP", 10m, "ml")),
            ]),
        new("CASCARA-CHANH-XANH", "Cascara chanh xanh", RecipeCategory.Tea, false, ["SPRING", "SUMMER"],
            ["cascara", "vỏ cà phê", "chanh", "ít ngọt"], 49000m,
            "Tận dụng vỏ cà phê, câu chuyện bền vững; vị chua nhẹ.",
            [
                S("Lắc cốt trà vỏ cà phê với cốt chanh, đường và đá", "SHAKER", "Lắc đến khi bình lắc đọng sương", 15,
                    I("ING-PL-TRA-VOCF", 180m, "ml"), I("ING-PL-CHANHXANH", 15m, "ml"), I("ING-SYRUP", 20m, "ml"),
                    I("ING-ICE", 160m, "g")),
                S("Thêm thạch khoai nưa", null, "Gắp 1 phần thạch", 10, I("ING-PL-THACH", 1m, "pcs")),
            ]),
        new("TRA-VAI-THACH", "Trà vải thạch", RecipeCategory.Tea, false, ["SUMMER"],
            ["vải", "lychee", "thạch", "giải nhiệt"], 49000m,
            "Vải vào mùa tháng 5-7, món trái cây dễ bán.",
            [
                S("Lắc cốt trà vải với đường và đá", "SHAKER", "Lắc 10 lần", 15,
                    I("ING-PL-TRA-VAI", 200m, "ml"), I("ING-SYRUP", 15m, "ml"), I("ING-ICE", 160m, "g")),
                S("Thêm thạch", null, "Gắp 1 phần thạch", 10, I("ING-PL-THACH", 1m, "pcs")),
            ]),
        new("OLONG-MAT-NHAN-SUA", "Ô long mật nhãn sữa nóng", RecipeCategory.Tea, true, ["TET", "WINTER"],
            ["mật nhãn", "ô long", "tết", "nóng", "trà sữa"], 55000m,
            "Hương mật nhãn ngọt ấm, hợp không khí Tết.",
            [
                S("Ủ trà ô long", "TEA_BREWER", "Nước 90°C", 420, I("ING-OOLONG", 16m, "g"), I("ING-WATER", 200m, "ml")),
                S("Đánh nóng sữa tươi", "MILK_STEAMER", "Đánh sữa đến 60-65°C", 40, I("ING-PL-MEIJI", 120m, "ml")),
                S("Pha cốt ô long mật nhãn, trà và sữa", null, "Rót trà trước, sữa sau", 20,
                    I("ING-PL-OLONG-NHAI", 20m, "g"), I("ING-PL-DUONG", 10m, "g")),
            ]),
        new("TRA-DEN-KEM-MAY", "Trà đen kem mây matcha", RecipeCategory.Tea, false, ["SPRING", "AUTUMN"],
            ["kem mây", "cloud", "matcha", "kem"], 52000m,
            "Lớp kem mây hai tầng màu, hợp mạng xã hội.",
            [
                S("Ủ trà đen", "TEA_BREWER", "Nước 95°C", 420, I("ING-BLACKTEA", 18m, "g"), I("ING-WATER", 280m, "ml")),
                S("Lắc trà với đường và đá", "SHAKER", "Lắc 10 lần", 15, I("ING-SYRUP", 15m, "ml"), I("ING-ICE", 150m, "g")),
                S("Phủ kem mây matcha", null, "Phủ kem qua mặt thìa, dày 2 cm", 20, I("ING-PL-KEMMAY", 40m, "g")),
            ]),
        new("AMERICANO-CAM-BUOI", "Americano cam bưởi", RecipeCategory.Coffee, false, ["SUMMER", "SPRING"],
            ["cam", "bưởi", "americano", "cà phê trái cây"], 45000m,
            "Cà phê trái cây mát, ít calo, hợp khách văn phòng.",
            [
                S("Rót cốt cà phê cam bưởi lên đá", null, "Khuấy nhẹ 3 vòng", 20,
                    I("ING-PL-CF-CHANH", 60m, "ml"), I("ING-WATER", 80m, "ml"), I("ING-ICE", 160m, "g")),
            ]),
        new("TRA-SUA-NHAI-TRAN-CHAU-NONG", "Trà sữa nhài trân châu nóng", RecipeCategory.Tea, true, ["WINTER"],
            ["trân châu", "trà sữa", "nhài", "nóng"], 49000m,
            "Bản nóng của món trà sữa quen thuộc cho mùa lạnh.",
            [
                S("Ủ trà nhài", "TEA_BREWER", "Nước 80°C, không để sôi", 300, I("ING-JASMINE", 16m, "g"), I("ING-WATER", 220m, "ml")),
                S("Đánh nóng milk base", "MILK_STEAMER", "Đánh đến 60°C", 30, I("ING-MILKBASE", 120m, "ml")),
                S("Thêm đường và trân châu", null, "Trân châu múc từ nồi ủ 40°C", 20,
                    I("ING-SYRUP", 15m, "ml"), I("ING-TAPIOCA", 50m, "g")),
            ]),
        new("OLONG-XUAN-DAO-HONG", "Ô long xuân đào hồng", RecipeCategory.Tea, false, ["TET", "SPRING"],
            ["tết", "xuân", "đào", "ô long"], 52000m,
            "Đào hồng là sắc Tết; ô long xuân thơm hoa.",
            [
                S("Lắc cốt ô long xuân với đào hồng, đường và đá", "SHAKER", "Lắc nhẹ 6 lần để đào giữ khối", 15,
                    I("ING-PL-OLONG-XUAN", 25m, "g"), I("ING-WATER", 180m, "ml"), I("ING-PL-DAOHONG", 40m, "g"),
                    I("ING-SYRUP", 15m, "ml"), I("ING-ICE", 150m, "g")),
            ]),
    ];

    public static RecipeIdea? Find(string? key) =>
        All.FirstOrDefault(i => string.Equals(i.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase));
}
