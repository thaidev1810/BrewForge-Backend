namespace BrewForge.Domain.Inventory;

public sealed class StockLot
{
    public long Id { get; set; }
    public long BranchId { get; set; }
    public long IngredientId { get; set; }
    public string LotCode { get; set; } = "";
    public DateOnly? ExpiresOn { get; set; }
    public DateOnly ReceivedOn { get; set; }
    public string Location { get; set; } = "";
    public decimal Quantity { get; set; }
    public long CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class StockEntry
{
    public long Id { get; set; }
    public long BranchId { get; set; }
    public long IngredientId { get; set; }
    public long? LotId { get; set; }
    public long? SalesRecordId { get; set; }
    public decimal Quantity { get; set; }
    public string Reason { get; set; } = "";
    public string Reference { get; set; } = "";
    public long? ReversesId { get; set; }
    public long RecordedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateOnly BusinessDate { get; set; }
}

public sealed class SalesStockBasis
{
    public long Id { get; set; }
    public long SalesRecordId { get; set; }
    public long IngredientId { get; set; }
    public decimal PerCup { get; set; }
    public string Unit { get; set; } = "";
}

public sealed class BranchAsset
{
    public long Id { get; set; }
    public long BranchId { get; set; }
    public string EquipmentClass { get; set; } = "";
    public string AssetCode { get; set; } = "";
    public string Location { get; set; } = "";
    public string Status { get; set; } = "";
    public string Reason { get; set; } = "";
    public long ConfirmedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class ServiceHold
{
    public long Id { get; set; }
    public long BranchId { get; set; }
    public long? RecipeId { get; set; }
    public long? IngredientId { get; set; }
    public bool Active { get; set; }
    public string Reason { get; set; } = "";
    public long ConfirmedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class StockTransfer
{
    public long Id { get; set; }
    public long SourceBranchId { get; set; }
    public long DestinationBranchId { get; set; }
    public long LotId { get; set; }
    public decimal Quantity { get; set; }
    public decimal? Received { get; set; }
    public string Status { get; set; } = "";
    public string Reason { get; set; } = "";
    public long RecordedBy { get; set; }
    public long? ConfirmedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class StockCommand
{
    public long Id { get; set; }
    public long BranchId { get; set; }
    public string CommandKey { get; set; } = "";
    public string PayloadHash { get; set; } = "";
    public long ResultId { get; set; }
}

