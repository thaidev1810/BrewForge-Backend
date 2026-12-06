using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BrewForge.Application.Abstractions;
using BrewForge.Domain.Common;
using BrewForge.Domain.Inventory;
using BrewForge.Domain.Launch;
using BrewForge.Domain.Recipes;
using Microsoft.EntityFrameworkCore;

namespace BrewForge.Application.Inventory;

public sealed record LotReceiptRequest(long IngredientId, string LotCode, DateOnly ExpiresOn, DateOnly ReceivedOn,
    string Location, decimal Quantity, string Unit, string CommandKey);
public sealed record LotMoveRequest(decimal Quantity, string Reason, string CommandKey);
public sealed record TransferRequest(long DestinationBranchId, decimal Quantity, string Reason, string CommandKey);
public sealed record TransferReceiveRequest(decimal Quantity, string Reason, string CommandKey);
public sealed record LotReconcileRequest(string LotCode, DateOnly ExpiresOn, string Location, decimal Quantity, string Reason, string CommandKey);
public sealed record AssetTransferRequest(long DestinationBranchId, string Reason, string CommandKey);
public sealed record AssetRequest(string EquipmentClass, string AssetCode, string Location);
public sealed record AssetStateRequest(string Status, string Reason);
public sealed record HoldRequest(long? RecipeId, long? IngredientId, bool Active, string Reason);
public sealed record LotView(StockLot Lot, string IngredientName, string Unit, bool Usable);
public sealed record ServingVariantView(string Code, string Name, bool CanServe, IReadOnlyList<string> Reasons, IReadOnlyList<string> Warnings);
public sealed record ServingView(long RecipeId, string Name, long RecipeVersionId, bool CanServe,
    IReadOnlyList<string> Reasons, IReadOnlyList<string> Warnings, IReadOnlyList<ServingVariantView> Variants, string SalesBasisNote, DateTimeOffset ObservedSince, DateTimeOffset EvaluatedAt);
public sealed record InventoryDestinationDto(long Id, string BranchCode, string Name);
public sealed record InventoryIngredientDto(long Id, string Name, string Unit);
public sealed record InventoryView(long BranchId, DateOnly BusinessDate, IReadOnlyList<LotView> Lots,
    IReadOnlyList<BranchAsset> Assets, IReadOnlyList<StockEntry> Entries, IReadOnlyList<StockTransfer> Transfers,
    IReadOnlyList<ServingView> Serving, DateTimeOffset? StockUpdatedAt, DateTimeOffset? SalesRecordedAt,
    IReadOnlyList<InventoryIngredientDto> Ingredients, IReadOnlyList<string> EquipmentClasses, IReadOnlyList<InventoryDestinationDto> Destinations);

public sealed class BranchInventoryService(IBrewForgeDbContext db, ICurrentUser user, TimeProvider clock)
{
    private const string ServingAuditEntity = "ServingAvailability";
    private static readonly JsonSerializerOptions ObservationFormat = new(JsonSerializerDefaults.Web);
    private sealed record ServingObservation(long RecipeVersionId, bool CanServe, DateTimeOffset ObservedSince, IReadOnlyList<string> Reasons);
    private DateTimeOffset Now => clock.GetUtcNow();
    private DateOnly Today => TradingCalendar.DateOf(Now);
    private long Own => user.RestrictedToBranchId is { } branch && branch > 0 ? branch
        : throw DomainException.Forbidden(message: "Chỉ quản lý chi nhánh thao tác kho tại chi nhánh mình.");
    private static void Require(bool valid, string field, string message)
    {
        if (!valid) throw DomainException.Validation(message, new ErrorDetail(field, message));
    }
    private static decimal Rounded(decimal quantity) => Math.Round(quantity, 3, MidpointRounding.AwayFromZero);
    private Task Lock(long branch, CancellationToken ct) => db.AdvisoryLockAsync($"branch-stock:{branch}", ct);
    private void Entry(StockLot lot, decimal quantity, string reason, string reference, long? reverses = null) =>
        db.StockEntries.Add(new StockEntry { BranchId = lot.BranchId, IngredientId = lot.IngredientId,
            LotId = lot.Id, Quantity = quantity, Reason = reason, Reference = reference, ReversesId = reverses,
            RecordedBy = user.RequireUserId(), CreatedAt = Now, BusinessDate = Today });

