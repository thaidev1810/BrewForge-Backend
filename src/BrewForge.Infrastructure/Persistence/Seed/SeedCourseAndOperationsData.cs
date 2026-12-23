using System.Security.Cryptography;
using BrewForge.Application.Common;
using BrewForge.Domain.Common;
using BrewForge.Domain.Courses;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Launch;
using BrewForge.Domain.MasterData;
using BrewForge.Domain.Quality;
using BrewForge.Domain.Recipes;
using BrewForge.Domain.Recipes.Validation;
using BrewForge.Domain.Sales;
using BrewForge.Domain.Training;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BrewForge.Infrastructure.Persistence.Seed;

/// <summary>
/// Populates full courses (7 modules, rich Vietnamese lessons, practical checklists,
/// and 7-question quizzes), central question bank, classes, enrollments, certifications,
/// drink products, 45-day POS sales history, pilots, quality audits, and the complete
/// Phê La 2026 training &amp; recipe manual dataset when <c>Seed:SeedOperationalData</c> is enabled.
/// </summary>
internal static class SeedCourseAndOperationsData
{
    public static async Task SeedAllAsync(BrewForgeDbContext db, TimeProvider clock, ILogger logger,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var trainerId = await UserIdAsync(db, "trainer", cancellationToken);
        var trainingMgrId = await UserIdAsync(db, "trainingmgr", cancellationToken);
        var rdSpecId = await UserIdAsync(db, "rdspec", cancellationToken);
        var rdMgrId = await UserIdAsync(db, "rdmanager", cancellationToken);
        var auditorId = await UserIdAsync(db, "auditor", cancellationToken);
        var branchMgrId = await UserIdAsync(db, "branchmgr", cancellationToken);

        await SeedPheLaMasterDataAsync(db, rdSpecId, rdMgrId, now, cancellationToken);

        var branches = await db.Branches.IgnoreQueryFilters()
            .ToDictionaryAsync(b => b.BranchCode, cancellationToken);
        var recipes = await db.Recipes
            .ToDictionaryAsync(r => r.RecipeCode, cancellationToken);
        var releasedVersions = (await db.RecipeVersions
                .Include(v => v.Steps).ThenInclude(s => s.Ingredients)
                .Include(v => v.Steps).ThenInclude(s => s.Dependencies)
                .Where(v => v.State == VersionState.Released)
                .ToListAsync(cancellationToken))
            .ToDictionary(v => v.RecipeId);
        var ingredientsById = await db.Ingredients.ToDictionaryAsync(i => i.Id, cancellationToken);

        await SeedCategoriesAndProductsAsync(db, recipes, rdSpecId, now, cancellationToken);
        await SeedQuestionBankAsync(db, trainerId, now, cancellationToken);

        var courses = await SeedCoursesAsync(db, recipes, releasedVersions, ingredientsById, trainerId, trainingMgrId,
            now, cancellationToken);

        await SeedTrainingAndCertificatesAsync(db, courses, branches,
            trainerId, trainingMgrId, now, cancellationToken);

        await SeedLaunchesAndSalesAsync(db, branches, recipes, releasedVersions, branchMgrId, now,
            cancellationToken);

        await SeedPilotsAndAuditsAsync(db, branches, recipes, releasedVersions, rdMgrId, auditorId, now,
            cancellationToken);

        logger.LogInformation("Seeded full operational & Phê La data: {Courses} courses, products, quizzes, sales & audits",
            courses.Count);
    }

    private static async Task<long> UserIdAsync(BrewForgeDbContext db, string username, CancellationToken ct) =>
        await db.Users.IgnoreQueryFilters()
            .Where(u => u.Username == username)
            .Select(u => u.Id)
            .SingleAsync(ct);

