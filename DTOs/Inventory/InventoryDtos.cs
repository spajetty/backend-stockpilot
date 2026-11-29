namespace backend_stockpilot.Dtos.Inventory;

public record InventorySummaryDto(
    int ActiveProducts,
    int UnitsOnHand,
    int LowStock,
    int OutOfStock,
    decimal CostValue);

public record InventoryLastMovementDto(string Type, int QuantityChange, DateTime CreatedAt);

public record InventoryItemDto(
    int ProductId,
    string Name,
    string Sku,
    string? CategoryName,
    string? ImageUrl,
    int OnHand,
    int ReorderLevel,
    string Status,
    InventoryLastMovementDto? LastMovement);

public record InventoryPageDto(
    List<InventoryItemDto> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int TotalPages);

public record StockOptionDto(int ProductId, string Name, string Sku, int OnHand, int ReorderLevel);

public record StockAdjustmentRequest(
    int ProductId,
    int? StoreId,
    string Type,
    int Quantity,
    string Reason,
    string? Notes);

public record StockAdjustmentResultDto(
    int ProductId,
    int StoreId,
    string Type,
    int QuantityBefore,
    int QuantityAfter,
    int QuantityChange);