    private Task<long> Command(string key, object payload, Func<Task<long>> action, CancellationToken ct) =>
        db.InTransactionAsync(async () =>
        {
            var branch = Own;
            Require(!string.IsNullOrWhiteSpace(key) && key.Length <= 200, "commandKey", "Cần mã thao tác hợp lệ.");
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload))));
            await Lock(branch, ct);
            var prior = await db.StockCommands.SingleOrDefaultAsync(x => x.BranchId == branch && x.CommandKey == key, ct);
            if (prior is not null)
            {
                if (prior.PayloadHash != hash) throw DomainException.RuleViolation("STOCK_KEY_REUSED", "Mã thao tác đã dùng với nội dung khác.");
                return prior.ResultId;
            }
            var id = await action();
            db.StockCommands.Add(new StockCommand { BranchId = branch, CommandKey = key, PayloadHash = hash, ResultId = id });
            await db.SaveChangesAsync(ct);
            return id;
        }, ct);

    public Task<long> ReceiveAsync(LotReceiptRequest r, CancellationToken ct) => Command(r.CommandKey, r, async () =>
    {
        Require(r.Location is "STORE" or "COUNTER", "location", "Chọn kho hoặc quầy.");
        Require(r.ReceivedOn <= Today && r.ExpiresOn >= r.ReceivedOn, "expiresOn", "Ngày nhận/hạn dùng không hợp lệ.");
        Require(!string.IsNullOrWhiteSpace(r.LotCode) && r.LotCode.Length <= 80, "lotCode", "Cần mã lô tối đa 80 ký tự.");
        await db.AdvisoryLockAsync($"ingredient-unit:{r.IngredientId}", ct);
        var ingredient = await db.Ingredients.SingleOrDefaultAsync(x => x.Id == r.IngredientId, ct)
            ?? throw DomainException.NotFound("Ingredient", r.IngredientId);
        Require(r.Quantity > 0 && UnitConverter.TryConvert(r.Quantity, r.Unit, ingredient.Unit.Code(), out _), "quantity", "Số lượng/đơn vị không hợp lệ.");
        UnitConverter.TryConvert(r.Quantity, r.Unit, ingredient.Unit.Code(), out var quantity);
        quantity = Rounded(quantity);
        Require(quantity > 0, "quantity", "Số lượng sau quy đổi phải lớn hơn 0.");
        var lot = new StockLot { BranchId = Own, IngredientId = ingredient.Id, LotCode = r.LotCode.Trim(),
            ExpiresOn = r.ExpiresOn, ReceivedOn = r.ReceivedOn, Location = r.Location, Quantity = quantity,
            CreatedBy = user.RequireUserId(), UpdatedAt = Now };
        db.StockLots.Add(lot);
        var receipt = new BrewForge.Domain.Inventory.StockReceipt(Own, ingredient.Id, quantity, r.ReceivedOn, user.RequireUserId(), Now);
        db.StockReceipts.Add(receipt);
        await db.SaveChangesAsync(ct);
        Entry(lot, quantity, "RECEIPT", $"receipt:{receipt.Id}; command:{r.CommandKey}");
        await db.SaveChangesAsync(ct);
        return lot.Id;
    }, ct);

    public Task<long> MoveAsync(long id, LotMoveRequest r, string operation, CancellationToken ct) => Command(r.CommandKey,
        new { id, r, operation }, async () =>
    {
        var lot = await Lot(id, ct);
        Require(r.Quantity > 0 && Rounded(r.Quantity) == r.Quantity && r.Quantity <= lot.Quantity, "quantity", "Số lượng vượt tồn hoặc quá 3 số thập phân.");
        Require(!string.IsNullOrWhiteSpace(r.Reason) && r.Reason.Length <= 500, "reason", "Cần lý do tối đa 500 ký tự.");
        if (operation == "REPLENISH")
        {
            Require(lot.Location == "STORE" && lot.ExpiresOn >= Today, "lotId", "Chỉ tiếp quầy từ lô còn hạn trong kho.");
            lot.Quantity -= r.Quantity; lot.UpdatedAt = Now;
            Entry(lot, -r.Quantity, "REPLENISH_OUT", r.CommandKey);
            var counter = new StockLot { BranchId = Own, IngredientId = lot.IngredientId, LotCode = lot.LotCode,
                ExpiresOn = lot.ExpiresOn, ReceivedOn = lot.ReceivedOn, Location = "COUNTER", Quantity = r.Quantity,
                CreatedBy = user.RequireUserId(), UpdatedAt = Now };
            db.StockLots.Add(counter); await db.SaveChangesAsync(ct);
            Entry(counter, r.Quantity, "REPLENISH_IN", $"lot:{id}; {r.Reason}");
        }
        else
        {
            Require(operation == "WASTE" && lot.Location is "STORE" or "COUNTER" or "REVIEW", "lotId", "Không thể hủy lô này.");
            lot.Quantity -= r.Quantity; lot.UpdatedAt = Now;
            Entry(lot, -r.Quantity, lot.ExpiresOn < Today ? "EXPIRED_DISPOSAL" : "WASTE", r.Reason);
        }
        await db.SaveChangesAsync(ct); return lot.Id;
    }, ct);

    public Task<long> ReconcileAsync(long id, LotReconcileRequest r, CancellationToken ct) => Command(r.CommandKey, new { id, r }, async () =>
    {
        var old = await Lot(id, ct);
        Require(old.Location == "REVIEW", "lotId", "Chỉ kiểm nhận tồn cũ chưa rõ lô/hạn.");
        Require(r.Quantity >= 0 && r.Quantity == Rounded(r.Quantity) && r.Location is "STORE" or "COUNTER" && r.ExpiresOn >= Today
            && !string.IsNullOrWhiteSpace(r.LotCode) && !string.IsNullOrWhiteSpace(r.Reason), "quantity", "Cần số đếm, lô và hạn đã xác nhận thực tế.");
        var previous = old.Quantity; old.Quantity = 0; old.UpdatedAt = Now;
        Entry(old, -previous, "LEGACY_REVIEW_CLOSED", r.Reason);
        var lot = new StockLot { BranchId = Own, IngredientId = old.IngredientId, LotCode = r.LotCode, ExpiresOn = r.ExpiresOn,
            ReceivedOn = Today, Location = r.Location, Quantity = r.Quantity, CreatedBy = user.RequireUserId(), UpdatedAt = Now };
        db.StockLots.Add(lot); await db.SaveChangesAsync(ct);
        Entry(lot, r.Quantity, "LEGACY_PHYSICAL_CONFIRMATION", $"review-lot:{id}; {r.Reason}");
        var other = await db.StockLots.Where(x => x.BranchId == Own && x.IngredientId == old.IngredientId && x.Id != lot.Id && x.Location != "REVIEW").SumAsync(x => x.Quantity, ct);
        var count = new BrewForge.Domain.Inventory.StockCount(Own, lot.IngredientId, other + r.Quantity, Today, user.RequireUserId(), Now);
        db.StockCounts.Add(count); db.Audit("StockLot", () => lot.Id, "CONFIRM_LEGACY", new { originalLotId = id, previous, r });
        await db.SaveChangesAsync(ct); return lot.Id;
    }, ct);
    public Task<long> TransferAssetAsync(long id, AssetTransferRequest r, CancellationToken ct) => Command(r.CommandKey, new { id, r, operation = "ASSET_TRANSFER" }, async () =>
    {
        Require(r.DestinationBranchId != Own && await db.Branches.IgnoreQueryFilters().AnyAsync(x => x.Id == r.DestinationBranchId, ct), "destinationBranchId", "Chọn chi nhánh nhận khác hợp lệ.");
        Require(!string.IsNullOrWhiteSpace(r.Reason), "reason", "Cần lý do điều chuyển.");
        var asset = await db.BranchAssets.SingleOrDefaultAsync(x => x.Id == id && x.BranchId == Own, ct) ?? throw DomainException.NotFound("Asset", id);
        db.Audit("BranchAsset", () => id, "TRANSFER", new { sourceBranchId = Own, r.DestinationBranchId, r.Reason, previousStatus = asset.Status });
        asset.BranchId = r.DestinationBranchId; asset.Status = "MAINTENANCE";
        asset.Reason = "Điều chuyển, chờ chi nhánh nhận kiểm tra và xác nhận sử dụng lại. " + r.Reason;
        asset.ConfirmedBy = user.RequireUserId(); asset.UpdatedAt = Now;
        await db.SaveChangesAsync(ct); return id;
    }, ct);
    public Task<long> CountLotAsync(long id, LotMoveRequest r, CancellationToken ct) => Command(r.CommandKey, new { id, r, operation = "COUNT" }, async () =>
    {
        var lot = await Lot(id, ct);
        Require(r.Quantity >= 0 && r.Quantity == Rounded(r.Quantity) && !string.IsNullOrWhiteSpace(r.Reason), "quantity", "Cần số thực đếm không âm và lý do xác nhận.");
        var delta = r.Quantity - lot.Quantity; lot.Quantity = r.Quantity; lot.UpdatedAt = Now;
        var other = await db.StockLots.Where(x => x.BranchId == Own && x.IngredientId == lot.IngredientId && x.Id != id && x.Location != "REVIEW").SumAsync(x => x.Quantity, ct);
        var count = new BrewForge.Domain.Inventory.StockCount(Own, lot.IngredientId, other + r.Quantity, Today, user.RequireUserId(), Now);
        db.StockCounts.Add(count); await db.SaveChangesAsync(ct);
        Entry(lot, delta, "COUNT_ADJUSTMENT", $"count:{count.Id}; {r.Reason}");
        db.Audit("StockCount", () => count.Id, "CONFIRM", new { lotId = id, book = r.Quantity - delta, counted = r.Quantity, difference = delta, r.Reason });
        await db.SaveChangesAsync(ct); return count.Id;
    }, ct);
    public Task<long> TransferAsync(long id, TransferRequest r, CancellationToken ct) => Command(r.CommandKey, new { id, r }, async () =>
    {
        Require(r.DestinationBranchId != Own, "destinationBranchId", "Chọn chi nhánh nhận khác.");
        Require(await db.Branches.IgnoreQueryFilters().AnyAsync(x => x.Id == r.DestinationBranchId, ct), "destinationBranchId", "Không tìm thấy chi nhánh nhận.");
        var lot = await Lot(id, ct);
        Require(lot.Location is "STORE" or "COUNTER" && lot.ExpiresOn >= Today, "lotId", "Lô không đủ điều kiện chuyển.");
        Require(r.Quantity > 0 && r.Quantity == Rounded(r.Quantity) && r.Quantity <= lot.Quantity, "quantity", "Số lượng không hợp lệ.");
        Require(!string.IsNullOrWhiteSpace(r.Reason), "reason", "Cần lý do.");
        lot.Quantity -= r.Quantity; lot.UpdatedAt = Now;
        var transfer = new StockTransfer { SourceBranchId = Own, DestinationBranchId = r.DestinationBranchId,
            LotId = id, Quantity = r.Quantity, Status = "IN_TRANSIT", Reason = r.Reason,
            RecordedBy = user.RequireUserId(), CreatedAt = Now };
        db.StockTransfers.Add(transfer); await db.SaveChangesAsync(ct);
        Entry(lot, -r.Quantity, "TRANSFER_OUT", $"transfer:{transfer.Id}");
        await db.SaveChangesAsync(ct); return transfer.Id;
    }, ct);

    public Task<long> ReceiveTransferAsync(long id, TransferReceiveRequest r, CancellationToken ct) => Command(r.CommandKey, new { id, r }, async () =>
    {
        var transfer = await db.StockTransfers.SingleOrDefaultAsync(x => x.Id == id && x.DestinationBranchId == Own, ct)
            ?? throw DomainException.NotFound("Transfer", id);
        Require(transfer.Status == "IN_TRANSIT", "status", "Phiếu đã nhận.");
        Require(r.Quantity >= 0 && r.Quantity <= transfer.Quantity && Rounded(r.Quantity) == r.Quantity, "quantity", "Số thực nhận không hợp lệ.");
        Require(!string.IsNullOrWhiteSpace(r.Reason), "reason", "Cần ghi nhận đối soát.");
        var source = await db.StockLots.IgnoreQueryFilters().SingleAsync(x => x.Id == transfer.LotId, ct);
        var lot = new StockLot { BranchId = Own, IngredientId = source.IngredientId, LotCode = source.LotCode,
            ExpiresOn = source.ExpiresOn, ReceivedOn = Today, Location = "STORE", Quantity = r.Quantity,
            CreatedBy = user.RequireUserId(), UpdatedAt = Now };
        db.StockLots.Add(lot); transfer.Received = r.Quantity; transfer.Status = "RECEIVED";
        transfer.ConfirmedBy = user.RequireUserId(); transfer.Reason += "; " + r.Reason;
        await db.SaveChangesAsync(ct);
        Entry(lot, r.Quantity, "TRANSFER_IN", $"transfer:{id}; thiếu:{transfer.Quantity-r.Quantity}");
        await db.SaveChangesAsync(ct); return transfer.Id;
    }, ct);

    private async Task<StockLot> Lot(long id, CancellationToken ct) =>
        await db.StockLots.SingleOrDefaultAsync(x => x.Id == id && x.BranchId == Own, ct) ?? throw DomainException.NotFound("Lot", id);

    public async Task<BranchAsset> AddAssetAsync(AssetRequest r, CancellationToken ct)
    {
        Require(await db.StandardEquipment.AnyAsync(x => x.EquipmentClass == r.EquipmentClass, ct), "equipmentClass", "Loại thiết bị không hợp lệ.");
        Require(!string.IsNullOrWhiteSpace(r.AssetCode) && r.AssetCode.Length <= 80 && !string.IsNullOrWhiteSpace(r.Location), "assetCode", "Cần mã tài sản và vị trí.");
        var asset = new BranchAsset { BranchId = Own, EquipmentClass = r.EquipmentClass, AssetCode = r.AssetCode.Trim(),
            Location = r.Location, Status = "WORKING", Reason = "Tiếp nhận tài sản", ConfirmedBy = user.RequireUserId(), UpdatedAt = Now };
        db.BranchAssets.Add(asset); db.Audit("BranchAsset", () => asset.Id, "CREATE", r);
        await db.SaveChangesAsync(ct); return asset;
    }
    public Task<BranchAsset> AssetStateAsync(long id, AssetStateRequest r, CancellationToken ct) => db.InTransactionAsync(async () =>
    {
        await Lock(Own, ct);
        var asset = await db.BranchAssets.SingleOrDefaultAsync(x => x.Id == id && x.BranchId == Own, ct) ?? throw DomainException.NotFound("Asset", id);
        Require(r.Status is "WORKING" or "BROKEN" or "MAINTENANCE", "status", "Trạng thái không hợp lệ.");
        Require(!string.IsNullOrWhiteSpace(r.Reason) && r.Reason.Length <= 500, "reason", "Cần lý do xác nhận.");
        db.Audit("BranchAsset", () => asset.Id, "STATUS", new { from = asset.Status, to = r.Status, r.Reason });
        asset.Status = r.Status; asset.Reason = r.Reason; asset.ConfirmedBy = user.RequireUserId(); asset.UpdatedAt = Now;
        await db.SaveChangesAsync(ct); return asset;
    }, ct);
    public Task<ServiceHold> HoldAsync(HoldRequest r, CancellationToken ct) => db.InTransactionAsync(async () =>
    {
        await Lock(Own, ct);
        Require((r.RecipeId is null) != (r.IngredientId is null), "recipeId", "Chọn món hoặc nguyên liệu.");
        Require(!string.IsNullOrWhiteSpace(r.Reason) && r.Reason.Length <= 500, "reason", "Cần lý do.");
        var hold = await db.ServiceHolds.SingleOrDefaultAsync(x => x.BranchId == Own && x.RecipeId == r.RecipeId && x.IngredientId == r.IngredientId, ct);
        if (hold is null) { hold = new ServiceHold { BranchId = Own, RecipeId = r.RecipeId, IngredientId = r.IngredientId }; db.ServiceHolds.Add(hold); }
        hold.Active = r.Active; hold.Reason = r.Reason; hold.ConfirmedBy = user.RequireUserId(); hold.UpdatedAt = Now;
        db.Audit("ServiceHold", () => hold.Id, r.Active ? "STOP" : "CLEAR", r);
        await db.SaveChangesAsync(ct); return hold;
    }, ct);

    public Task<InventoryView> ReadAsync(long? branchId, CancellationToken ct) => db.InTransactionAsync(async () =>
    {
        var branch = user.RestrictedToBranchId ?? branchId ?? user.BranchId ?? throw DomainException.Validation("Cần chọn chi nhánh.");
        await Lock(branch, ct);
        return await ReadCoreAsync(branch, ct);
    }, ct);

    private async Task<InventoryView> ReadCoreAsync(long? branchId, CancellationToken ct)
    {
        var branch = user.RestrictedToBranchId ?? branchId ?? user.BranchId
            ?? throw DomainException.Validation("Cần chọn chi nhánh.");
        var lots = await db.StockLots.AsNoTracking().Where(x => x.BranchId == branch).OrderBy(x => x.ExpiresOn).ThenBy(x => x.Id).ToListAsync(ct);
        var ingredients = await db.Ingredients.AsNoTracking().ToDictionaryAsync(x => x.Id, ct);
        var assets = await db.BranchAssets.AsNoTracking().Where(x => x.BranchId == branch).ToListAsync(ct);
        var holds = await db.ServiceHolds.AsNoTracking().Where(x => x.BranchId == branch && x.Active).ToListAsync(ct);
        var launches = await db.BranchLaunchStatuses.AsNoTracking().Where(x => x.BranchId == branch && x.Status == LaunchStatus.Live).ToListAsync(ct);
        var vids = launches.Select(x => x.RecipeVersionId).ToList();
        var versions = await db.RecipeVersions.AsNoTracking().Include(x => x.Steps).ThenInclude(x => x.Ingredients).Include(x => x.Variants).ThenInclude(x => x.Ingredients).Where(x => vids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        var recipes = await db.Recipes.AsNoTracking().ToDictionaryAsync(x => x.Id, ct);
        var launchIds = launches.Select(l => l.Id).ToList();
        var latestObservations = await db.AuditLogs.AsNoTracking().Where(a => a.EntityType == ServingAuditEntity && a.Action == "STATE" && launchIds.Contains(a.EntityId))
            .GroupBy(a => a.EntityId).Select(g => g.OrderByDescending(a => a.Id).First()).ToListAsync(ct);
        var observations = new Dictionary<long, ServingObservation>();
        foreach (var audit in latestObservations)
        {
            try { if (audit.PayloadJson is not null && JsonSerializer.Deserialize<ServingObservation>(audit.PayloadJson, ObservationFormat) is { Reasons: not null } prior) observations[audit.EntityId] = prior; }
            catch (JsonException) { /* An unreadable observation does not override current inventory facts. */ }
        }
        var evaluatedAt = Now; var changedObservation = false;
        var serving = new List<ServingView>();
        ServingVariantView EvaluatePortion(BranchLaunchStatus launch, RecipeVersion? version, RecipeVariant? variant)
        {
            var reasons = new List<string>(); var warnings = new List<string>();
            // NEW drinks remain subject to their established staff/SOP gate after launch.
            // Coverage is maintained by certificate impacts and staff branch/status changes.
            // BR-36 deliberately keeps EXISTING drinks on sale without that launch gate.
            if (recipes[launch.RecipeId].Origin == RecipeOrigin.New && launch.MinCertifiedStaff > 0 && !launch.CoverageMet)
                reasons.Add($"Chưa đủ nhân sự có chứng chỉ SOP còn hiệu lực ({launch.CertifiedCount}/{launch.MinCertifiedStaff}).");
            reasons.AddRange(holds.Where(h => h.RecipeId == launch.RecipeId).Select(h => "Dừng thủ công: " + h.Reason));
            if (version is null) reasons.Add("Cần xác nhận định mức SOP.");
            else
            {
                foreach (var equipment in version.Steps.Select(step => step.EquipmentClass).Where(x => x != null).Distinct())
                    if (!assets.Any(a => a.EquipmentClass == equipment && a.Status == "WORKING")) reasons.Add($"Không còn thiết bị hoạt động phù hợp: {equipment}.");
                IEnumerable<(long IngredientId, decimal Quantity, string Unit)> portion = variant is null
                    ? version.Steps.SelectMany(step => step.Ingredients).Select(i => (i.IngredientId, i.Quantity, i.Unit))
                    : variant.Apply(version).SelectMany(step => step.Ingredients).Select(i => (i.IngredientId, i.Quantity, i.Unit));
                var groups = portion.GroupBy(i => i.IngredientId).ToList();
                if (groups.Count == 0) reasons.Add("Cần xác nhận định mức nguyên liệu.");
                foreach (var group in groups)
                {
                    var ingredient = ingredients[group.Key]; var unit = ingredient.Unit.Code(); decimal need = 0;
                    foreach (var item in group)
                    {
                        if (!UnitConverter.TryConvert(item.Quantity, item.Unit, unit, out var q)) reasons.Add($"Cần xác nhận định mức {ingredient.Name}.");
                        else need += q;
                    }
                    need = Rounded(need);
                    var bookCounter = lots.Where(l => l.IngredientId == group.Key && l.Location == "COUNTER" && l.ExpiresOn >= Today && l.ReceivedOn <= Today).Sum(l => l.Quantity);
                    var counter = holds.Any(h => h.IngredientId == group.Key) ? 0m : bookCounter;
                    var store = lots.Where(l => l.IngredientId == group.Key && l.Location == "STORE" && l.ExpiresOn >= Today && l.ReceivedOn <= Today).Sum(l => l.Quantity);
                    reasons.AddRange(holds.Where(h => h.IngredientId == group.Key).Select(h => $"{ingredient.Name}: {h.Reason}"));
                    if (need <= 0) reasons.Add($"Cần xác nhận định mức {ingredient.Name}.");
                    else if (counter < need) reasons.Add($"{ingredient.Name} cần {need} {unit}/ly; quầy còn {counter} {unit}." + (store > 0 ? $" Kho còn {store} {unit}, cần tiếp quầy." : ""));
                    else if (counter < need * 5) warnings.Add($"{ingredient.Name} sắp thiếu: quầy còn {counter} {unit}.");
                }
            }
            return new(variant?.VariantCode ?? "BASE", variant?.Name ?? "Khẩu phần chuẩn", reasons.Count == 0, reasons, warnings);
        }
        foreach (var launch in launches)
        {
            versions.TryGetValue(launch.RecipeVersionId ?? 0, out var version);
            var standard = EvaluatePortion(launch, version, null);
            var variants = version?.Variants.Select(v => EvaluatePortion(launch, version, v)).ToList() ?? [];
            var canServe = variants.Count == 0 ? standard.CanServe : variants.Any(v => v.CanServe);
            var reasons = variants.Count == 0 ? standard.Reasons : canServe ? [] : variants.SelectMany(v => v.Reasons).Distinct().ToList();
            var warnings = variants.Count == 0 ? standard.Warnings : variants.SelectMany(v => v.Warnings).Distinct().ToList();
            var versionId = launch.RecipeVersionId ?? 0;
            var prior = observations.GetValueOrDefault(launch.Id);
            var sameState = prior is not null && prior.RecipeVersionId == versionId && prior.CanServe == canServe;
            var observedSince = sameState ? prior!.ObservedSince : evaluatedAt;
            if (!sameState || !prior!.Reasons.SequenceEqual(reasons))
            {
                db.Audit(ServingAuditEntity, () => launch.Id, "STATE", new ServingObservation(versionId, canServe, observedSince, reasons));
                changedObservation = true;
            }
            serving.Add(new(launch.RecipeId, recipes[launch.RecipeId].Name, launch.RecipeVersionId ?? 0, canServe, reasons, warnings, variants,
                variants.Count == 0 ? "Khẩu phần chuẩn SOP." : "Tổng doanh số ngày chưa tách size/biến thể: tiêu hao đang ước tính theo khẩu phần chuẩn SOP; cần đối soát số lượng từng size.", observedSince, evaluatedAt));
        }
        if (changedObservation) await db.SaveChangesAsync(ct);
        var entries = await db.StockEntries.AsNoTracking().Where(x => x.BranchId == branch).OrderByDescending(x => x.Id).Take(200).ToListAsync(ct);
        var transfers = await db.StockTransfers.AsNoTracking().Where(x => x.SourceBranchId == branch || x.DestinationBranchId == branch).OrderByDescending(x => x.Id).Take(100).ToListAsync(ct);
        var salesAt = await db.SalesRecords.Where(x => x.BranchId == branch).MaxAsync(x => (DateTimeOffset?)x.RecordedAt, ct);
        return new(branch, Today, lots.Select(l => new LotView(l, ingredients[l.IngredientId].Name, ingredients[l.IngredientId].Unit.Code(),
            l.ExpiresOn >= Today && l.ReceivedOn <= Today && (l.Location is "STORE" or "COUNTER") && (l.Location != "COUNTER" || !holds.Any(h => h.IngredientId == l.IngredientId)))).ToList(), assets, entries, transfers, serving,
            lots.Select(l => (DateTimeOffset?)l.UpdatedAt).DefaultIfEmpty().Max(), salesAt,
            ingredients.Values.Where(i => i.IsActive).Select(i => new InventoryIngredientDto(i.Id, i.Name, i.Unit.Code())).OrderBy(i => i.Name).ToList(),
            await db.StandardEquipment.OrderBy(e => e.EquipmentClass).Select(e => e.EquipmentClass).ToListAsync(ct),
            await db.Branches.IgnoreQueryFilters().Where(b => b.Id != branch && b.Status == BrewForge.Domain.MasterData.BranchStatus.Active)
                .OrderBy(b => b.BranchCode).Select(b => new InventoryDestinationDto(b.Id, b.BranchCode, b.Name)).ToListAsync(ct));
    }
}