    private static async Task SeedPheLaMasterDataAsync(BrewForgeDbContext db, long authorId, long approverId,
        DateTimeOffset now, CancellationToken ct)
    {
        var existingIngs = (await db.Ingredients.Select(i => i.IngredientCode).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        (string Code, string Name, IngredientUnit Unit, int ShelfLifeHours, string StorageRule)[] pheLaIngredients =
        [
            ("ING-PL-BOTSUA", "Bột Sữa Phê La", IngredientUnit.Gram, 72,
                "Máy định lượng Bột Sữa (cách miệng 2cm, ngập qua con ốc); cuối ngày đậy nắp + bọc wrap thực phẩm kín (Phê La Trang 2-5)"),
            ("ING-PL-HHSD", "Hỗn Hợp Sữa Đặc (HHSĐ: 950g đường nước + 4500g sữa đặc)", IngredientUnit.Gram, 72,
                "Đánh mức 2 trong 1 phút; HSD 72h dán tem trên mặt wrap, trong máy định lượng cách miệng 2cm (Phê La Trang 83)"),
            ("ING-PL-DUONG", "Đường Nước Phê La", IngredientUnit.Gram, 72,
                "Máy định lượng Đường (cách miệng 2cm, ngập qua ốc); khung giờ re-fill bắt buộc 9h-12h, 13h-15h, 18h-20h (Phê La Trang 2)"),
            ("ING-PL-OLONG-XUAN", "Cốt Trà Ô Long Mùa Xuân (Syphon)", IngredientUnit.Gram, 120,
                "Date trà D+5 (120h), bảo quản lạnh 2-5°C; lắc can trà ít nhất 10 nhịp trước khi sử dụng (Phê La Trang 5, 13)"),
            ("ING-PL-OLONG-NHAI", "Cốt Trà Ô Long Nhài / Mật Nhãn (Syphon)", IngredientUnit.Gram, 120,
                "Date trà D+5 (120h), bảo quản lạnh 2-5°C; lắc can trà ít nhất 10 nhịp trước khi sử dụng (Phê La Trang 14)"),
            ("ING-PL-TRA-TAM", "Cốt Trà Tấm (Moka Pot)", IngredientUnit.Millilitre, 120,
                "Date trà D+5 (120h), bảo quản lạnh 2-5°C; lắc can trà ít nhất 10 nhịp trước khi sử dụng (Phê La Trang 15)"),
            ("ING-PL-TRA-KHOI", "Cốt Trà Khói B'Lao (Moka Pot)", IngredientUnit.Millilitre, 120,
                "Date trà D+5 (120h), bảo quản lạnh 2-5°C; lắc can trà ít nhất 10 nhịp trước khi sử dụng (Phê La Trang 16)"),
            ("ING-PL-PHONGLAN", "Cốt Trà Phong Lan Vani (Syphon)", IngredientUnit.Millilitre, 120,
                "Date trà D+5 (120h), bảo quản lạnh 2-5°C; lắc đều bình shaker để hạt vani ra hết (Phê La Trang 17)"),
            ("ING-PL-TRA-VAI", "Cốt Trà Vải / Ô Long Đào Hồng (French Press)", IngredientUnit.Millilitre, 120,
                "Date trà D+5 (120h), bảo quản lạnh 2-5°C; lắc can trà ít nhất 10 nhịp trước khi sử dụng (Phê La Trang 21-23)"),
            ("ING-PL-TRA-VOCF", "Cốt Trà Vỏ Cà Phê Cascara (French Press)", IngredientUnit.Millilitre, 120,
                "Date trà D+5 (120h), bảo quản lạnh 2-5°C; lắc can trà 10 nhịp trước khi sử dụng (Phê La Trang 24)"),
            ("ING-PL-COLDBREW", "Trà Cold Brew Hoa Trà / Ô Long (Nạp Nitro iSi)", IngredientUnit.Millilitre, 120,
                "Date trà D+5, màu vàng trong thanh khiết không kết tủa; nạp bình xịt Nitro 1000g + 1 viên gas iSi (Phê La Trang 56, 75)"),
            ("ING-PL-CF-PHIN12", "Cốt Cà Phê Phin Đặc Sản (Ủ 200gr ở 95°C)", IngredientUnit.Millilitre, 12,
                "HSD 12h đầu cho Phê Đen/Phê Nâu, 48h cho Phê Xỉu Vani; ngâm đá lạnh gián tiếp về 2-5°C (Phê La Trang 36-38, 80)"),
            ("ING-PL-CF-CHANH", "Cốt Cà Phê Phin Chanh/Cam Bưởi (Ủ 100gr)", IngredientUnit.Millilitre, 24,
                "HSD 24h ở 2-5°C; dốc ngược chai và lắc đều trước khi sử dụng (Phê La Trang 39-40, 81)"),
            ("ING-PL-KEMMAY", "Kem Mây Matcha Coco Cream (Giảm đường)", IngredientUnit.Gram, 30,
                "HSD 30h bảo quản lạnh (ủ lạnh 5h); tuyệt đối không gối đầu/fill chồng dù cùng date (Phê La Trang 28, 82)"),
            ("ING-PL-SUADUA", "Sữa Dừa / Cốt Dừa VietCoco", IngredientUnit.Millilitre, 24,
                "Bảo quản lạnh 2-5°C; lắc kỹ trước khi sử dụng (Phê La Trang 28-30)"),
            ("ING-PL-MEIJI", "Sữa Tươi Thanh Trùng Meiji / Sữa Béo", IngredientUnit.Millilitre, 24,
                "Bảo quản lạnh 2-5°C; lắc đều trước khi sử dụng (Phê La Trang 23, 38, 46)"),
            ("ING-PL-CHANHVANG", "Cốt Chanh Vàng & Lát Chanh Vàng (11-14g)", IngredientUnit.Millilitre, 6,
                "Dầm 30g vỏ vàng 20-30 nhịp rồi vắt qua rây (tối đa 5 trái/lần); lát chanh cắt máy nấc 3 (11-14g) gắp sạch hạt (Phê La Trang 66-70)"),
            ("ING-PL-CHANHXANH", "Cốt Chanh Xanh Tươi (46-60g/quả)", IngredientUnit.Millilitre, 6,
                "Bào sạch vỏ xanh hoặc ép máy tối đa 2 quả/lần (1 lần duy nhất), chiết chai 300ml bảo quản 5-10°C (Phê La Trang 64-65)"),
            ("ING-PL-DAOHONG", "Đào Hồng Dầm (Khui 100% nguyên lon)", IngredientUnit.Gram, 24,
                "Khui 100% nguyên lon, dầm nhẹ tối đa 3 lần còn khối/cạnh không nát thành cháo, bảo quản bowl inox lạnh (Phê La Trang 72-74)"),
            ("ING-PL-MUTNHAI", "Mứt Hoa Nhài Boduo & Cam Vàng / Húng Lủi", IngredientUnit.Gram, 48,
                "Mứt nhài bảo quản lạnh; Húng lủi cắt tách ngọn + nhánh thứ 2 ngâm nước lọc bảo quản 5-10°C (Phê La Trang 25, 63, 76)"),
            ("ING-PL-THACH", "Thạch Khoai Nưa Phê La (Trà Vỏ / Matcha / Chanh Vàng / Đào Hồng / Xỉu Vani)", IngredientUnit.Piece, 72,
                "Nấu 90-95°C 5-6p, làm lạnh cấp tốc 30p (1kg đá + 500ml nước), cắt 10 dọc x 13 ngang, HSD 72h ở 2-5°C (Phê La Trang 84-93)"),
            ("ING-PL-TRANCHAU", "Trân Châu Ô Long / Phong Lan Nấu Chín", IngredientUnit.Gram, 5,
                "Nấu 40p + ủ 30p = 70p, rửa 5L nước lọc, ủ nồi 40°C với nước đường, HSD 5 giờ, 60-65g/shot (Phê La Trang 95)"),
        ];

        foreach (var (code, name, unit, shelfLife, storageRule) in pheLaIngredients)
        {
            if (existingIngs.Contains(code)) continue;
            db.Ingredients.Add(Ingredient.Create(code, name, unit, shelfLife, storageRule));
        }
        await db.SaveChangesAsync(ct);

        var existingEquip = (await db.StandardEquipment.Select(e => e.EquipmentCode).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        (string Code, string Class, decimal Min, decimal Max, DosingUnit Unit)[] pheLaEquipment =
        [
            ("EQ-PL-STEAM", "STEAM_NOZZLE_PHELA", 15.000m, 90.000m, DosingUnit.Second),
            ("EQ-PL-HBH850", "BLENDER_HBH850", 15.000m, 90.000m, DosingUnit.Second),
            ("EQ-PL-HBH855", "BLENDER_HBH855", 15.000m, 90.000m, DosingUnit.Second),
            ("EQ-PL-DISP", "AUTO_DISPENSER", 2.000m, 250.000m, DosingUnit.Gram),
            ("EQ-PL-NITRO", "NITRO_SIPHON_ISI", 5.000m, 1000.000m, DosingUnit.Millilitre),
            ("EQ-PL-ESPSGL", "ESPRESSO_SINGLE", 20.000m, 45.000m, DosingUnit.Second),
        ];

        foreach (var (code, cls, min, max, unit) in pheLaEquipment)
        {
            if (existingEquip.Contains(code)) continue;
            db.StandardEquipment.Add(StandardEquipment.Create(code, cls, min, max, unit));
        }
        await db.SaveChangesAsync(ct);

        var existingRecipeCodes = (await db.Recipes.Select(r => r.RecipeCode).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var allIngredients = await db.Ingredients.ToListAsync(ct);
        var ingIdByCode = allIngredients.ToDictionary(i => i.IngredientCode, i => i.Id, StringComparer.OrdinalIgnoreCase);
        var catalog = new ValidationCatalog(await db.StandardEquipment.ToListAsync(ct), allIngredients);

        const DependencyType Then = DependencyType.FinishToStart;
        const DependencyType Needs = DependencyType.RequiresOutput;

        SeedRecipes.StepSeed S(string action, string? equipment = null, string? gate = null, int? seconds = null,
            (string, decimal, string)[]? uses = null, (int, DependencyType)[]? after = null) =>
            new(action, equipment, gate, seconds, uses ?? [], after ?? []);

        SeedRecipes.RecipeSeed[] pheLaRecipes =
        [
            new("PL01", "Ô Long Sữa Phê La Lạnh (Syphon - Size La 22oz)", RecipeCategory.Tea, RecipeOrigin.Existing,
            [
                S("Đong theo thứ tự Bột Sữa (28g), Hỗn hợp sữa đặc HHSĐ (70g), Đường nước (9g) và Cốt Trà Ô Long Mùa Xuân (141g: 105g + 35ml zic cắt) vào ly giấy 22oz",
                    "AUTO_DISPENSER",
                    "Lắc can trà ít nhất 10 nhịp trước khi đong; nếu khách note 0% đường thì thay HHSĐ và đường bằng 40g sữa đặc ở bước 1",
                    30,
                    [("ING-PL-BOTSUA", 28m, "g"), ("ING-PL-HHSD", 70m, "g"), ("ING-PL-DUONG", 9m, "g"), ("ING-PL-OLONG-XUAN", 141m, "g")]),
                S("Xả đầu vòi kiểm tra đủ 4 tia & áp suất >= 1.4 bar; nghiêng ly 45 độ ngập 1/3 đầu vòi giữa ly, mở xoáy đến 30°C rồi dựng thẳng đi tay 5-7 vòng (1 Giữa - 2 Đáy - 1 Giữa - 1 Mặt) dừng ở 50-60°C",
                    "STEAM_NOZZLE_PHELA",
                    "Áp suất >= 1.4 bar; đi tay 5-7 vòng đạt 50-60°C, tuyệt đối không cắm sát đáy làm cháy sữa đặc (lên đường); vệ sinh vòi ngay sau sục",
                    45,
                    after: [(1, Needs)]),
                S("Dùng thìa inox cán dài khuấy đảo từ trong ra ngoài, cào nhẹ từ đáy lên và thành ly để kiểm tra dị vật hoặc bột sữa còn sót lại",
                    gate: "Không còn cặn bột sữa bám thành/đáy ly; hương trà bung tỏa hòa quyện",
                    seconds: 25,
                    after: [(2, Needs)]),
                S("Cho đá viên đầy đến miệng ly (cách miệng 0.5cm nếu thêm Trân châu Phong Lan), lắc nhẹ ly khi cho đá để lấp đầy khoảng trống",
                    gate: "Cốc sạch, đá đầy ngang miệng ly (hoặc cách 0.5cm khi có topping)",
                    seconds: 20,
                    uses: [("ING-ICE", 160m, "g"), ("ING-PL-TRANCHAU", 60m, "g")],
                    after: [(3, Then)]),
            ]),

            new("PL02", "Ô Long Nhài Sữa / Tấm / Khói B'Lao Nóng (Sục 2 lần)", RecipeCategory.Tea, RecipeOrigin.Existing,
            [
                S("Đong theo thứ tự Bột Sữa (28g), Hỗn hợp sữa đặc HHSĐ (70g), Đường nước (9g) và Cốt Trà Ô Long Nhài (141g) vào ly giấy 22oz",
                    "AUTO_DISPENSER",
                    "Lắc can trà ít nhất 10 nhịp trước khi đong; kiểm tra mức đường 100%/70%/50%/30% theo bảng quy đổi HHSĐ",
                    30,
                    [("ING-PL-BOTSUA", 28m, "g"), ("ING-PL-HHSD", 70m, "g"), ("ING-PL-DUONG", 9m, "g"), ("ING-PL-OLONG-NHAI", 141m, "g")]),
                S("Sục hỗn hợp lần 1 theo quy trình 5-7 vòng ở nhiệt độ 50-60°C, vệ sinh vòi sau sục và khuấy kỹ bằng thìa inox cán dài từ đáy lên",
                    "STEAM_NOZZLE_PHELA",
                    "Đạt nhiệt độ 50-60°C ở lần sục 1; cào đáy kiểm tra tan hoàn toàn bột sữa",
                    45,
                    after: [(1, Needs)]),
                S("Đong 1.5 cốc định lượng đá (200ml) vào ly, đặt ngón út dưới đáy ly cảm nhận nhiệt độ, dùng thìa inox khuấy tan đá làm mát sâu rồi dùng vợt vớt sạch xác đá thừa",
                    gate: "Đặt ngón út dưới đáy ly cảm nhận làm mát sâu, vớt sạch 100% xác đá thừa trước khi sục lần 2",
                    seconds: 30,
                    uses: [("ING-ICE", 150m, "g")],
                    after: [(2, Needs)]),
                S("Sục nóng lần 2: cắm vòi sục vào giữa ly, vặn mở từ từ lên 30°C rồi đi tay 5-7 vòng đều quanh ly cho đến khi đạt nhiệt độ chuẩn 60-65°C",
                    "STEAM_NOZZLE_PHELA",
                    "Nhiệt độ thành phẩm đạt chuẩn 60-65°C, lớp bọt mịn ấm không bị khét sữa",
                    35,
                    after: [(3, Needs)]),
            ]),

            new("PL03", "Gấm - Trà Vải Chanh Vàng (French Press - Size La 22oz)", RecipeCategory.Tea, RecipeOrigin.Existing,
            [
                S("Đong theo thứ tự Đường nước (40g), Cốt chanh vàng (5ml đầu zic nhỏ), Syrup vải (27.5ml) và Cốt Trà Vải (160ml) vào bình Shaker",
                    gate: "Lắc can trà 10 nhịp và lắc đều cốt chanh vàng; gõ zic đong vào thành shaker để lấy hết hoàn toàn syrup vải",
                    seconds: 35,
                    uses: [("ING-PL-DUONG", 40m, "g"), ("ING-PL-CHANHVANG", 5m, "ml"), ("ING-SYRUP", 27.5m, "ml"), ("ING-PL-TRA-VAI", 160m, "ml")]),
                S("Cho 1/2 xúc đá vào bình Shaker, giữ bình ngang vai lắc mạnh và dứt khoát 15-20 nhịp để bung hương trà vải",
                    "SHAKER",
                    "Tư thế cầm khóa chặt nắp nhỏ, bình ngang vai, lắc dứt khoát 15-20 nhịp (đơn giao hàng dùng vợt vớt đá thừa)",
                    25,
                    [("ING-ICE", 120m, "g")],
                    [(1, Needs)]),
                S("Đổ hỗn hợp ra ly giấy 22oz, thêm đá đầy cách miệng ly 1cm (lắc nhẹ ly lấp khoảng trống), decor 8 miếng Thạch Trà Chanh Vàng và 1 lát chanh vàng đối diện logo Phê La",
                    gate: "Đá cách miệng ly 1cm; 8 miếng thạch và 1 lát chanh vàng đặt chuẩn đối diện logo thương hiệu",
                    seconds: 30,
                    uses: [("ING-PL-THACH", 8m, "pcs")],
                    after: [(2, Then)]),
            ]),

            new("PL04", "Lụa Đào & Ô Long Đào Hồng (French Press - Size La 22oz)", RecipeCategory.Tea, RecipeOrigin.Existing,
            [
                S("Cân 30g Đào hồng dầm vào bình Shaker (tuyệt đối không dầm thêm), sau đó đong Đường nước (52g), Sữa tươi Meiji (40ml), Sữa béo (30ml) và Cốt Trà Ô Long Đào Hồng (170ml)",
                    gate: "Đào hồng còn khối/cạnh không nát thành cháo; lắc đều sữa tươi Meiji, sữa béo và can trà 10 nhịp trước khi đong",
                    seconds: 40,
                    uses: [("ING-PL-DAOHONG", 30m, "g"), ("ING-PL-DUONG", 52m, "g"), ("ING-PL-MEIJI", 70m, "ml"), ("ING-PL-TRA-VAI", 170m, "ml")]),
                S("Thêm 1/2 xúc đá vào bình Shaker rồi lắc ngang vai 15-20 nhịp (đối với đơn giao hàng dùng vợt vớt sạch đá thừa)",
                    "SHAKER",
                    "Lắc đủ 15-20 nhịp ngang vai tạo độ sánh mịn hòa quyện sữa và trà đào hồng",
                    25,
                    [("ING-ICE", 120m, "g")],
                    [(1, Needs)]),
                S("Đổ hỗn hợp ra ly giấy 22oz, cho đá đầy cách miệng ly 1cm (lắc nhẹ ly) và decor 8 miếng Thạch Trà Đào Hồng lên bề mặt",
                    gate: "Đá cách miệng ly 1cm, 8 miếng Thạch Trà Đào Hồng xếp đều trên mặt ly",
                    seconds: 25,
                    uses: [("ING-PL-THACH", 8m, "pcs")],
                    after: [(2, Then)]),
            ]),

            new("PL05", "Trà Vỏ Cà Phê Cascara (French Press - Size La 22oz)", RecipeCategory.Tea, RecipeOrigin.Existing,
            [
                S("Dầm 2 miếng vỏ chanh vàng (chỉ dầm vào phần vỏ vàng lấy tinh dầu) trong bình Shaker, tiếp tục đong Đường nước (41g), Cốt chanh vàng (2.5ml), Syrup Mojito (10ml) và Cốt Trà Vỏ Cà Phê (250ml)",
                    gate: "Chỉ dầm phần vỏ vàng tránh cùi trắng gây đắng; gõ zic đong vào thành shaker để lấy hết syrup",
                    seconds: 40,
                    uses: [("ING-PL-DUONG", 41m, "g"), ("ING-PL-CHANHVANG", 2.5m, "ml"), ("ING-SYRUP", 10m, "ml"), ("ING-PL-TRA-VOCF", 250m, "ml")]),
                S("Thêm 1/2 xúc đá vào bình Shaker rồi lắc mạnh 10-12 nhịp ngang vai",
                    "SHAKER",
                    "Lắc mạnh 10-12 nhịp; đối với đơn giao hàng dùng nắp shaker hoặc vợt vớt đá thừa",
                    20,
                    [("ING-ICE", 120m, "g")],
                    [(1, Needs)]),
                S("Rót hỗn hợp ra ly 22oz và loại bỏ vỏ chanh vàng, cho đá đầy ngang miệng ly và decor 1 lát chanh vàng (đã lọc kỹ hạt) đối diện logo thương hiệu",
                    gate: "Loại bỏ hoàn toàn vỏ chanh dầm; đá ngang miệng ly, lát chanh decor sạch hạt đối diện logo",
                    seconds: 25,
                    after: [(2, Then)]),
            ]),

            new("PL06", "LangBiang - Nitro Cold Brew Hoa Nhài (Size La 22oz)", RecipeCategory.Tea, RecipeOrigin.New,
            [
                S("Dầm 1 lát cam vàng (cả tép và viền) trong Shaker 1; đong Cốt chanh xanh (7.5ml), Trà Nitro Cold Brew (250ml) và Đường nước (48.8g) vào Shaker 1",
                    "NITRO_SIPHON_ISI",
                    "Test vị trà Cold Brew tươi mát không kết tủa trước khi nạp bình Nitro; lắc bình Nitro 2-3 nhịp trước khi xịt",
                    50,
                    [("ING-PL-CHANHXANH", 7.5m, "ml"), ("ING-PL-COLDBREW", 250m, "ml"), ("ING-PL-DUONG", 48.8m, "g")]),
                S("Múc 35g Mứt Hoa Nhài (6 bông hoa nhài) vào Shaker 2; lọc trà từ Shaker 1 sang Shaker 2 qua rây để loại bỏ tép và lát cam, khuấy đều từ dưới lên bằng bar spoon",
                    gate: "Lọc sạch tép và lát cam qua rây; khuấy đều từ dưới đáy lên kiểm tra dị vật",
                    seconds: 45,
                    uses: [("ING-PL-MUTNHAI", 35m, "g")],
                    after: [(1, Needs)]),
                S("Đặt 1 lát cam vàng decor đối diện logo (thừa 1/2 với miệng ly) chèn đá ngang miệng, rót hỗn hợp sang ly đồng thời dùng đầu 3 bar spoon chặn bông hoa nhài, decor hoa nhài và 1 ngọn húng lủi lên trên",
                    gate: "Lát cam vàng thừa 1/2 miệng ly đối diện logo; 6 bông hoa nhài và 1 ngọn húng lủi nổi đẹp trên mặt",
                    seconds: 40,
                    uses: [("ING-ICE", 150m, "g")],
                    after: [(2, Then)]),
            ]),

            new("PL07", "Si Mơ & Bòng Bưởi Cold Brew (Size La 22oz)", RecipeCategory.Tea, RecipeOrigin.Existing,
            [
                S("Cho 2 nhánh húng lủi (dùng nhánh thứ 2, không dùng phần ngọn) vào Shaker 1 dầm 5-7 nhịp cùng 200ml Trà Cold Brew và khuấy đều",
                    "NITRO_SIPHON_ISI",
                    "Chỉ dùng nhánh thứ 2 của húng lủi, dầm 5-7 nhịp vừa đủ dậy hương không làm đắng nước trà",
                    35,
                    [("ING-PL-MUTNHAI", 5m, "g"), ("ING-PL-COLDBREW", 200m, "ml")]),
                S("Cân theo thứ tự Đào hồng (35g), Đường nước (40g) và Siro Mơ má đào (30ml) vào Shaker 2; dùng rây lọc đã tráng nước lọc đổ Shaker 1 sang Shaker 2 rồi thêm 1/2 xúc đá lắc 20 nhịp",
                    "SHAKER",
                    "Tráng rây lọc qua nước lọc trước khi lọc; lắc đủ 20 nhịp ngang vai",
                    40,
                    [("ING-PL-DAOHONG", 35m, "g"), ("ING-PL-DUONG", 40m, "g"), ("ING-SYRUP", 30m, "ml"), ("ING-ICE", 120m, "g")],
                    [(1, Needs)]),
                S("Đổ sản phẩm ra ly giấy 22oz, cho đá đầy cách miệng ly 0.5cm (lắc nhẹ ly lấp khoảng trống) và decor 8 miếng Thạch Trà Vỏ lên trên",
                    gate: "Đá cách miệng ly 0.5cm; 8 miếng Thạch Trà Vỏ xếp đều trên bề mặt",
                    seconds: 25,
                    uses: [("ING-PL-THACH", 8m, "pcs")],
                    after: [(2, Then)]),
            ]),

            new("PL08", "Matcha Coco Latte Kem Mây (BST Matcha - Size Phê 16oz)", RecipeCategory.Tea, RecipeOrigin.New,
            [
                S("Cho Đường nước (12g) vào ly giấy 16oz, xúc đá viên cách miệng ly 1cm rồi đong Sữa dừa VietCoco (120ml) vào lắc nhẹ cho hỗn hợp lạnh sâu",
                    gate: "Lắc đều Sữa dừa trước khi đong; lắc nhẹ đá và sữa dừa cho lạnh sâu",
                    seconds: 35,
                    uses: [("ING-PL-DUONG", 12m, "g"), ("ING-ICE", 140m, "g"), ("ING-PL-SUADUA", 120m, "ml")]),
                S("Cân 110g Kem Mây Matcha Coco (đã lắc đều) vào ly có sẵn đá và sữa dừa, rót theo vòng tròn từ trong ra ngoài",
                    gate: "Tuyệt đối không dùng Kem Mây fill chồng khác mẻ; rót tròn từ trong ra ngoài giữ phân tầng rõ nét",
                    seconds: 35,
                    uses: [("ING-PL-KEMMAY", 110m, "g")],
                    after: [(1, Needs)]),
                S("Decor 8 miếng Thạch Ô Long Matcha (múc thả nhẹ nhàng tránh làm loang vỡ kết cấu Kem Mây) và rắc 3g dừa khô bóp vụn lên bề mặt",
                    gate: "Thả nhẹ thạch không làm vỡ lớp Kem Mây; phục vụ kèm ống hút to và muỗng",
                    seconds: 25,
                    uses: [("ING-PL-THACH", 8m, "pcs")],
                    after: [(2, Then)]),
            ]),

            new("PL09", "Matcha Phan Xi Păng Đá Xay (Máy HBH 850/855 - Size Phê 16oz)", RecipeCategory.Other, RecipeOrigin.New,
            [
                S("Đong lần lượt Sữa đặc (60g), Cốt dừa (25ml), Sữa béo (35ml), Đá viên (235g) và Nước sôi (10ml) vào cối xay, lắc dọc cối trước khi xay",
                    gate: "Lắc đều cốt dừa, sữa béo trước khi đong; lắc dọc cối trước khi đặt lên máy xay",
                    seconds: 40,
                    uses: [("ING-PL-HHSD", 60m, "g"), ("ING-PL-SUADUA", 25m, "ml"), ("ING-PL-MEIJI", 35m, "ml"), ("ING-ICE", 235m, "g"), ("ING-WATER", 10m, "ml")]),
                S("Nhấn nút Pulse phá đá (Lần 1: 10s, Lần 2: 5s), sau đó nhấn nút C xay Jump 4 trong 32s (máy HBH 850) hoặc nút 4 Bowl 50s (máy HBH 855); dùng bar spoon 2 đầu kiểm tra sạch đá dăm",
                    "BLENDER_HBH850",
                    "Kiểm tra từ trục dao ra bằng bar spoon không còn đá dăm; nếu còn dăm nhấn Pulse thêm 5-10s",
                    55,
                    after: [(1, Needs)]),
                S("Đổ hỗn hợp đá xay vào ly tạo chóp chuẩn 350g/ly; rót lần 1 Kem Mây (40g) quanh thành ly, rót lần 2 Kem Mây (20g) lên 1/2 chóp (lộ 1/2 chóp trắng - 1/2 chóp xanh), decor 8 miếng Thạch Ô Long Matcha quanh viền và 3g dừa khô",
                    gate: "Định lượng chóp 350g/ly; lộ rõ 1/2 chóp trắng và 1/2 chóp xanh Kem Mây, thạch xếp quanh viền không đè lên chóp",
                    seconds: 50,
                    uses: [("ING-PL-KEMMAY", 60m, "g"), ("ING-PL-THACH", 8m, "pcs")],
                    after: [(2, Needs)]),
            ]),

            new("PL10", "Sữa Chua Bòng Bưởi Đá Xay (Máy HBH 850/855 - Size Phê 16oz)", RecipeCategory.Other, RecipeOrigin.New,
            [
                S("Đong lần lượt Sữa đặc (65g), Sữa chua Vinamilk (100ml - 1 hộp), Sữa béo (15ml), Trà Cold Brew Hoa Trà (30ml), Cốt chanh vàng (2.5ml), 1 lát chanh vàng (11-14g đã lọc kỹ hạt) và Đá viên (235g) vào cối xay",
                    gate: "Lát chanh vàng bắt buộc đạt 11-14g và đã gắp sạch hạt ở cả 2 mặt để không bị đắng khi xay",
                    seconds: 45,
                    uses: [("ING-PL-HHSD", 65m, "g"), ("ING-PL-MEIJI", 115m, "ml"), ("ING-PL-COLDBREW", 30m, "ml"), ("ING-PL-CHANHVANG", 14m, "ml"), ("ING-ICE", 235m, "g")]),
                S("Lắc dọc cối, nhấn nút Pulse phá đá (10s + 5s) rồi nhấn nút A xay High 16 giây (máy HBH 850) hoặc 2 lần 13 giây (máy HBH 855), dùng bar spoon kiểm tra sạch đá dăm",
                    "BLENDER_HBH855",
                    "Hỗn hợp đá xay mịn dẻo, không còn đá dăm ở trục cối",
                    45,
                    after: [(1, Needs)]),
                S("Đổ hỗn hợp đá xay vào ly 16oz tạo chóp chuẩn 440g/ly, decor 8 miếng Thạch Trà Chanh Vàng xung quanh viền cốc (không cho vào chóp) và 3g vỏ bưởi sấy cắt đoạn 2cm lên trên",
                    gate: "Khối lượng thành phẩm đạt 440g/ly; 8 miếng thạch viền quanh chân chóp và 3g vỏ bưởi sấy",
                    seconds: 40,
                    uses: [("ING-PL-THACH", 8m, "pcs")],
                    after: [(2, Needs)]),
            ]),

            new("PL11", "Phan Xi Păng Phê Phin Đặc Sản & Phê Xỉu Vani (Trang 33, 38)", RecipeCategory.Coffee, RecipeOrigin.New,
            [
                S("Đong Sữa đặc (80g), Cốt dừa lắc kỹ (40ml), Đá viên (235g) và Nước sôi (20ml) vào cối xay, lắc ngang cối 5 vòng tròn trước khi xay",
                    gate: "Lắc đều cốt dừa và cà phê phin trước khi dùng; lắc ngang cối 5 vòng tròn",
                    seconds: 35,
                    uses: [("ING-PL-HHSD", 80m, "g"), ("ING-PL-SUADUA", 40m, "ml"), ("ING-ICE", 235m, "g"), ("ING-WATER", 20m, "ml")]),
                S("Nhấn nút Pulse phá đá 10s, nhấn nút A xay High 16s (HBH 850) hoặc nút 2 Bowl 40s (HBH 855), dùng thìa bar khuấy kiểm tra độ mịn",
                    "BLENDER_HBH850",
                    "Không còn đá dăm; nếm kiểm tra nếu cần trước khi ra ly",
                    45,
                    after: [(1, Needs)]),
                S("Đong 20ml Cốt Cà Phê Phin Đặc Sản cho vào đáy ly 16oz, múc 2-3 muỗng đá xay làm nền rồi đổ phần còn lại tạo chóp 355g/ly; rót 10ml Cà Phê Phin quanh chóp, decor 8 miếng Thạch Xỉu Vani và 3g dừa khô",
                    gate: "Tổng 30ml cà phê phin (20ml đáy + 10ml viền chóp không làm lem thành ly); chóp đạt 355g/ly",
                    seconds: 50,
                    uses: [("ING-PL-CF-PHIN12", 30m, "ml"), ("ING-PL-THACH", 8m, "pcs")],
                    after: [(2, Needs)]),
            ]),

            new("PL12", "Cà Phê Đà Lạt & Phê Ô Long Bưởi Cam Vàng (Trang 39, 41, 42)", RecipeCategory.Coffee, RecipeOrigin.Existing,
            [
                S("Đong lần lượt Sữa đặc (25g) và Whipping cream (30ml) vào ly giấy 14oz, dùng thìa inox cán dài khuấy tan hoàn toàn hỗn hợp nền (1)",
                    gate: "Lắc đều whipping trước khi đong; khuấy tan hoàn toàn hỗn hợp sữa đặc + whipping dưới đáy ly",
                    seconds: 30,
                    uses: [("ING-PL-HHSD", 25m, "g"), ("ING-CREAM", 30m, "ml")]),
                S("Chiết xuất 1 shot đơn Espresso 1 (11g hạt 70% Arabica Brazil + 30% Robusta VN tỷ lệ 1:2 trong 28-36s thu 28g thành phẩm) vào ly thủy tinh, cho ngay 2 viên đá vào khuấy làm mát (2)",
                    "ESPRESSO_SINGLE",
                    "Cần đơn 11g (+/- 0.2g) chiết xuất 28-36s thu 28g (+/- 1g); bắt buộc làm mát bằng 2 viên đá trước khi phối trộn",
                    40,
                    [("ING-ESPBEAN", 11m, "g"), ("ING-ICE", 30m, "g")]),
                S("Rót cà phê đã làm mát (2) vào ly hỗn hợp nền (1), khuấy đều bằng thìa inox cán dài và cho đá viên dàn đều cách miệng ly 1.5cm",
                    gate: "Hỗn hợp hòa quyện đồng nhất màu nâu caramel sáng, đá cách miệng ly 1.5cm",
                    seconds: 30,
                    uses: [("ING-ICE", 120m, "g")],
                    after: [(1, Needs), (2, Needs)]),
            ]),
        ];

        foreach (var seed in pheLaRecipes)
        {
            if (existingRecipeCodes.Contains(seed.Code)) continue;

            var recipe = Recipe.Create(seed.Code, seed.Name, seed.Category, seed.Origin, authorId, now);
            db.Recipes.Add(recipe);
            await db.SaveChangesAsync(ct);

            var version = RecipeVersion.CreateDraft(recipe.Id, versionNo: 1, authorId);
            version.ReplaceContent(
            [
                .. seed.Steps.Select((step, idx) => new StepSpec(idx + 1, step.Action, step.Equipment, step.Gate,
                    step.Seconds,
                    [.. step.Uses.Select(u => new IngredientSpec(ingIdByCode[u.Code], u.Quantity, u.Unit))],
                    [.. step.After.Select(a => new DependencySpec(a.Step, a.Type))])),
            ], authorId);
            db.RecipeVersions.Add(version);
            await db.SaveChangesAsync(ct);

            var report = version.Validate(catalog);
            if (!report.Passed)
            {
                throw new InvalidOperationException(
                    $"Phê La seed recipe {seed.Code} failed validation: {string.Join("; ", report.Violations.Select(v => v.Message))}");
            }

            db.ValidationResults.AddRange(ValidationResult.FromReport(version.Id, report, now));
            version.Submit(report);
            await db.SaveChangesAsync(ct);

            var release = RecipeRelease.Prepare(version, currentlyReleased: null, report, approverId,
                highestVersionNo: version.VersionNo, now);
            release.SupersedePrevious();
            release.Seal();
            await db.SaveChangesAsync(ct);
        }
    }

    private static async Task SeedCategoriesAndProductsAsync(BrewForgeDbContext db,
        Dictionary<string, Recipe> recipes, long rdSpecId, DateTimeOffset now, CancellationToken ct)
    {
        var existingCats = await db.Categories.ToDictionaryAsync(c => c.Code, ct);
        (CategoryKind Kind, string Code, string Name)[] catSpecs =
        [
            (CategoryKind.Drink, "CAT-TEA", "Trà & Trà Sữa Thủ Công (Syphon / Moka Pot)"),
            (CategoryKind.Drink, "CAT-COFFEE", "Cà Phê Phin & Máy Đặc Sản"),
            (CategoryKind.Drink, "CAT-FREEZE", "Đá Xay Phan Xi Păng & BST Matcha"),
            (CategoryKind.Drink, "CAT-SEASONAL", "Cold Brew, Nitro & Trà Trái Cây French Press"),
            (CategoryKind.Ingredient, "CAT-LEAF", "Cốt Trà Ô Long Đặc Sản & Hạt Cà Phê"),
            (CategoryKind.Ingredient, "CAT-DAIRY", "Bột Sữa, HHSĐ, Sữa Meiji & Kem Mây"),
            (CategoryKind.Ingredient, "CAT-TOPPING", "Thạch Thủ Công 72h, Trân Châu 5h & Trái Cây Tươi"),
        ];

        foreach (var (kind, code, name) in catSpecs)
        {
            if (existingCats.ContainsKey(code)) continue;
            var cat = Category.Create(kind, code, name, now);
            db.Categories.Add(cat);
            existingCats[code] = cat;
        }
        await db.SaveChangesAsync(ct);

        var existingProducts = await db.Products.Select(p => p.ProductCode).ToHashSetAsync(ct);
        (string ProdCode, string RecipeCode, string CatCode, string Desc)[] prodSpecs =
        [
            ("PRD-R01", "R01", "CAT-TEA", "Trà sữa Oolong thượng hạng ủ chuẩn 90°C kết hợp trân châu đường nâu ấm."),
            ("PRD-R02", "R02", "CAT-TEA", "Hồng trà Assam thanh mát cùng sả tươi dập hương và lát đào ngâm giòn ngọt."),
            ("PRD-R03", "R03", "CAT-TEA", "Trà xanh hương hoa lài ủ chuẩn 80°C hòa quyện cùng sữa béo dịu nhẹ."),
            ("PRD-R04", "R04", "CAT-TEA", "Bột Matcha Nhật Bản đánh chổi Chasen chuẩn bọt mịn cùng sữa tươi 62°C."),
            ("PRD-R05", "R05", "CAT-COFFEE", "Double-shot Espresso 18g chiết xuất 28 giây lớp crema dày nâu óng."),
            ("PRD-R06", "R06", "CAT-COFFEE", "Espresso chuẩn kết hợp sữa tươi đánh microfoam vẽ Rosetta nghệ thuật."),
            ("PRD-R07", "R07", "CAT-COFFEE", "Cà phê Robusta pha phin truyền thống đậm vị, hòa quyện sữa đặc."),
            ("PRD-R08", "R08", "CAT-COFFEE", "Bạc xỉu 3 tầng béo ngậy với cốt phin đậm và sữa tươi lạnh."),
            ("PRD-R09", "R09", "CAT-SEASONAL", "Cold brew ủ lạnh 12 giờ kết hợp hương sả tươi dịu mát mùa hè."),
            ("PRD-R10", "R10", "CAT-FREEZE", "Matcha đá xay mịn mượt không dăm đá phủ lớp kem tươi whipping."),
            // Phê La Authentic Menu Catalog
            ("PRD-PL01", "PL01", "CAT-TEA", "[Phê La Syphon] Ô Long Sữa Phê La Lạnh sục vòi hơi 5-7 vòng chuẩn 50-60°C bung hương trà xuân."),
            ("PRD-PL02", "PL02", "CAT-TEA", "[Phê La Syphon/Moka] Trà Sữa Nóng sục 2 lần (Ô Long Nhài Sữa / Tấm / Khói B'Lao) ấm nồng 60-65°C."),
            ("PRD-PL03", "PL03", "CAT-SEASONAL", "[Phê La French Press] Gấm — Trà Vải Chanh Vàng thanh mát kèm 8 miếng Thạch Trà Chanh Vàng."),
            ("PRD-PL04", "PL04", "CAT-SEASONAL", "[Phê La French Press] Lụa Đào & Ô Long Đào Hồng hòa quyện sữa tươi Meiji và Thạch Đào Hồng."),
            ("PRD-PL05", "PL05", "CAT-SEASONAL", "[Phê La French Press] Trà Vỏ Cà Phê Cascara dầm tinh dầu vỏ chanh vàng & hương Mojito."),
            ("PRD-PL06", "PL06", "CAT-SEASONAL", "[Phê La Nitro Cold Brew] LangBiang — Trà Nitro Cold Brew kết hợp 6 bông Mứt Hoa Nhài, cam vàng & húng lủi."),
            ("PRD-PL07", "PL07", "CAT-SEASONAL", "[Phê La Cold Brew] Si Mơ & Bòng Bưởi Cold Brew dầm lá húng lủi kèm Thạch Trà Vỏ khoai nưa."),
            ("PRD-PL08", "PL08", "CAT-FREEZE", "[Phê La BST Matcha] Matcha Coco Latte sữa dừa VietCoco phủ lớp Kem Mây Matcha và Thạch Ô Long Matcha."),
            ("PRD-PL09", "PL09", "CAT-FREEZE", "[Phê La HBH 850/855] Matcha Phan Xi Păng đá xay cốt dừa chóp 2 màu Kem Mây & Thạch Ô Long Matcha."),
            ("PRD-PL10", "PL10", "CAT-FREEZE", "[Phê La HBH 850/855] Sữa Chua Bòng Bưởi đá xay chanh vàng kèm Thạch Trà Chanh Vàng & vỏ bưởi sấy."),
            ("PRD-PL11", "PL11", "CAT-COFFEE", "[Phê La Phin Đặc Sản] Phan Xi Păng Phê Phin Đặc Sản đá xay cốt dừa & Thạch Xỉu Vani."),
            ("PRD-PL12", "PL12", "CAT-COFFEE", "[Phê La Espresso] Cà Phê Đà Lạt — Shot đơn Espresso 1 (70% Arabica Brazil + 30% Robusta) quyện sữa đặc & whipping."),
        ];

        foreach (var (prodCode, recipeCode, catCode, desc) in prodSpecs)
        {
            if (existingProducts.Contains(prodCode) || !recipes.TryGetValue(recipeCode, out var recipe)) continue;
            db.Products.Add(Product.Create(prodCode, recipe.Name, existingCats[catCode].Id, recipe.Id, desc, null,
                rdSpecId, now));
        }
        await db.SaveChangesAsync(ct);
    }

    private static async Task SeedQuestionBankAsync(BrewForgeDbContext db, long trainerId, DateTimeOffset now,
        CancellationToken ct)
    {
        var existingTexts = (await db.QuestionBank.Select(q => q.QuestionText).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        (QuestionType Type, ModuleType Mod, string Text, (string Key, string Val)[] Opts, string[] Correct)[] bank =
        [
            (QuestionType.SingleChoice, ModuleType.ProductOverview,
                "Nguyên tắc cốt lõi trong tiêu chuẩn hóa công thức tại BrewForge là gì?",
                [("A", "Mỗi thức uống chỉ có duy nhất một phiên bản công thức RELEASED được phép triển khai toàn chuỗi"), ("B", "Mỗi chi nhánh được tự do điều chỉnh lượng đường theo khẩu vị Barista"), ("C", "Cho phép dùng nhiều phiên bản công thức song song không giới hạn"), ("D", "Không cần kiểm tra chất lượng định kỳ")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Ingredients,
                "Theo quy định hạn sử dụng BR-11, sữa tươi (Fresh milk - ING-MILK) sau khi mở hộp bảo quản ở 2-6°C được dùng tối đa bao lâu?",
                [("A", "2 giờ"), ("B", "4 giờ"), ("C", "12 giờ"), ("D", "48 giờ")],
                ["B"]),
            (QuestionType.SingleChoice, ModuleType.Ingredients,
                "Thời hạn sử dụng của Trân châu đã nấu (ING-TAPIOCA) giữ ấm trong nước đường là bao lâu?",
                [("A", "2 giờ"), ("B", "4 giờ"), ("C", "8 giờ"), ("D", "24 giờ")],
                ["B"]),
            (QuestionType.SingleChoice, ModuleType.Ingredients,
                "Nhiệt độ bảo quản chuẩn cho bột Matcha (ING-MATCHA) để không bị oxy hóa màu và mất mùi thơm là?",
                [("A", "Nhiệt độ phòng 25-30°C"), ("B", "Đóng kín trong ngăn mát 2-6°C"), ("C", "Để gần máy pha Espresso"), ("D", "Phơi nơi có ánh sáng tự nhiên")],
                ["B"]),
            (QuestionType.SingleChoice, ModuleType.Ingredients,
                "Trà hoa lài (ING-JASMINE) sau khi ủ thành cốt trà chỉ được sử dụng trong vòng tối đa bao nhiêu giờ?",
                [("A", "4 giờ"), ("B", "6 giờ"), ("C", "12 giờ"), ("D", "24 giờ")],
                ["B"]),
            (QuestionType.SingleChoice, ModuleType.Ingredients,
                "Hạt cà phê Espresso (ING-ESPBEAN) đựng trong hopper kín tránh ánh sáng giữ được chất lượng tối đa bao lâu?",
                [("A", "24 giờ"), ("B", "48 giờ"), ("C", "72 giờ"), ("D", "14 ngày")],
                ["C"]),
            (QuestionType.TrueFalse, ModuleType.Ingredients,
                "Đúng hay Sai: Đá viên (ING-ICE) có thời hạn kiểm soát trong thùng đá tại quầy là 2 giờ và phải luôn đậy nắp kín.",
                [("TRUE", "Đúng"), ("FALSE", "Sai")],
                ["TRUE"]),
            (QuestionType.SingleChoice, ModuleType.Equipment,
                "Dải định lượng chuẩn (BR-10) của máy pha Espresso (ESPRESSO_MACHINE - EQ-ESP-01) cho một lần chiết xuất là?",
                [("A", "10 - 14 g"), ("B", "16 - 20 g"), ("C", "22 - 30 g"), ("D", "35 - 45 g")],
                ["B"]),
            (QuestionType.SingleChoice, ModuleType.Equipment,
                "Dải định lượng lá trà chuẩn của máy ủ trà TEA_BREWER (EQ-BREW-01) là bao nhiêu gram?",
                [("A", "5 - 10 g"), ("B", "15 - 25 g"), ("C", "30 - 45 g"), ("D", "50 - 60 g")],
                ["B"]),
            (QuestionType.SingleChoice, ModuleType.Equipment,
                "Dải dung tích cho phép khi đánh sữa trên vòi hơi MILK_STEAMER (EQ-STM-01) là bao nhiêu ml?",
                [("A", "50 - 90 ml"), ("B", "100 - 350 ml"), ("C", "400 - 600 ml"), ("D", "700 - 1000 ml")],
                ["B"]),
            (QuestionType.SingleChoice, ModuleType.Equipment,
                "Dải định lượng cà phê bột cho Phin lọc chuẩn (PHIN_FILTER - EQ-PHIN-01) nằm trong khoảng nào?",
                [("A", "12 - 16 g"), ("B", "18 - 25 g"), ("C", "28 - 35 g"), ("D", "40 - 50 g")],
                ["B"]),
            (QuestionType.SingleChoice, ModuleType.Sop,
                "Khi pha Trà xanh hoa lài (R03), nhiệt độ nước chuẩn để trà không bị chát đắng là bao nhiêu độ C?",
                [("A", "80°C, không dùng nước sôi 100°C"), ("B", "100°C sôi sục"), ("C", "60°C"), ("D", "Nước lạnh 10°C")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Sop,
                "Thời gian chiết xuất tiêu chuẩn của một shot Espresso (R05) với 18g cà phê và 40ml nước là?",
                [("A", "12 giây"), ("B", "28 giây"), ("C", "65 giây"), ("D", "120 giây")],
                ["B"]),
            (QuestionType.SingleChoice, ModuleType.Sop,
                "Khi pha Cà phê sữa đá bằng phin (R07), bước ủ (bloom) đầu tiên thực hiện thế nào?",
                [("A", "Ủ 30 giây với 20 ml nước nóng trước khi châm tiếp"), ("B", "Đổ đầy 100% nước ngay lập tức"), ("C", "Dùng nước đá để ủ phin"), ("D", "Nén chặt tối đa không cần ủ")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Sop,
                "Thao tác đánh Matcha với nước nóng trong công thức Matcha latte nóng (R04) yêu cầu kỹ thuật gì?",
                [("A", "Đánh theo chuyển động chữ W cho đến khi tạo lớp bọt mịn"), ("B", "Khuấy tròn chậm bằng thìa nhựa"), ("C", "Cho thẳng vào máy xay đá"), ("D", "Đổ trực tiếp bột lên sữa lạnh")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Technique,
                "Nhiệt độ chuẩn khi đánh sữa (Stretch milk) cho Cà phê Latte và Matcha Latte nóng là?",
                [("A", "40 - 45°C"), ("B", "60 - 65°C"), ("C", "85 - 90°C"), ("D", "95 - 100°C")],
                ["B"]),
            (QuestionType.SingleChoice, ModuleType.Technique,
                "Khi lắc bình Shaker cho món Trà đào cam sả (R02), dấu hiệu nhận biết đạt chuẩn (Technique Gate) là gì?",
                [("A", "Lắc đến khi thành bình Shaker đóng lớp sương lạnh"), ("B", "Chỉ lắc nhẹ 2 lần cho tan đường"), ("C", "Mở nắp trong lúc lắc"), ("D", "Không cần dùng đá khi lắc")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Technique,
                "Kỹ thuật tạo tầng đẹp cho món Bạc xỉu (R08) khi rót cà phê lên lớp sữa và đá là?",
                [("A", "Rót nhẹ qua mặt lưng thìa để tách tầng"), ("B", "Đổ thật mạnh từ độ cao 30 cm"), ("C", "Xay nhuyễn tất cả bằng máy Blender"), ("D", "Khuấy đều trước khi mang ra quầy")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.CommonMistakes,
                "Lỗi phổ biến nhất khiến shot Espresso bị vị chua gắt và lớp crema mỏng, nhạt màu là do?",
                [("A", "Xay cà phê quá thô và chiết xuất quá nhanh (< 20 giây)"), ("B", "Lượng cà phê quá nhiều và nén quá chặt"), ("C", "Nước quá nóng 96°C"), ("D", "Dùng sữa tươi để ở ngăn mát")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.CommonMistakes,
                "Điều gì xảy ra nếu đánh sữa vượt quá 70°C trên vòi hơi?",
                [("A", "Protein sữa bị biến tính, bọt thô vỡ nhanh và xuất hiện mùi khét mất vị ngọt tự nhiên"), ("B", "Sữa ngọt hơn và bọt bền hơn"), ("C", "Giúp pha chế nhanh hơn không ảnh hưởng vị"), ("D", "Tăng hàm lượng caffeine của cà phê")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.CommonMistakes,
                "Trong món Matcha đá xay (R10), lỗi nào khiến khách hàng hút bị lợn cợn đá dăm lớn?",
                [("A", "Thời gian xay quá ngắn dưới 45 giây chưa đạt độ mịn hoàn toàn"), ("B", "Dùng bột Matcha chất lượng cao"), ("C", "Thêm lớp kem whipping trên bề mặt"), ("D", "Dùng đúng 150 ml sữa tươi lạnh")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.ExceptionHandling,
                "Nếu Barista phát hiện mẻ Trân châu đã nấu (ING-TAPIOCA) vượt quá 4 giờ quy định, hành động bắt buộc là gì?",
                [("A", "Ngưng phục vụ ngay, ghi nhận hủy hao hụt theo quy trình và nấu mẻ mới"), ("B", "Đổ thêm syrup nóng để dùng tiếp thêm 2 giờ"), ("C", "Rửa lại bằng nước sôi rồi dùng bình thường"), ("D", "Chỉ dùng cho khách mua mang về")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.ExceptionHandling,
                "Theo quy định đào tạo BR-32, Barista cần đạt điều kiện nào mới được mở quyền thi Quiz lý thuyết?",
                [("A", "Hoàn thành đủ 7/7 học phần và đạt tỷ lệ chuyên cần tối thiểu (mặc định 80%)"), ("B", "Chỉ cần xem 1 bài giảng đầu tiên"), ("C", "Không cần hoàn thành học phần nếu đã làm lâu năm"), ("D", "Đăng ký thi ngay sau khi được ghi danh")],
                ["A"]),
            (QuestionType.TrueFalse, ModuleType.ExceptionHandling,
                "Đúng hay Sai: Nếu chi nhánh hết hàng hoặc thiết bị gặp sự cố không thể đạt chuẩn SOP, Barista KHÔNG được tự ý pha theo công thức thay thế chưa được R&D duyệt.",
                [("TRUE", "Đúng"), ("FALSE", "Sai")],
                ["TRUE"]),

            // =========================================================================
            // BỘ CÂU HỎI CHUẨN TỪ TÀI LIỆU ĐÀO TẠO PHÊ LA (TRANG 1 - 96)
            // =========================================================================
            (QuestionType.SingleChoice, ModuleType.Equipment,
                "[Phê La - Trang 2] Các khung giờ bắt buộc nhân sự phải kiểm tra và re-fill nguyên vật liệu vào Máy định lượng Đường, Máy HHSĐ và Máy Bột Sữa trong ngày là?",
                [("A", "Sáng: 9h-12h | Chiều: 13h-14h-15h | Tối: 18h-19h-20h (kèm đồng hồ bấm giờ nhắc 1 tiếng/lần)"), ("B", "Chỉ châm 1 lần duy nhất lúc mở ca sáng"), ("C", "Khi nào máy báo cạn khô mới châm"), ("D", "Chỉ châm vào lúc đóng ca tối")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Equipment,
                "[Phê La - Trang 3] Khi fill nguyên vật liệu vào khoang chứa của Máy định lượng Đường / HHSĐ / Bột sữa, giới hạn vạch MAX và MIN được quy định thế nào?",
                [("A", "Mức MAX cách miệng khoang 2cm; Mức MIN tuyệt đối không thấp hơn con ốc bên hông khoang chứa (NVL luôn phải ngập vượt qua con ốc)"), ("B", "Đổ tràn sát mép trên của máy và dùng đến khi cạn sạch đáy"), ("C", "Mức MAX cách miệng 10cm"), ("D", "Không có quy định mức tối thiểu")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.ExceptionHandling,
                "[Phê La - Trang 4] Khi máy định lượng hết Hỗn hợp sữa đặc (HHSĐ) hoặc Đường giữa chừng trong lúc đang đong vào ly đã có sẵn bột sữa, cách xử lý chuẩn là?",
                [("A", "B1: Đặt một ly có đủ bột sữa chuẩn lên cân -> Back cân về 0 | B2: Đặt ly đang thiếu lên cân để xem lượng HHSĐ/Đường hiện có | B3: Đong bù thêm cho đủ định lượng"), ("B", "Ước lượng bằng mắt thường và bơm thêm tùy ý"), ("C", "Đổ bỏ luôn ly đó không cần cân lại"), ("D", "Pha thêm nước lọc cho đầy ly")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Equipment,
                "[Phê La - Trang 5] Quy chuẩn bảo quản nguyên vật liệu qua đêm trong máy định lượng (Bột sữa / HHSĐ / Đường) và lịch vệ sinh sâu máy pha cà phê là gì?",
                [("A", "Đậy nắp + dùng màng wrap thực phẩm bọc kín bên ngoài máy mỗi tối; Thứ 7 hàng tuần vệ sinh sâu máy pha cà phê bằng bột CAFIZA"), ("B", "Để hở nắp qua đêm cho thoáng khí và vệ sinh 1 năm 1 lần"), ("C", "Đổ hết nguyên liệu ra ngoài mỗi tối"), ("D", "Dùng nước rửa chén thông thường vệ sinh họng pha Espresso")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Technique,
                "[Phê La - Trang 6-8] Trong Quy trình Sục Trà Sữa Lạnh 5 bước, áp suất vòi sục tối thiểu, thao tác đi tay và nhiệt độ dừng chuẩn là bao nhiêu?",
                [("A", "Áp suất >= 1.4 bar; nghiêng cốc 45° ngập 1/3 đầu vòi ở giữa ly, mở xoáy đến 30°C rồi dựng thẳng đi tay 5-7 vòng (1 Giữa -> 2 Đáy -> 1 Giữa -> 1 Mặt), dừng ở 50°C - 60°C"), ("B", "Áp suất 0.5 bar; cắm thẳng vòi sát đáy ly giữ yên đến 90°C"), ("C", "Không cần xả đầu vòi trước khi sục"), ("D", "Chỉ đi tay 1 vòng ở bề mặt và dừng ở 35°C")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.CommonMistakes,
                "[Phê La - Trang 6 & 8] Tại sao khi sục trà sữa tuyệt đối KHÔNG được cắm vòi sục quá sâu xuống sát đáy ly ngay từ đầu hoặc giữ yên vòi ở đáy?",
                [("A", "Vì vòi hơi sẽ sục thẳng vào lớp sữa đặc dưới đáy làm trà sữa bị 'lên đường' (cháy khét sữa đặc) và bột sữa không tan hết"), ("B", "Vì làm nguội trà nhanh hơn"), ("C", "Vì làm gãy vòi hơi inox"), ("D", "Không ảnh hưởng gì đến chất lượng")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Sop,
                "[Phê La - Trang 9 & 11] Quy trình pha Trà Sữa Nóng (Ô Long Sữa, Nhài Sữa, Tấm, Khói B'Lao) khác với Trà Sữa Lạnh ở điểm nào?",
                [("A", "Sau khi sục lần 1 (50-60°C) và khuấy kỹ, cho đá đong chuẩn vào khuấy tan làm mát sâu (vớt sạch xác đá thừa) rồi thực hiện SỤC NÓNG LẦN 2 (5-7 vòng giữa ly) đạt 60 - 65°C"), ("B", "Sục 1 lần duy nhất lên thẳng 100°C không cần cho đá làm mát"), ("C", "Đun trên bếp từ trong 10 phút"), ("D", "Không sử dụng bột sữa cho món nóng")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Ingredients,
                "[Phê La - Trang 11-18] Khi khách hàng order các món Trà Sữa (Ô Long Sữa, Nhài Sữa, Tấm, Khói, Phong Lan) và ghi chú '0% đường', Barista xử lý định lượng thế nào?",
                [("A", "Thay thế toàn bộ Hỗn hợp sữa đặc (HHSĐ) và đường nước bằng 25gr sữa đặc (Size Phê) hoặc 40gr sữa đặc (Size La) ở bước 1"), ("B", "Vẫn giữ nguyên 70gr HHSĐ như bình thường"), ("C", "Bỏ cả HHSĐ lẫn bột sữa, chỉ pha cốt trà với đá"), ("D", "Cho thêm 50ml nước lọc")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Sop,
                "[Phê La - Trang 10 & 13] Định lượng đá 100% tiêu chuẩn cho nhóm Trà sữa không topping, Trà sữa có topping và nhóm Gấm / Ô Long Đào Hồng / Lụa Đào khác nhau thế nào?",
                [("A", "Trà sữa không topping: Ngang miệng cốc | Trà sữa có topping (và Si Mơ, Bòng Bưởi): Cách miệng cốc 0.5cm | Gấm, Ô Long Đào Hồng, Lụa Đào, Matcha Coco: Cách miệng cốc 1cm"), ("B", "Tất cả mọi món đều xúc đá tràn lên trên miệng cốc 2cm"), ("C", "Tất cả đều cách miệng cốc 4cm"), ("D", "Không cần phân biệt món có hay không có topping")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Technique,
                "[Phê La - Trang 19-20] Tư thế cầm bình Shaker chuẩn và thao tác đong syrup cho các món Gấm, Ô Long Đào Hồng, Trà Vỏ Cà Phê, Si Mơ là gì?",
                [("A", "Tay thuận ngón cái giữ nắp nhỏ, 4 ngón giữ thân bình, tay kia đỡ đáy, lắc ngang vai dứt khoát; khi đong syrup phải gõ/lắc zic đong vào thành cốc để lấy hết hoàn toàn syrup"), ("B", "Cầm bằng 1 tay lắc thấp dưới hông"), ("C", "Không cần đậy nắp nhỏ khi lắc"), ("D", "Đong syrup xong đổ nhanh không cần gõ zic")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Sop,
                "[Phê La - Trang 25] Trong công thức món 'LangBiang' (Nitro Cold Brew), bước xử lý 1 lát cam vàng và 35gr Mứt Hoa Nhài (6 bông) cho Size La được thực hiện thế nào?",
                [("A", "Dầm 1 lát cam vàng với cốt chanh xanh, trà Nitro Cold Brew và đường ở Shaker 1 -> Lọc qua rây sang Shaker 2 đã có 35gr mứt hoa nhài (để loại bỏ tép và lát cam) -> Dùng đầu 3 bar spoon chặn hoa nhài khi rót rồi decor hoa nhài + 1 ngọn húng lủi lên trên"), ("B", "Cho cả lát cam dầm nát vào thẳng ly khách uống không cần lọc"), ("C", "Xay nhuyễn hoa nhài và cam vàng trong máy xay sinh tố"), ("D", "Đun sôi trà Nitro Cold Brew với mứt nhài")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Sop,
                "[Phê La - Trang 28 & 82] Khi pha món 'Matcha Coco Latte' và bảo quản 'Kem Mây Matcha Coco Cream', quy tắc bắt buộc nào phải tuân thủ?",
                [("A", "Kem Mây có HSD 30 giờ bảo quản lạnh (ủ lạnh 5h), tuyệt đối KHÔNG được fill chồng (gối đầu) dù cùng hay khác date; khi decor thạch phải thả nhẹ nhàng tránh làm loang vỡ kết cấu Kem Mây"), ("B", "Được phép đổ chồng Kem Mây mới lên bình Kem Mây cũ còn thừa"), ("C", "Bảo quản Kem Mây ở nhiệt độ phòng 30°C trong 5 ngày"), ("D", "Khuấy tan Kem Mây vào sữa dừa trước khi đưa khách")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Equipment,
                "[Phê La - Trang 29-30] Khi xay món 'Matcha Phan Xi Păng' (1 ly Size Phê, chóp 350gr), chế độ nút bấm trên Máy HBH 850 và Máy HBH 855 khác nhau ra sao?",
                [("A", "Máy HBH 850: Nhấn Pulse phá đá 2 lần (10s + 5s) rồi nhấn nút C (Jump 4 - 32 giây) | Máy HBH 855: Nhấn Pulse phá đá 5s rồi nhấn nút 4 (Bowl: Med-Low 10s / High 40s = tổng 50 giây)"), ("B", "Cả hai máy đều chỉ bấm Pulse 3 giây là xong"), ("C", "Dùng vòi sục hơi để làm đá xay"), ("D", "Xay trong vòng 5 phút liên tục")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Sop,
                "[Phê La - Trang 41-43] Món 'Đà Lạt' sử dụng loại hạt Espresso nào, định lượng bao nhiêu gram và xử lý nhiệt độ ra sao trước khi pha?",
                [("A", "Dùng shot đơn Espresso 1 (70% Arabica Brazil + 30% Robusta VN): 11gr cà phê chiết xuất 28-36s thu 28gr thành phẩm, sau đó cho 2 viên đá vào làm mát trước khi rót vào hỗn hợp sữa đặc + whipping"), ("B", "Dùng 30gr cà phê Robusta pha phin đổ đang sôi vào whipping"), ("C", "Dùng Espresso 2 (50% Colombia + 50% Ethiopia) 25gr"), ("D", "Không dùng cà phê trong món Đà Lạt")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Ingredients,
                "[Phê La - Trang 57-61] Quy tắc nhận và bảo quản trái cây tươi (Cam vàng 250-300g, Chanh vàng 150-200g, Chanh xanh 46-60g, Húng lủi) khi san chiết sang túi zip Phê La là gì?",
                [("A", "Xé bỏ túi nilon của NCC, san chiết sang túi zip Phê La kèm tem HSD và TUYỆT ĐỐI KHÔNG rửa với nước trước khi bảo quản (chỉ rửa sạch ngay trước khi đem sơ chế/sử dụng)"), ("B", "Ngâm rửa toàn bộ trái cây ngập nước rồi cho còn ướt vào túi zip buộc kín"), ("C", "Giữ nguyên trong bao tải của nhà cung cấp dưới sàn"), ("D", "Cắt đôi toàn bộ trái cây ngay khi vừa nhận hàng")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Ingredients,
                "[Phê La - Trang 66-70] Tiêu chuẩn sơ chế Chanh Vàng (bào vỏ, cắt lát, vắt cốt) tại Phê La quy định như thế nào?",
                [("A", "Bào vỏ: chỉ bào lớp vỏ màu vàng (2gr/khay thạch), không bào sâu vào cùi trắng; Cắt lát: máy cắt nấc 3 dày 0.3-0.4cm, gắp sạch hạt 2 mặt, lát dùng cho Sữa Chua Bòng Bưởi phải đạt 11g - 14g"), ("B", "Bào hết cả lớp cùi trắng dày để tăng trọng lượng"), ("C", "Giữ nguyên hạt chanh khi cho vào máy xay sinh tố"), ("D", "Cắt lát dày 2cm bằng tay không cần cân")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.CommonMistakes,
                "[Phê La - Trang 72-74] Khi chuẩn bị 'Đào Hồng Dầm', tiêu chuẩn nào phân biệt mẻ đào ĐẠT và KHÔNG ĐẠT?",
                [("A", "Khui 100% nguyên lon (không chia nhỏ lon), dầm tối đa 3 lần sao cho miếng đào ĐẠT vẫn thấy rõ hình dạng (còn khối, còn cạnh); nếu dầm quá nát thành dạng cháo là KHÔNG ĐẠT"), ("B", "Cho vào máy xay sinh tố xay nhuyễn thành sinh tố đào"), ("C", "Chỉ khui 1/2 lon, nửa còn lại để nguyên trong lon thiếc cất tủ lạnh"), ("D", "Đun sôi đào hồng trên bếp trước khi dầm")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Sop,
                "[Phê La - Trang 80-81] Trong Quy trình Pha Cà Phê Phin 200gr (nước sôi 95°C, tổng 800gr nước), thành phẩm thu được và hạn sử dụng (HSD) sau khi ngâm đá làm lạnh về 2-5°C là?",
                [("A", "Thu được 500gr cốt cà phê (±10gr); HSD dùng cho Phê Đen / Phê Nâu là 12 giờ đầu, dùng cho Phê Xỉu Vani / Thạch Xỉu Vani là 48 giờ"), ("B", "Thu được 800gr cốt cà phê và dùng trong 7 ngày ở nhiệt độ phòng"), ("C", "Chỉ nén 1 lần trên mặt cân điện tử"), ("D", "Dùng nước nguội 50°C để ủ phin")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Sop,
                "[Phê La - Trang 84-93] Quy trình Làm lạnh cấp tốc và Cắt khay Thạch khoai nưa (Trà Vỏ, Matcha, Chanh Vàng, Đào Hồng, Xỉu Vani - HSD 72h) được thực hiện ra sao?",
                [("A", "Đặt khay thạch đậy kín vào góc hộp nhựa Việt Nhật, cho 1kg đá viên + 500ml nước lọc vào góc còn lại ngâm 30 phút; khi cắt thực hiện 10 đường cắt dọc x 13 đường cắt ngang (khoảng cách 1 - 1.5cm)"), ("B", "Đổ trực tiếp đá viên lên mặt thạch đang nóng"), ("C", "Để ngoài nhiệt độ phòng 12 tiếng mới cất tủ"), ("D", "Cắt ngẫu nhiên không theo thứ tự đường tâm")],
                ["A"]),
            (QuestionType.SingleChoice, ModuleType.Sop,
                "[Phê La - Trang 95] Quy trình Nấu Trân Châu chuẩn tại Phê La có thời gian nấu - ủ, nhiệt độ nồi ủ và hạn sử dụng sau khi nấu là bao nhiêu?",
                [("A", "Nấu 40 phút + ủ 30 phút (tổng 70 phút), rửa sạch nhớt bằng 5 lít nước lọc, trộn nước đường và giữ ấm trong nồi ủ 40°C, định lượng 1 shot là 60-65gr, HSD tối đa 5 giờ sau khi nấu"), ("B", "Nấu 10 phút rồi bỏ vào tủ đông dùng trong 3 ngày"), ("C", "Giữ trong nồi ủ ở 95°C suốt 24 giờ"), ("D", "Không cần rây bột vụn và không cần rửa nước lọc sau khi nấu")],
                ["A"]),
        ];

        foreach (var (type, mod, text, opts, correct) in bank)
        {
            if (existingTexts.Contains(text)) continue;
            var item = QuestionBankItem.Create(type, text, [.. opts.Select(o => new QuizOption(o.Key, o.Val))],
                correct, null, mod, trainerId, now);
            db.QuestionBank.Add(item);
        }
        await db.SaveChangesAsync(ct);
    }

    private static async Task<Dictionary<string, Course>> SeedCoursesAsync(
        BrewForgeDbContext db,
        Dictionary<string, Recipe> recipes,
        Dictionary<long, RecipeVersion> releasedVersions,
        Dictionary<long, Ingredient> ingredientsById,
        long trainerId,
        long trainingMgrId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var existing = await db.Courses
            .Include(c => c.Modules).ThenInclude(m => m.Lessons)
            .Include(c => c.Quiz).ThenInclude(q => q.Questions)
            .ToListAsync(ct);

        var byKey = new Dictionary<string, Course>(StringComparer.Ordinal);
        foreach (var c in existing)
        {
            if (c.RecipeVersionId is { } vid)
            {
                var rCode = recipes.Values.FirstOrDefault(r => releasedVersions.GetValueOrDefault(r.Id)?.Id == vid)?.RecipeCode;
                if (rCode is not null) byKey[rCode] = c;
            }
            else if (c.CourseType == CourseType.Induction)
            {
                byKey.TryAdd("INDUCTION", c);
            }
            else if (c.CourseType == CourseType.Equipment)
            {
                if (c.Title.Contains("Phê La", StringComparison.OrdinalIgnoreCase))
                    byKey.TryAdd("EQUIP-PHELA", c);
                else
                    byKey.TryAdd("EQUIPMENT", c);
            }
        }

        // 1. Seed INDUCTION and EQUIPMENT foundation courses (PUBLISHED)
        if (!byKey.ContainsKey("INDUCTION"))
        {
            var c = Course.Create(CourseType.Induction, "Hội nhập Barista & Quy chuẩn Vận hành Quầy Bar Phê La - BrewForge", null, trainerId);
            db.Courses.Add(c);
            await db.SaveChangesAsync(ct);

            PopulateUnboundCourse(c, "tiêu chuẩn an toàn vệ sinh thực phẩm, quy tắc Re-fill 3 khung giờ (9h-12h, 13h-15h, 18h-20h), Date trà D+5 và văn hóa phục vụ Phê La");
            c.Submit();
            c.Approve(trainingMgrId, now.AddDays(-35));
            await db.SaveChangesAsync(ct);
            byKey["INDUCTION"] = c;
        }

        if (!byKey.ContainsKey("EQUIPMENT"))
        {
            var c = Course.Create(CourseType.Equipment, "Làm chủ Thiết bị Quầy Pha Chế, Vòi Sục Trà & Máy Xay HBH 850/855", null, trainerId);
            db.Courses.Add(c);
            await db.SaveChangesAsync(ct);

            PopulateUnboundCourse(c, "vận hành Máy định lượng (Đường/HHSĐ/Bột sữa), Vòi sục trà sữa áp suất >= 1.4 bar, Máy xay HBH 850/855, Bình Nitro iSi và vệ sinh sâu CAFIZA thứ 7 hàng tuần");
            c.Submit();
            c.Approve(trainingMgrId, now.AddDays(-32));
            await db.SaveChangesAsync(ct);
            byKey["EQUIPMENT"] = c;
        }

        if (!byKey.ContainsKey("EQUIP-PHELA"))
        {
            var c = Course.Create(CourseType.Equipment, "Quy chuẩn Sơ chế Trái cây, Nấu Thạch Khoai Nưa 72h, Trân Châu 5h & Kem Mây Phê La", null, trainerId);
            db.Courses.Add(c);
            await db.SaveChangesAsync(ct);

            PopulatePheLaPrepCourse(c);
            c.Submit();
            c.Approve(trainingMgrId, now.AddDays(-28));
            await db.SaveChangesAsync(ct);
            byKey["EQUIP-PHELA"] = c;
        }

        // 2. Seed PRODUCT courses for all released recipes (R01..R08, R10 + Phê La PL01..PL12)
        string[] productRecipeCodes =
        [
            "R01", "R02", "R03", "R04", "R05", "R06", "R07", "R08", "R10",
            "PL01", "PL02", "PL03", "PL04", "PL05", "PL06", "PL07", "PL08", "PL09", "PL10", "PL11", "PL12"
        ];
        foreach (var code in productRecipeCodes)
        {
            if (byKey.ContainsKey(code)) continue;
            if (!recipes.TryGetValue(code, out var recipe) || !releasedVersions.TryGetValue(recipe.Id, out var version)) continue;

            var prefix = code.StartsWith("PL", StringComparison.Ordinal) ? "[Phê La SOP]" : "Chuẩn hóa Pha Chế:";
            var course = Course.Create(CourseType.Product, $"{prefix} {recipe.Name} ({recipe.RecipeCode})", version, trainerId);
            db.Courses.Add(course);
            await db.SaveChangesAsync(ct);

            PopulateProductCourse(course, recipe, version, ingredientsById);

            course.Submit();
            // Leave R03 in PENDING_APPROVAL so Training Manager always has a complete candidate ready to review/approve!
            if (code != "R03")
            {
                course.Approve(trainingMgrId, now.AddDays(-25));
            }
            await db.SaveChangesAsync(ct);
            byKey[code] = course;
        }

        return byKey;
    }

    private static void PopulatePheLaPrepCourse(Course course)
    {
        foreach (var module in course.OrderedModules())
        {
            var (l1Title, l1Body, l2Title, l2Body, qText, opts, correct) = module.ModuleType switch
            {
                ModuleType.ProductOverview => (
                    "1. Hệ thống Bán thành phẩm & Topping thủ công Phê La (Trang 57-95)",
                    "Toàn bộ trái cây tươi (Cam vàng, Chanh vàng, Chanh xanh, Húng lủi), Cốt cà phê phin, Kem Mây, Hỗn hợp sữa đặc (HHSĐ), 5 loại Thạch khoai nưa và Trân châu đều được sơ chế chuẩn hóa tại quầy.",
                    "2. Quy tắc kiểm nhận hàng hóa với phiếu Order (Trang 57-58)",
                    "Sử dụng cân 30kg và cân tiểu ly kiểm tra định lượng & độ tươi: Cam vàng 250-300g/quả, Chanh vàng 150-200g/quả, Chanh xanh 46-60g/quả, Húng lủi lá tươi không úng héo.",
                    "Định lượng tiêu chuẩn mỗi quả Cam vàng, Chanh vàng và Chanh xanh khi kiểm nhận hàng tại Phê La là bao nhiêu?",
                    new QuizOption[]
                    {
                        new("A", "Cam vàng: 250-300g/quả | Chanh vàng: 150-200g/quả | Chanh xanh: 46-60g/quả"),
                        new("B", "Tất cả các loại quả đều 100g/quả"),
                        new("C", "Không cần cân kiểm tra khi nhận hàng"),
                        new("D", "Cam vàng 50g, Chanh vàng 500g"),
                    },
                    "A"),
                ModuleType.Ingredients => (
                    "1. Bảo quản Trái cây trong Túi Zip Phê La & Sơ chế Chanh/Cam/Đào (Trang 59-74)",
                    "• Trái cây san chiết sang túi zip Phê La TUYỆT ĐỐI KHÔNG rửa nước trước khi cất tủ mát.\n• Chanh vàng: Bào phần vỏ vàng (2g/khay thạch, tránh cùi trắng), cắt máy nấc 3 dày 0.3-0.4cm (lấy 11-12 lát giữa, gắp sạch hạt 2 mặt, lát chuẩn 11-14g).\n• Đào hồng: Khui 100% nguyên lon, dầm nhẹ tối đa 3 lần còn khối/cạnh.",
                    "2. Công thức Kem Mây Matcha Coco (HSD 30h) & Hỗn Hợp Sữa Đặc HHSĐ (HSD 72h) (Trang 82-83)",
                    "• Kem Mây: 300g Đường nước + 600g Whipping Anchor + 105g Bột Matcha rây mịn + 1500g Sữa dừa. Đánh mức 2.2 (1 phút) -> mức 2.3 (4 phút), lọc qua rây tự nhiên, ủ lạnh 5h, HSD 30h (không gối đầu).\n• HHSĐ: 950g Đường nước + 4500g Sữa đặc (không tare cân về 0), đánh mức 2 trong 1 phút, HSD 72h.",
                    "Công thức chuẩn của 1 mẻ Hỗn Hợp Sữa Đặc (HHSĐ - Trang 83) và hạn sử dụng là bao nhiêu?",
                    new QuizOption[]
                    {
                        new("A", "950gr Đường nước + 4500gr Sữa đặc, đánh mức 2 trong 1 phút, HSD 72 giờ"),
                        new("B", "1000gr Đường cát + 1000gr Sữa tươi, HSD 7 ngày"),
                        new("C", "500gr Sữa đặc + 500gr Nước sôi, HSD 12 giờ"),
                        new("D", "Không cần đánh máy, chỉ khuấy tay"),
                    },
                    "A"),
                ModuleType.Equipment => (
                    "1. Quy trình Vệ sinh & Nạp Bình Xịt Nitro Cold Brew iSi (Trang 75)",
                    "B1: Xả hết khí gas -> B2: Tháo nắp -> B3-B4: Vệ sinh nắp, piston, ron cao su và thân bình bằng nước nóng (quấn khăn đen) -> B5: Cho đá làm lạnh thân bình rồi đổ bỏ đá/nước -> B6: Test vị và cân 1000gr trà Cold Brew -> B7: Lắp 1 viên gas iSi vặn đến khi xì hết gas.",
                    "2. Bộ Dụng cụ Ủ Cà Phê Phin 200gr / 100gr & Nồi Nấu Trân Châu (Trang 79-81, 94)",
                    "Ấm đun Brewista chuẩn 95°C, Phin ủ cà phê kèm phin nén, Thìa bar đầu đinh, Đồng hồ bấm giờ, Nhiệt kế, Nồi nấu trân châu tự động và Hộp nhựa Việt Nhật 20.7L làm lạnh thạch.",
                    "Khi nạp bình Nitro Cold Brew (Trang 75), định lượng trà Cold Brew và số viên gas iSi cho 1 bình chuẩn là bao nhiêu?",
                    new QuizOption[]
                    {
                        new("A", "Cân đúng 1000gr trà Cold Brew (sau khi đã tráng lạnh bình bằng đá) và lắp 1 viên gas iSi"),
                        new("B", "Cân 500gr trà và lắp 3 viên gas iSi"),
                        new("C", "Đổ trà đang sôi 100°C vào bình xịt"),
                        new("D", "Không cần xả hết khí gas cũ trước khi mở nắp bình"),
                    },
                    "A"),
                ModuleType.Sop => (
                    "1. Quy trình Nấu 5 loại Thạch Khoai Nưa Phê La - HSD 72h (Trang 84-88)",
                    "• Thạch Trà Vỏ (800ml nước RO + 1 gói bột thạch 182-184g + 100ml trà vỏ + 30ml siro mơ + 5g ô mai -> thu 1025g±25g).\n• Thạch Ô Long Matcha (800ml nước RO + 1 gói bột thạch + 50g sữa dừa + 100g Kem Mây -> thu 1040g±25g).\n• Thạch Trà Chanh Vàng (700ml nước + 1 gói bột thạch + 120ml Cold Brew + 2g vỏ chanh + 40ml cốt chanh -> thu 970g±25g).\n• Thạch Trà Đào Hồng (700ml nước + 1 gói bột thạch + 120ml trà đào hồng + 50g đào dầm -> thu 960g±25g).\n• Thạch Xỉu Vani (800ml nước + 1 gói bột thạch + 25g sốt vani + 30g whipping + 70ml sữa dừa + 100ml cà phê phin -> thu 1150g±25g).",
                    "2. Quy trình Nấu Trân Châu Chuẩn 70 Phút & Ủ 40°C (Trang 95)",
                    "Rây sạch bột vụn (không lẫn gói hút ẩm) -> Đun sôi nước theo tỷ lệ (1kg TC : 3000ml nước) -> Khuấy tạo sóng rồi đổ TC vào khuấy 5 phút -> Đóng nắp nấu 40 phút + ủ 30 phút -> Rửa 5L nước lọc sạch nhớt -> Trộn nước đường (150g đường + 50ml nước nóng cho 1kg TC) và ủ ở 40°C (HSD 5 giờ).",
                    "Tất cả 5 loại Thạch khoai nưa tại Phê La có thời gian đun sôi ở nhiệt độ nào và hạn sử dụng bảo quản lạnh 2-5°C là bao lâu?",
                    new QuizOption[]
                    {
                        new("A", "Đun sôi 5 - 6 phút ở nhiệt độ 90 - 95°C; để nguội 30 phút rồi bảo quản lạnh 2-5°C (sau 1 tiếng mới dùng), HSD 72 giờ"),
                        new("B", "Đun sôi 30 phút ở 100°C, HSD 24 giờ"),
                        new("C", "Không cần đun sôi, chỉ pha nước ấm, HSD 7 ngày"),
                        new("D", "Bảo quản trong nồi ủ nóng 40°C"),
                    },
                    "A"),
                ModuleType.Technique => (
                    "1. Kỹ thuật Nén Phin 5 Góc & Làm Lạnh Gián Tiếp Cà Phê Phin (Trang 80-81)",
                    "Khi ủ cà phê phin (200gr hoặc 100gr): Tuyệt đối không thao tác nén trên mặt cân điện tử. Giữ phin nén và dùng thìa bar (đầu đinh) ấn đều lực 5 điểm (4 góc thành phin + 1 điểm giữa) qua 3 lần châm nước 95°C. Sau khi chiết xuất 10 phút, ngâm chai cà phê vào ca nước đá để hạ nhiệt nhanh về 2-5°C.",
                    "2. Kỹ thuật Cắt Thạch Chuẩn 10 Đường Dọc x 13 Đường Ngang (Trang 92-93)",
                    "Dùng dao cán đen cắt trực tiếp trong khay: Cắt 10 đường dọc (khoảng cách 1-1.5cm) và 13 đường ngang lấy đường số (1) ở chính giữa làm tâm để hạt thạch đều tăm tắp.",
                    "Khi ủ Cà phê Phin 200gr/100gr (Trang 80-81), thao tác nén phin bằng thìa bar đầu đinh được quy định như thế nào?",
                    new QuizOption[]
                    {
                        new("A", "Không đặt trên mặt cân để ấn; giữ phin nén và ấn đều lực 5 góc (4 lần ở các góc thành phin và 1 lần ở giữa phin nén)"),
                        new("B", "Đặt trực tiếp phin lên cân tiểu ly rồi dùng hết sức đè mạnh"),
                        new("C", "Không dùng nắp gài phin nén"),
                        new("D", "Khuấy liên tục trong suốt 15 phút chiết xuất"),
                    },
                    "A"),
                ModuleType.CommonMistakes => (
                    "1. Các lỗi nghiêm trọng khi sơ chế Trái cây, Kem Mây và Thạch",
                    "• Rửa trái cây trước khi cho vào túi zip làm đọng nước gây mốc/nhũn nhanh.\n• Khi lọc Kem Mây dùng spatula miết mạnh qua rây làm vón hạt matcha.\n• Không vớt sạch bọt trên mặt khay thạch làm thạch bị rỗ mặt.",
                    "2. Lỗi cắt sẵn quá nhiều thạch và gối đầu nguyên liệu",
                    "Cắt sẵn quá nhiều thạch một lúc khiến thạch bị tách nước và bở; đổ chồng Kem Mây hoặc Trà Cold Brew khác mẻ làm nhiễm khuẩn chéo.",
                    "Khi lọc hỗn hợp Kem Mây Matcha Coco qua rây (Trang 82), tại sao không được dùng spatula miết mạnh xuống mặt rây?",
                    new QuizOption[]
                    {
                        new("A", "Phải để lọc chảy tự nhiên (không miết) để giữ lại cặn vón và thu được hỗn hợp Kem Mây mịn mượt nhất"),
                        new("B", "Vì làm rách rây inox"),
                        new("C", "Vì làm bay hơi sữa dừa"),
                        new("D", "Được phép miết mạnh thoải mái"),
                    },
                    "A"),
                _ => (
                    "1. Xử lý khi Làm lạnh cấp tốc Khay Thạch sau 30 phút chưa đông (Trang 91)",
                    "Khi ngâm khay thạch trong hộp nhựa Việt Nhật (1kg đá + 500ml nước lọc) hết 30 phút mà kiểm tra bề mặt thạch chưa đông cứng và đá đã tan: bổ sung thêm 300gr đá viên vào góc hộp và bấm đồng hồ ngâm thêm 5 phút.",
                    "2. Xử lý khi phát hiện Nha Đam khác hãng hoặc nguyên liệu lệch chuẩn (Trang 77)",
                    "Khi kiểm tra túi Nha Đam nếu không phải hãng Amazingon: để riêng tuyệt đối không sử dụng và báo ngay lên nhóm QC để kiểm tra với Nhà cung cấp.",
                    "Trong quy trình làm lạnh cấp tốc khay thạch (Trang 91), nếu sau 30 phút thạch chưa đông đủ và đá bị tan hết thì xử lý thế nào?",
                    new QuizOption[]
                    {
                        new("A", "Cho thêm 300gr đá viên vào góc còn lại của hộp nhựa Việt Nhật rồi bấm đồng hồ ngâm thêm 5 phút"),
                        new("B", "Đổ nước đá trực tiếp vào bên trong khay thạch"),
                        new("C", "Mang ra cắt ngay khi thạch còn lỏng"),
                        new("D", "Đem đun sôi lại từ đầu"),
                    },
                    "A"),
            };

            course.AddLesson(module, l1Title, l1Body, null);
            course.AddLesson(module, l2Title, l2Body, null);
            course.SetModuleDuration(module, module.ModuleType == ModuleType.Sop ? 30 : 20);
            course.AddQuizQuestion(module.Id, qText, opts, correct);
        }
    }

    private static void PopulateUnboundCourse(Course course, string focus)
    {
        foreach (var module in course.OrderedModules())
        {
            var (l1Title, l1Body, l2Title, l2Body) = module.ModuleType switch
            {
                ModuleType.ProductOverview => (
                    "1. Sứ mệnh 'Một công thức - Một chuẩn vị' tại Phê La & BrewForge",
                    $"Tìm hiểu {focus}. Mọi nhân sự quầy pha chế đều tuân thủ quy trình kiểm soát phiên bản thống nhất.",
                    "2. Tác phong Barista chuyên nghiệp & Quy chuẩn phục vụ 3 kênh (Tại chỗ - Mang về - Giao hàng)",
                    "Với topping gọi thêm, Thu ngân xác nhận khách muốn để chung hay để riêng vào cốc bã mía; đơn lon Plus đi xa đóng thùng xốp phủ đá kèm card cảm ơn."),
                ModuleType.Ingredients => (
                    "1. Khung giờ Re-fill bắt buộc & Quy tắc Date Trà D+5 (Trang 2-5)",
                    "Kiểm tra và fill nguyên vật liệu vào các khung giờ: Sáng (9h-12h), Chiều (13h-14h-15h), Tối (18h-19h-20h) với đồng hồ hẹn giờ 1 tiếng/lần.",
                    "2. Quy tắc vạch Min - Max khoang máy định lượng & Bảo quản qua đêm (Trang 3, 5)",
                    "Mức MAX cách miệng khoang 2cm, mức MIN luôn ngập vượt qua con ốc bên hông. Cuối ngày bắt buộc đậy nắp + bọc wrap thực phẩm kín bên ngoài."),
                ModuleType.Equipment => (
                    "1. Kiểm tra thông số an toàn thiết bị trước ca (BR-10)",
                    "Kiểm tra áp suất vòi sục trà sữa (>= 1.4 bar, xả vòi đủ 4 tia), máy Espresso (9 bar), máy xay HBH 850/855 và cân tiểu ly.",
                    "2. Quy trình vệ sinh vòi sục trong ca & Vệ sinh sâu CAFIZA thứ 7 hàng tuần",
                    "Vệ sinh vòi ngay sau khi sục khác loại hoặc sau 5 ly liên tiếp cùng loại; thứ 7 hàng tuần vệ sinh sâu máy pha cà phê bằng bột chuyên dụng CAFIZA."),
                ModuleType.Sop => (
                    "1. Quy trình Sục Trà Sữa Lạnh & Nóng chuẩn Phê La (Trang 6-9)",
                    "B1: Xả vòi (áp suất >= 1.4) -> B2: Nghiêng cốc 45° ngập 1/3 đầu vòi ở giữa ly -> B3: Mở xoáy đến 30°C rồi dựng thẳng -> B4: Đi tay 5-7 vòng (1 Giữa - 2 Đáy - 1 Giữa - 1 Mặt) -> B5: Dừng ở 50-60°C (Trà nóng làm mát bằng đá rồi sục lần 2 lên 60-65°C).",
                    "2. Bảng định lượng Đá chuẩn 100% / 70% / 50% / 30% (Trang 10, 35)",
                    "Trà sữa không topping: Ngang miệng cốc | Có topping / Si Mơ / Bòng Bưởi: Cách miệng 0.5cm | Gấm / Đào Hồng / Lụa Đào / Matcha Coco: Cách miệng 1cm. Mỗi mức giảm 70%/50%/30% hạ tương ứng 1cm/2cm/3cm."),
                ModuleType.Technique => (
                    "1. Kỹ thuật Lắc Bình Shaker & Gõ Zic Đong Syrup (Trang 19-20)",
                    "Tay thuận ngón cái giữ nắp nhỏ, 4 ngón giữ thân bình, tay còn lại đỡ đáy, lắc ngang vai dứt khoát 10-20 nhịp. Khi đong syrup phải gõ zic vào thành shaker để lấy hết hoàn toàn.",
                    "2. Kỹ thuật Cào Đáy Kiểm Tra Dị Vật & Tạo Chóp Đá Xay (Trang 8, 29-34)",
                    "Dùng thìa inox cán dài khuấy đảo từ trong ra ngoài, cào nhẹ đáy và thành ly kiểm tra bột sữa còn sót; với món đá xay cân đúng khối lượng chóp (350g/355g/440g)."),
                ModuleType.CommonMistakes => (
                    "1. Lỗi 'Lên đường' (cháy sữa đặc) và còn cặn bột sữa khi sục trà",
                    "Do cắm vòi sục quá sâu xuống đáy ly ngay từ đầu hoặc giữ yên vòi sục ở đáy mà không đi tay đúng 5-7 vòng.",
                    "2. Lỗi sai lệch định lượng bơm do để khoang chứa dưới vạch Min",
                    "Để nguyên vật liệu cạn dưới con ốc bên hông hoặc đổ tràn mép làm sai lệch áp lực bơm định lượng."),
                _ => (
                    "1. Xử lý khi thiếu Bột sữa hoặc thiếu HHSĐ/Đường giữa chừng (Trang 4)",
                    "• Thiếu Bột sữa: Đặt ly rỗng lên cân -> Tare về 0 -> Đặt ly đang thiếu lên cân xem khối lượng hiện tại -> Đong bù cho đủ.\n• Thiếu HHSĐ/Đường: Đặt ly có đủ bột sữa lên cân -> Tare về 0 -> Đặt ly đang thiếu lên cân -> Đong bù lượng HHSĐ/Đường còn thiếu.",
                    "2. Xử lý đơn Giao hàng (Delivery) và đơn Đi xa",
                    "Đơn giao hàng các món lắc shaker cần dùng nắp shaker hoặc vợt vớt đá thừa; dòng Plus 500ml đi xa bọc chống sốc và đóng thùng xốp phủ đá kèm card cảm ơn."),
            };

            course.AddLesson(module, l1Title, l1Body, null);
            course.AddLesson(module, l2Title, l2Body, null);
            course.SetModuleDuration(module, module.ModuleType == ModuleType.Sop ? 25 : 15);

            var (qText, opts, correct) = DefaultQuestion(module.ModuleType, course.Title);
            course.AddQuizQuestion(module.Id, qText, opts, correct);
        }
    }

    private static void PopulateProductCourse(Course course, Recipe recipe, RecipeVersion version,
        Dictionary<long, Ingredient> ingredientsById)
    {
        var steps = version.OrderedSteps();
        var gateStepIds = steps.Where(s => !string.IsNullOrWhiteSpace(s.TechniqueGate)).Select(s => s.Id).ToList();
        if (gateStepIds.Count == 0 && steps.Count > 0) gateStepIds = [.. steps.Select(s => s.Id)];
        if (gateStepIds.Count > 0)
        {
            course.SetPracticalChecklist(gateStepIds, version);
        }

        var stepById = steps.ToDictionary(s => s.Id);
        var usedIngredients = steps.SelectMany(s => s.Ingredients)
            .Select(i => ingredientsById.GetValueOrDefault(i.IngredientId))
            .Where(i => i is not null)
            .DistinctBy(i => i!.Id)
            .ToList();
        var ingSummary = string.Join(", ", usedIngredients.Select(i => $"{i!.Name} (HSD {i.ShelfLifeHours}h)"));
        var minShelf = usedIngredients.Count > 0 ? usedIngredients.Min(i => i!.ShelfLifeHours) : 8;

        foreach (var module in course.OrderedModules())
        {
            if (module.ModuleType == ModuleType.Technique)
            {
                foreach (var lesson in module.OrderedLessons())
                {
                    if (lesson.RecipeStepId is { } sid && stepById.TryGetValue(sid, out var st))
                    {
                        var text = $"[Điểm kiểm soát Technique Gate - Bước {st.StepOrder}] " +
                                   $"Thao tác: {st.ActionText}. " +
                                   $"Tiêu chuẩn kỹ thuật Phê La: {st.TechniqueGate ?? "Thực hiện đúng trình tự và sạch sẽ"}. " +
                                   $"Thời gian chuẩn: {st.DurationSeconds ?? 30} giây.";
                        course.UpdateLesson(module, lesson, null, text, null);
                    }
                    else
                    {
                        course.UpdateLesson(module, lesson, lesson.Title,
                            $"Thực hành hoàn chỉnh kỹ thuật cho {recipe.Name} theo đúng checklist Phê La.", null);
                    }
                }
                course.SetModuleDuration(module, 20);
            }
            else if (module.ModuleType == ModuleType.CommonMistakes)
            {
                course.AddLesson(module, $"Lỗi thao tác & cảm quan thường gặp ở {recipe.Name}",
                    $"• Chiết xuất/sục sai nhiệt độ hoặc sai thời gian chuẩn dẫn đến vị {(recipe.Category == RecipeCategory.Tea ? "lên đường (cháy sữa đặc), còn cặn bột sữa hoặc mất hương trà" : "chua gắt/đắng khét hoặc tách lớp")}.\n" +
                    $"• Không lắc can trà đủ 10 nhịp hoặc không gõ zic đong vào thành shaker làm thiếu hụt syrup.\n" +
                    $"• Sử dụng nguyên liệu ({ingSummary}) vượt quá cửa sổ hạn dùng BR-11 ({minShelf} giờ).", null);
                course.AddLesson(module, $"Bảng điều chỉnh Độ ngọt (120%/100%/70%/50%/30%/0%) & Đá cho {recipe.Name}",
                    "• Với nhóm Trà sữa: giảm đường sẽ giảm tương ứng định lượng HHSĐ (70g -> 65g -> 60g -> 50g cho Size La); nếu 0% đường thì thay HHSĐ + đường bằng 25g (Size Phê) hoặc 40g (Size La) sữa đặc.\n" +
                    "• Với nhóm Trà trái cây & Cold Brew: giảm trực tiếp trên lượng Đường nước theo bảng quy chuẩn card pha chế.", null);
                course.SetModuleDuration(module, 15);
            }
            else if (module.ModuleType == ModuleType.ExceptionHandling)
            {
                course.AddLesson(module, $"Xử lý sự cố hết NVL giữa chừng & quá hạn BR-11 khi pha {recipe.Name}",
                    $"• Nếu máy định lượng hết Bột sữa hoặc HHSĐ/Đường giữa chừng: đặt ly chuẩn lên cân -> Tare về 0 -> cân ly đang thiếu và đong bù chính xác (Trang 4).\n" +
                    $"• Nếu bất kỳ thành phần nào ({ingSummary}) vượt quá {minShelf}h: hủy bỏ lập tức theo BR-11 và chuẩn bị mẻ mới.", null);
                course.AddLesson(module, "Quy chuẩn đóng gói Tại chỗ - Mang về - Giao hàng & Xử lý phản hồi",
                    "• Đơn giao hàng (Delivery): vớt sạch đá thừa trong bình shaker bằng vợt (hoặc chặn bằng nắp shaker) trước khi rót ra ly.\n" +
                    "• Với topping gọi thêm: Thu ngân xác nhận khách muốn để chung vào ly hay để riêng vào cốc bã mía.", null);
                course.SetModuleDuration(module, 15);
            }

            // Add 1 targeted question per module (7 questions total per course quiz!)
            var (qText, opts, correct) = ProductQuestion(module.ModuleType, recipe, steps, usedIngredients!);
            course.AddQuizQuestion(module.Id, qText, opts, correct);
        }
    }

    private static (string Question, IReadOnlyList<QuizOption> Options, string Correct) ProductQuestion(
        ModuleType mod, Recipe recipe, IReadOnlyList<RecipeStep> steps, IReadOnlyList<Ingredient> ings)
    {
        var firstIng = ings.FirstOrDefault();
        var shortestIng = ings.OrderBy(i => i.ShelfLifeHours).FirstOrDefault();
        var gateStep = steps.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.TechniqueGate)) ?? steps.FirstOrDefault();
        var equipStep = steps.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.EquipmentClass));

        return mod switch
        {
            ModuleType.ProductOverview => (
                $"Món '{recipe.Name}' ({recipe.RecipeCode}) thuộc nhóm danh mục nào và gồm bao nhiêu bước pha chế chuẩn?",
                [
                    new("A", $"Nhóm {recipe.Category.Code()}, quy trình gồm {steps.Count} bước chuẩn hóa"),
                    new("B", "Đồ uống tự pha tự do không giới hạn số bước"),
                    new("C", "Chỉ gồm 1 bước trộn tất cả nguyên liệu"),
                    new("D", "Là sản phẩm đóng chai công nghiệp không qua pha chế"),
                ],
                "A"),
            ModuleType.Ingredients => (
                shortestIng is not null
                    ? $"Trong công thức '{recipe.Name}', nguyên liệu '{shortestIng.Name}' ({shortestIng.IngredientCode}) có hạn sử dụng sau chuẩn bị (BR-11) ngắn nhất là bao nhiêu giờ?"
                    : $"Nguyên tắc bảo quản nguyên liệu của '{recipe.Name}' yêu cầu điều gì?",
                shortestIng is not null
                    ? [
                        new("A", $"Tối đa {shortestIng.ShelfLifeHours} giờ ({shortestIng.StorageRule})"),
                        new("B", "72 giờ ở nhiệt độ phòng bất kỳ"),
                        new("C", "7 ngày trong thùng đá"),
                        new("D", "Không cần kiểm soát thời gian"),
                    ]
                    : [
                        new("A", "Tuân thủ nghiêm ngặt tem giờ mở nắp và nhiệt độ bảo quản"),
                        new("B", "Lưu trữ vô thời hạn"),
                        new("C", "Trộn lẫn nguyên liệu cũ và mới"),
                        new("D", "Bỏ qua kiểm tra hạn"),
                    ],
                "A"),
            ModuleType.Equipment => (
                equipStep is not null
                    ? $"Bước {equipStep.StepOrder} của '{recipe.Name}' sử dụng thiết bị chuẩn nào và phải tuân thủ quy tắc gì?"
                    : $"Khi pha chế '{recipe.Name}', thiết bị quầy bar cần đáp ứng điều kiện gì?",
                equipStep is not null
                    ? [
                        new("A", $"Sử dụng {equipStep.EquipmentClass} và thông số vận hành phải nằm trong khoảng Min-Max chuẩn (BR-10)"),
                        new("B", "Có thể nhồi quá mức Max để tăng độ đậm"),
                        new("C", "Dùng bất kỳ máy nào khác loại"),
                        new("D", "Không cần kiểm tra độ sạch thiết bị"),
                    ]
                    : [
                        new("A", "Sạch sẽ, hiệu chuẩn đúng và vệ sinh sau mỗi lượt phục vụ"),
                        new("B", "Vận hành ở công suất tối đa liên tục"),
                        new("C", "Bỏ qua khâu tráng nước nóng"),
                        new("D", "Tự ý tháo cảm biến nhiệt"),
                    ],
                "A"),
            ModuleType.Sop => (
                steps.Count > 0
                    ? $"Bước đầu tiên trong quy trình SOP của món '{recipe.Name}' là gì?"
                    : $"Quy trình SOP yêu cầu điều gì về thứ tự thực hiện?",
                steps.Count > 0
                    ? [
                        new("A", $"{steps[0].ActionText} (thời gian chuẩn {steps[0].DurationSeconds ?? 30}s)"),
                        new("B", "Cho đá vào trước khi thực hiện bước chiết xuất/định lượng đầu tiên"),
                        new("C", "Trang trí thành phẩm trước khi pha"),
                        new("D", "Làm bước cuối trước bước đầu"),
                    ]
                    : [
                        new("A", "Thực hiện đúng trình tự các bước theo đồ thị phụ thuộc"),
                        new("B", "Đảo lộn trình tự tùy ý"),
                        new("C", "Bỏ qua các bước trung gian"),
                        new("D", "Thực hiện tất cả đồng thời"),
                    ],
                "A"),
            ModuleType.Technique => (
                gateStep is not null
                    ? $"Điểm kiểm soát kỹ thuật (Technique Gate) quan trọng khi thực hiện '{recipe.Name}' là gì?"
                    : $"Mục đích của kiểm tra Technique Gate trong bài thi thực hành '{recipe.Name}' là gì?",
                gateStep is not null
                    ? [
                        new("A", gateStep.TechniqueGate ?? gateStep.ActionText),
                        new("B", "Rót thật nhanh không cần quan tâm nhiệt độ hay phân tầng"),
                        new("C", "Sử dụng nguyên liệu không cần cân đong"),
                        new("D", "Không cần giảng viên quan sát"),
                    ]
                    : [
                        new("A", "Đảm bảo thao tác thủ công đạt chuẩn đồng nhất cảm quan"),
                        new("B", "Giảm chi phí ly nhựa"),
                        new("C", "Bỏ qua bài thi lý thuyết"),
                        new("D", "Tăng giá bán sản phẩm"),
                    ],
                "A"),
            ModuleType.CommonMistakes => (
                firstIng is not null
                    ? $"Sai lầm nào dễ làm hỏng cân bằng hương vị của '{recipe.Name}' khi thao tác với {firstIng.Name}?"
                    : $"Khi phát hiện thành phẩm '{recipe.Name}' bị sai lệch mùi vị chuẩn, Barista phải làm gì?",
                [
                    new("A", "Định lượng sai công thức, sai nhiệt độ sục/chiết xuất hoặc dùng nguyên liệu quá hạn BR-11"),
                    new("B", "Cân đong chính xác theo bảng công thức đã phát hành"),
                    new("C", "Tuân thủ đúng thời gian chiết xuất tiêu chuẩn"),
                    new("D", "Vệ sinh dụng cụ sạch sẽ trước khi pha"),
                ],
                "A"),
            _ => (
                $"Khi gặp sự cố thiếu hụt nguyên liệu trong máy định lượng hoặc quá hạn BR-11 khi pha '{recipe.Name}', giải pháp đúng là?",
                [
                    new("A", "Đặt ly chuẩn lên cân Tare về 0 để đong bù chính xác nếu hết giữa chừng; hủy ngay nếu nguyên liệu quá hạn BR-11"),
                    new("B", "Tận dụng nốt phần quá hạn để đỡ tốn chi phí"),
                    new("C", "Tự ý đổi sang loại topping/sữa khác không có trong SOP"),
                    new("D", "Pha loãng thêm nước để bù dung tích"),
                ],
                "A"),
        };
    }

    private static (string Question, IReadOnlyList<QuizOption> Options, string Correct) DefaultQuestion(
        ModuleType mod, string title) =>
        (
            $"Trong học phần {mod.Code()} của khóa '{title}', tiêu chuẩn nào là bắt buộc tại Phê La - BrewForge?",
            [
                new("A", "Tuân thủ tuyệt đối công thức chuẩn Phê La, quy tắc BR-10/BR-11, khung giờ Re-fill và quy trình vệ sinh thực phẩm"),
                new("B", "Thay đổi linh hoạt công thức theo kinh nghiệm cá nhân"),
                new("C", "Bỏ qua việc ghi nhận tem hạn sử dụng"),
                new("D", "Không cần kiểm tra thiết bị đầu ca"),
            ],
            "A");

    private static async Task SeedTrainingAndCertificatesAsync(
        BrewForgeDbContext db,
        Dictionary<string, Course> courses,
        Dictionary<string, Branch> branches,
        long trainerId,
        long trainingMgrId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var trainee1 = await UserIdAsync(db, "trainee", ct);
        var trainee2 = await UserIdAsync(db, "trainee2", ct);
        var trainee3 = await UserIdAsync(db, "trainee3", ct);
        var trainee4 = await UserIdAsync(db, "trainee4", ct);

        var pastTime = now.AddDays(-20);
        var rules = TrainingRules.Default;
        var sha = Convert.ToHexString(SHA256.HashData("seed-practical-evidence"u8)).ToLowerInvariant();
        var existingCerts = await db.Certificates.ToListAsync(ct);

        // Certify trainer on all published PRODUCT courses (evaluated by TrainingManager, BR-14 & BR-34 respected!)
        string[] trainerCertCodes =
        [
            "R01", "R02", "R04", "R05", "R06", "R07", "R08", "R10",
            "PL01", "PL02", "PL03", "PL04", "PL05", "PL06", "PL07", "PL08", "PL09", "PL10", "PL11", "PL12"
        ];
        foreach (var code in trainerCertCodes)
        {
            if (!courses.TryGetValue(code, out var course)) continue;
            if (existingCerts.Any(c => c.UserId == trainerId && c.CourseId == course.Id && c.IsValid)) continue;

            var cert = await CertifyUserOnCourseAsync(db, course, trainerId, trainingMgrId, trainingMgrId, null, rules,
                pastTime.AddDays(-2), sha, existingCerts, ct);
            if (cert is not null) existingCerts.Add(cert);
        }

        // Open a practical training class at B01 for R01 if no classes exist yet
        var b01 = branches["B01"];
        long? r01ClassId = null;

        if (courses.TryGetValue("R01", out var r01Course) && !await db.TrainingClasses.AnyAsync(ct))
        {
            var cls = TrainingClass.Create(r01Course, b01.Id, "Lớp Chuẩn hóa Trà Sữa Oolong - Q1",
                DateOnly.FromDateTime(now.AddDays(-18).UtcDateTime),
                DateOnly.FromDateTime(now.AddDays(-16).UtcDateTime), trainerId);
            cls.AddSession(new SessionSpec(1, DateOnly.FromDateTime(now.AddDays(-18).UtcDateTime),
                new TimeOnly(9, 0), 90, "Phòng Đào tạo Nguyễn Huệ", trainerId,
                [.. r01Course.OrderedModules().Select(m => m.Id)]), r01Course, existingCerts);
            cls.Open();
            db.TrainingClasses.Add(cls);
            await db.SaveChangesAsync(ct);
            r01ClassId = cls.Id;
        }

        // Certify trainee1, trainee2 at B01 and trainee3, trainee4 at B02 across core + Phê La menu items
        string[] coreCertifiedCodes =
        [
            "INDUCTION", "EQUIPMENT", "EQUIP-PHELA",
            "R01", "R04", "R05", "R07", "R08", "R10",
            "PL01", "PL02", "PL03", "PL04", "PL05", "PL07", "PL08", "PL12"
        ];
        foreach (var code in coreCertifiedCodes)
        {
            if (!courses.TryGetValue(code, out var c)) continue;
            foreach (var tid in new[] { trainee1, trainee2, trainee3, trainee4 })
            {
                if (existingCerts.Any(x => x.UserId == tid && x.CourseId == c.Id && x.IsValid)) continue;
                var hasEn = await db.Enrollments.AnyAsync(e => e.UserId == tid && e.CourseId == c.Id, ct);
                if (hasEn) continue;

                var cert = await CertifyUserOnCourseAsync(db, c, tid, trainerId, trainingMgrId,
                    code == "R01" && (tid == trainee1 || tid == trainee2) ? r01ClassId : null,
                    rules, pastTime, sha, existingCerts, ct);
                if (cert is not null) existingCerts.Add(cert);
            }
        }

        if (r01ClassId is { } cid)
        {
            var cls = await db.TrainingClasses.Include(c => c.Sessions).SingleAsync(c => c.Id == cid, ct);
            var classEnrollments = await db.Enrollments.Where(e => e.TrainingClassId == cls.Id).ToListAsync(ct);
            var session = cls.OrderedSessions().First();
            foreach (var en in classEnrollments)
            {
                db.Attendances.Add(new Attendance(session.Id, en.Id, AttendanceStatus.Present, "Đạt chuyên cần 100%",
                    trainerId, pastTime));
            }
            cls.Close();
            await db.SaveChangesAsync(ct);
        }

        // Give trainee1 active learning enrollments for R02 & PL06 LangBiang (ELIGIBLE - ready for Quiz!)
        // and R06 & PL09 Matcha Phan Xi Păng (IN_PROGRESS)
        foreach (var eligCode in new[] { "R02", "PL06" })
        {
            if (!courses.TryGetValue(eligCode, out var eligCourse)) continue;
            if (!await db.Enrollments.AnyAsync(e => e.UserId == trainee1 && e.CourseId == eligCourse.Id, ct))
            {
                var en = Enrollment.Assign(eligCourse, trainee1, null, rules, now.AddDays(-3));
                foreach (var mod in eligCourse.OrderedModules())
                {
                    en.CompleteModule(mod.Id, now.AddDays(-2));
                }
                en.EvaluateEligibility(AttendanceSummary.NoSessions, rules);
                db.Enrollments.Add(en);
            }
        }

        if (courses.TryGetValue("R02", out var r02Course))
        {
            var hasR02T2 = await db.Enrollments.AnyAsync(e => e.UserId == trainee2 && e.CourseId == r02Course.Id, ct);
            if (!hasR02T2)
            {
                var en2T2 = Enrollment.Assign(r02Course, trainee2, null, rules, now.AddDays(-4));
                db.Enrollments.Add(en2T2);
                await db.SaveChangesAsync(ct);

                foreach (var mod in r02Course.OrderedModules())
                {
                    en2T2.CompleteModule(mod.Id, now.AddDays(-3));
                }
                en2T2.EvaluateEligibility(AttendanceSummary.NoSessions, rules);
                var ans = r02Course.Quiz.Questions.ToDictionary(q => q.Id, q => (string?)q.CorrectOption);
                en2T2.AttemptQuiz(r02Course, ans, AttendanceSummary.NoSessions, rules, now.AddDays(-2));
                await db.SaveChangesAsync(ct);

                db.PracticalSchedules.Add(PracticalSchedule.Create(en2T2, trainerId, now.AddDays(2),
                    "Quầy Bar Đào tạo B01 Nguyễn Huệ", "Thi thực hành đánh giá Trà đào cam sả", now));
            }
        }

        foreach (var progCode in new[] { "R06", "PL09", "PL10", "PL11" })
        {
            if (!courses.TryGetValue(progCode, out var progCourse)) continue;
            if (!await db.Enrollments.AnyAsync(e => e.UserId == trainee1 && e.CourseId == progCourse.Id, ct))
            {
                var en = Enrollment.Assign(progCourse, trainee1, null, rules, now.AddDays(-1));
                foreach (var mod in progCourse.OrderedModules().Take(5))
                {
                    en.CompleteModule(mod.Id, now);
                }
                db.Enrollments.Add(en);
            }
        }

        await db.SaveChangesAsync(ct);
    }

    private static async Task<Certificate?> CertifyUserOnCourseAsync(
        BrewForgeDbContext db,
        Course course,
        long traineeId,
        long evaluatorId,
        long reviewerId,
        long? classId,
        TrainingRules rules,
        DateTimeOffset when,
        string sha256,
        List<Certificate> existingCerts,
        CancellationToken ct)
    {
        var enrollment = Enrollment.Assign(course, traineeId, classId, rules, when.AddDays(-3));
        db.Enrollments.Add(enrollment);
        await db.SaveChangesAsync(ct);

        foreach (var mod in course.OrderedModules())
        {
            enrollment.CompleteModule(mod.Id, when.AddDays(-2));
        }
        enrollment.EvaluateEligibility(AttendanceSummary.NoSessions, rules);

        var answers = course.Quiz.Questions.ToDictionary(q => q.Id, q => (string?)q.CorrectOption);
        enrollment.AttemptQuiz(course, answers, AttendanceSummary.NoSessions, rules, when.AddDays(-1));

        var checklistIds = course.PracticalChecklistItemIds();
        var video = enrollment.AddPracticalVideo(course, evaluatorId, uploaderRunsThePractical: true,
            $"practical-course-{course.Id}-user-{traineeId}.mp4", "video/mp4", 2_450_000, sha256,
            $"seed/practical-{course.Id}-{traineeId}.mp4", when);

        var bySteps = course.RecipeVersionId is not null;
        var marks = checklistIds
            .Select(id => bySteps
                ? new ChecklistMark(id, true, "Thao tác chuẩn xác theo quy trình SOP Phê La")
                : new ChecklistMark(null, true, "Đạt yêu cầu quan sát thực hành", id))
            .ToList();

        var evaluation = enrollment.EvaluatePractical(course, evaluatorId, marks, checklistIds, video, when);
        // The Training Manager approves the passed practical before the certificate is issued.
        enrollment.ReviewPractical(evaluation.Id, reviewerId, approve: true, "Đã duyệt cấp chứng chỉ", when);
        var cert = enrollment.TryCertify(course, existingCerts, when);
        if (cert is not null)
        {
            db.Certificates.Add(cert);
        }
        await db.SaveChangesAsync(ct);
        return cert;
    }

    private static async Task SeedLaunchesAndSalesAsync(
        BrewForgeDbContext db,
        Dictionary<string, Branch> branches,
        Dictionary<string, Recipe> recipes,
        Dictionary<long, RecipeVersion> releasedVersions,
        long branchMgrId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var liveSince = DataSeeder.ExistingDrinksLiveSince;
        var existingLaunches = await db.BranchLaunchStatuses.IgnoreQueryFilters()
            .ToListAsync(ct);
        var launchMap = existingLaunches.ToDictionary(l => (l.BranchId, l.RecipeId));

        string[] launchCodes =
        [
            "R01", "R02", "R04", "R05", "R06", "R07", "R08", "R10",
            "PL01", "PL02", "PL03", "PL04", "PL05", "PL07", "PL08", "PL12"
        ];
        foreach (var code in launchCodes)
        {
            if (!recipes.TryGetValue(code, out var recipe) || !releasedVersions.TryGetValue(recipe.Id, out var version))
                continue;

            foreach (var branch in branches.Values)
            {
                if (launchMap.TryGetValue((branch.Id, recipe.Id), out var status))
                {
                    if (branch.BranchCode is "B01" or "B02" && !status.CoverageMet)
                    {
                        status.RecomputeCoverage(2);
                    }
                    continue;
                }

                var launch = BranchLaunchStatus.Plan(branch.Id, recipe.Id, version.Id, minCertifiedStaff: 2);
                launch.RecomputeCoverage(2);
                launch.OpenForSale(version.Id, 2, 2, liveSince);
                db.BranchLaunchStatuses.Add(launch);
                launchMap[(branch.Id, recipe.Id)] = launch;
            }
        }
        await db.SaveChangesAsync(ct);

        var existingSalesKeys = (await db.SalesRecords
                .Select(s => new { s.BranchId, s.RecipeId, s.TradingDate })
                .ToListAsync(ct))
            .Select(x => (x.BranchId, x.RecipeId, x.TradingDate))
            .ToHashSet();

        var rng = new Random(20261117);
        var today = TradingCalendar.DateOf(now);
        var branchMultipliers = new Dictionary<string, double>
        {
            ["B01"] = 1.35,
            ["B02"] = 1.12,
            ["B03"] = 0.88,
        };
        var baseDailyDemand = new Dictionary<string, int>
        {
            ["R01"] = 52, ["R02"] = 58, ["R04"] = 35, ["R05"] = 46,
            ["R06"] = 50, ["R07"] = 72, ["R08"] = 56, ["R10"] = 38,
            ["PL01"] = 85, ["PL02"] = 48, ["PL03"] = 66, ["PL04"] = 74,
            ["PL05"] = 54, ["PL07"] = 62, ["PL08"] = 78, ["PL12"] = 64,
        };

        for (var offset = 44; offset >= 0; offset--)
        {
            var tradingDate = today.AddDays(-offset);
            var isWeekend = tradingDate.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
            var weekendBoost = isWeekend ? 1.24 : 1.0;

            foreach (var branch in branches.Values)
            {
                var mult = branchMultipliers.GetValueOrDefault(branch.BranchCode, 1.0);
                foreach (var code in launchCodes)
                {
                    if (!recipes.TryGetValue(code, out var recipe)) continue;
                    if (!launchMap.TryGetValue((branch.Id, recipe.Id), out var launch) || !launch.IsLive) continue;
                    if (launch.LiveSince is { } launchLiveSince && tradingDate < TradingCalendar.DateOf(launchLiveSince)) continue;
                    if (existingSalesKeys.Contains((branch.Id, recipe.Id, tradingDate))) continue;

                    var baseCups = baseDailyDemand.GetValueOrDefault(code, 40);
                    var expected = baseCups * mult * weekendBoost * (1.0 + 0.002 * (45 - offset));
                    var cups = Math.Max(8, (int)Math.Round(expected * (0.90 + rng.NextDouble() * 0.22)));

                    var record = SalesRecord.Record(launch, [], tradingDate, cups, SalesSource.PosImport,
                        branchMgrId, now.AddDays(-offset));
                    db.SalesRecords.Add(record);
                }
            }
        }

        await db.SaveChangesAsync(ct);
    }

    private static async Task SeedPilotsAndAuditsAsync(
        BrewForgeDbContext db,
        Dictionary<string, Branch> branches,
        Dictionary<string, Recipe> recipes,
        Dictionary<long, RecipeVersion> releasedVersions,
        long rdMgrId,
        long auditorId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!await db.PilotPrograms.AnyAsync(ct)
            && recipes.TryGetValue("R03", out var r03)
            && releasedVersions.TryGetValue(r03.Id, out var r03Ver))
        {
            var criteria = PilotCriteria.Create([
                new PilotCriterion(CriterionType.Absolute, CupsPerDayPerBranch: 30m),
                new PilotCriterion(CriterionType.Retention, MaxDropSecondHalfPct: 15m),
            ]);
            var b01 = branches["B01"];
            var b02 = branches["B02"];
            var pilot = PilotProgram.Create(r03, r03Ver, [], "Thử nghiệm Trà Sữa Hoa Lài v1 (Q1 & Thủ Đức)",
                DateOnly.FromDateTime(now.AddDays(-7).UtcDateTime),
                DateOnly.FromDateTime(now.AddDays(14).UtcDateTime),
                criteria, 2, [b01.Id, b02.Id], rdMgrId);
            db.PilotPrograms.Add(pilot);
            await db.SaveChangesAsync(ct);
        }

        if (!await db.BranchAudits.AnyAsync(ct)
            && recipes.TryGetValue("R01", out var r01)
            && releasedVersions.TryGetValue(r01.Id, out var r01Ver))
        {
            var b01 = branches["B01"];
            var b03 = branches["B03"];

            var passedAudit = BranchAudit.Record(b01.Id, r01Ver.Id, auditorId, now.AddDays(-5),
                "Chi nhánh Nguyễn Huệ tuân thủ tốt khung giờ Re-fill (9h-12h, 13h-15h, 18h-20h), vạch Min-Max ngập qua ốc và sục trà 50-60°C.",
                [
                    new AuditItemInput("Áp suất vòi sục trà sữa (>= 1.4 bar) & đi tay 5-7 vòng", ">= 1.4 bar, 50-60°C", "1.5 bar, 55°C", true, true, "Đạt chuẩn Phê La", null),
                    new AuditItemInput("Mức NVL trong Máy định lượng (Đường / HHSĐ / Bột sữa)", "Cách miệng 2cm, ngập qua ốc", "Đúng vạch chuẩn", true, false, "Chuẩn xác", null),
                    new AuditItemInput("Tem HSD Trân châu <= 5h (40°C) & Thạch khoai nưa <= 72h (2-5°C)", "Đúng hạn BR-11", "Còn hạn 3h30", true, true, "Rõ ràng", null),
                ]);
            db.BranchAudits.Add(passedAudit);

            var failedAudit = BranchAudit.Record(b03.Id, r01Ver.Id, auditorId, now.AddDays(-3),
                "Phát hiện khoang máy Bột sữa để cạn dưới con ốc bên hông và trái cây rửa nước trước khi cho vào túi zip.",
                [
                    new AuditItemInput("Mức MIN trong khoang Máy Bột Sữa", "Ngập vượt qua con ốc bên hông", "Thấp hơn con ốc", false, true, "Làm sai lệch định lượng bơm", null),
                    new AuditItemInput("Bảo quản Cam vàng / Chanh vàng trong túi zip Phê La", "Không rửa nước trước khi cất", "Có đọng nước trong túi zip", false, true, "Nguy cơ mốc hỏng nhanh", null),
                    new AuditItemInput("Tem giờ nấu Trân châu Phong Lan (HSD 5h ở 40°C)", "<= 5 giờ", "Đạt", true, false, "Đúng nhiệt độ 40°C", null),
                ]);
            db.BranchAudits.Add(failedAudit);
            await db.SaveChangesAsync(ct);

            var ca = CorrectiveAction.Raise(failedAudit, now.AddDays(-3), false, [],
                DateOnly.FromDateTime(now.AddDays(4).UtcDateTime));
            db.CorrectiveActions.Add(ca);
            await db.SaveChangesAsync(ct);
        }
    }
}
