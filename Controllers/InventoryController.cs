using System.Linq.Expressions;
using System.Text.Json;
using backend_stockpilot.Data;
using backend_stockpilot.Dtos.Inventory;
using backend_stockpilot.Dtos.Pos;
using backend_stockpilot.Hubs;
using backend_stockpilot.Models;
using backend_stockpilot.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace backend_stockpilot.Controllers;

[ApiController]
[Route("api/inventory")]
[Authorize(Roles = "Owner,Manager,InventoryClerk")]
public class InventoryController(
    AppDbContext db,
    ICurrentStore currentStore,
    IHubContext<StockHub> hub,
    ILogger<InventoryController> log) : ControllerBase
{
    private const int MaxQuantity = 1_000_000;
    private const int MaxOnHand = 100_000_000;

    private static readonly Expression<Func<Product, bool>> IsApproved =
        p => p.Approval == ApprovalStatus.NotRequired || p.Approval == ApprovalStatus.Approved;

    private static readonly MovementType[] AdjustmentTypes =
    [
        MovementType.Receive, MovementType.Return, MovementType.Damage, MovementType.Missing, MovementType.Correction,
    ];

    private string? Claim(string type) => User.FindFirst(type)?.Value;
    private bool IsOwner => User.IsInRole("Owner");
    private int? OwnStoreId => int.TryParse(Claim("store_id"), out var sid) ? sid : null;
    private string ActorName => Claim("name") ?? "Staff";
    private UserRole ActorRole => Enum.TryParse<UserRole>(Claim("role"), out var r) ? r : UserRole.Manager;

    private sealed record CatalogRow(
        int Id, string Name, string Sku, string? Barcode, string? CategoryName, string? ImageUrl,
        decimal CostPrice, int ReorderLevel, bool IsActive);

    private sealed record StockLine(CatalogRow Product, int OnHand, int Reorder, string Status);

    internal static string StockStatus(int onHand, int reorder) =>
        onHand <= 0 ? "OutOfStock" : onHand <= reorder ? "Low" : "InStock";

    internal static int StatusRank(string status) => status switch
    {
        "OutOfStock" => 0,
        "Low" => 1,
        "InStock" => 2,
        _ => 3,
    };

    // The InventoryLevels query filter decides which stores count: a manager's own, the owner's selected one, or all.
    // With several stores the reorder level is the sum of each store's own level.
    private async Task<List<StockLine>> LoadLines(CancellationToken ct)
    {
        var products = await db.Products.AsNoTracking()
            .Where(IsApproved)
            .Select(p => new CatalogRow(
                p.Id, p.Name, p.Sku, p.Barcode, p.Category != null ? p.Category.Name : null,
                p.ImageUrl, p.CostPrice, p.ReorderLevel, p.IsActive))
            .ToListAsync(ct);

        var levels = (await db.InventoryLevels.AsNoTracking()
                .Select(i => new { i.ProductId, i.QuantityOnHand, i.ReorderLevelOverride })
                .ToListAsync(ct))
            .ToLookup(l => l.ProductId);

        return products.Select(p =>
        {
            var rows = levels[p.Id].ToList();
            var onHand = rows.Sum(l => l.QuantityOnHand);
            var reorder = rows.Count == 0 ? p.ReorderLevel : rows.Sum(l => l.ReorderLevelOverride ?? p.ReorderLevel);
            var status = p.IsActive ? StockStatus(onHand, reorder) : "Inactive";
            return new StockLine(p, onHand, reorder, status);
        }).ToList();
    }

    [HttpGet("summary")]
    public async Task<InventorySummaryDto> Summary(CancellationToken ct)
    {
        var active = (await LoadLines(ct)).Where(l => l.Product.IsActive).ToList();

        return new InventorySummaryDto(
            active.Count,
            active.Sum(l => l.OnHand),
            active.Count(l => l.Status == "Low"),
            active.Count(l => l.Status == "OutOfStock"),
            active.Sum(l => l.OnHand * l.Product.CostPrice));
    }

    [HttpGet]
    public async Task<ActionResult<InventoryPageDto>> List(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        [FromQuery] string? search = null,
        [FromQuery] string? status = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        CancellationToken ct = default)
    {
        pageSize = Math.Clamp(pageSize, 1, 50);
        IEnumerable<StockLine> lines = await LoadLines(ct);

        switch ((status ?? "").ToLowerInvariant())
        {
            case "":
            case "all": break;
            case "instock": lines = lines.Where(l => l.Status == "InStock"); break;
            case "low": lines = lines.Where(l => l.Status == "Low"); break;
            case "out": lines = lines.Where(l => l.Status == "OutOfStock"); break;
            case "inactive": lines = lines.Where(l => l.Status == "Inactive"); break;
            default: return BadRequest(new { message = "Unknown status." });
        }

        var term = search?.Trim();
        if (!string.IsNullOrEmpty(term))
        {
            lines = lines.Where(l =>
                l.Product.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                l.Product.Sku.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                (l.Product.Barcode?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (l.Product.CategoryName?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        Func<StockLine, object> key = (sortBy ?? "onhand").ToLowerInvariant() switch
        {
            "name" => l => l.Product.Name,
            "sku" => l => l.Product.Sku,
            "category" => l => l.Product.CategoryName ?? "",
            "reorder" => l => l.Reorder,
            "status" => l => StatusRank(l.Status),
            _ => l => l.OnHand,
        };
        var desc = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);
        var ordered = desc ? lines.OrderByDescending(key) : lines.OrderBy(key);
        var sorted = ordered.ThenBy(l => l.Product.Name).ThenBy(l => l.Product.Id).ToList();

        var total = sorted.Count;
        var totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize));
        page = Math.Clamp(page, 1, totalPages);
        var pageLines = sorted.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        var ids = pageLines.Select(l => l.Product.Id).ToList();
        var last = (await db.StockMovements.AsNoTracking()
                .Where(m => ids.Contains(m.ProductId)
                    && !db.StockMovements.Any(n => n.ProductId == m.ProductId
                        && (n.CreatedAt > m.CreatedAt || (n.CreatedAt == m.CreatedAt && n.Id > m.Id))))
                .Select(m => new { m.ProductId, m.MovementType, m.QuantityChange, m.CreatedAt })
                .ToListAsync(ct))
            .GroupBy(m => m.ProductId)
            .ToDictionary(g => g.Key, g => g.First());

        var items = pageLines.Select(l => new InventoryItemDto(
            l.Product.Id, l.Product.Name, l.Product.Sku, l.Product.CategoryName, l.Product.ImageUrl,
            l.OnHand, l.Reorder, l.Status,
            last.TryGetValue(l.Product.Id, out var m)
                ? new InventoryLastMovementDto(m.MovementType.ToString(), m.QuantityChange, m.CreatedAt)
                : null)).ToList();

        return new InventoryPageDto(items, page, pageSize, total, totalPages);
    }

    private async Task<(int StoreId, ActionResult? Error)> ResolveStore(int? requested, CancellationToken ct)
    {
        int? storeId;
        if (IsOwner) storeId = requested is > 0 ? requested : (currentStore.StoreId is > 0 ? currentStore.StoreId : null);
        else storeId = OwnStoreId;

        if (storeId is not int sid)
            return (0, IsOwner ? (ActionResult)BadRequest(new { message = "Pick a store." }) : Forbid());
        if (!await db.Stores.AnyAsync(s => s.Id == sid && s.IsActive, ct))
            return (0, BadRequest(new { message = "That store doesn't exist or is inactive." }));

        return (sid, null);
    }

    // Products to choose from in the adjustment form, with the stock of the store being adjusted
    [HttpGet("options")]
    public async Task<ActionResult<List<StockOptionDto>>> Options([FromQuery] int? storeId, CancellationToken ct)
    {
        var (sid, error) = await ResolveStore(storeId, ct);
        if (error is not null) return error;

        var products = await db.Products.AsNoTracking()
            .Where(IsApproved).Where(p => p.IsActive)
            .OrderBy(p => p.Name)
            .Select(p => new { p.Id, p.Name, p.Sku, p.ReorderLevel })
            .ToListAsync(ct);

        var levels = (await db.InventoryLevels.IgnoreQueryFilters().AsNoTracking()
                .Where(i => i.StoreId == sid)
                .Select(i => new { i.ProductId, i.QuantityOnHand, i.ReorderLevelOverride })
                .ToListAsync(ct))
            .ToDictionary(l => l.ProductId);

        return products.Select(p =>
        {
            var has = levels.TryGetValue(p.Id, out var l);
            return new StockOptionDto(p.Id, p.Name, p.Sku, has ? l!.QuantityOnHand : 0,
                has ? l!.ReorderLevelOverride ?? p.ReorderLevel : p.ReorderLevel);
        }).ToList();
    }

    internal static string Label(MovementType type) => type switch
    {
        MovementType.Receive => "Stock received",
        MovementType.Return => "Returned to inventory",
        MovementType.Damage => "Damaged goods",
        MovementType.Missing => "Missing stock",
        _ => "Manual correction",
    };

    [HttpPost("adjustments")]
    public async Task<ActionResult<StockAdjustmentResultDto>> Adjust([FromBody] StockAdjustmentRequest req, CancellationToken ct)
    {
        if (!Enum.TryParse<MovementType>(req.Type, true, out var type) || !AdjustmentTypes.Contains(type))
            return BadRequest(new { message = "Unknown adjustment type." });

        var reason = req.Reason?.Trim() ?? "";
        if (reason.Length == 0) return BadRequest(new { message = "A reason is required." });
        if (reason.Length > 500) return BadRequest(new { message = "Reason is too long (500 characters max)." });

        var notes = string.IsNullOrWhiteSpace(req.Notes) ? null : req.Notes.Trim();
        if (notes is { Length: > 1000 }) return BadRequest(new { message = "Notes are too long (1,000 characters max)." });

        var isCorrection = type == MovementType.Correction;
        if (req.Quantity < (isCorrection ? 0 : 1) || req.Quantity > MaxQuantity)
            return BadRequest(new
            {
                message = isCorrection
                ? "Counted quantity must be between 0 and 1,000,000."
                : "Quantity must be between 1 and 1,000,000."
            });

        var (storeId, error) = await ResolveStore(req.StoreId, ct);
        if (error is not null) return error;

        var product = await db.Products.AsNoTracking()
            .Where(p => p.Id == req.ProductId)
            .Select(p => new { p.Id, p.Sku, p.Name, p.CostPrice, p.Approval })
            .FirstOrDefaultAsync(ct);
        if (product is null) return NotFound();
        if (product.Approval is ApprovalStatus.Pending or ApprovalStatus.Rejected)
            return BadRequest(new { message = "This product isn't approved yet." });

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({storeId}, {product.Id})", ct);

        var level = await db.InventoryLevels.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(i => i.StoreId == storeId && i.ProductId == product.Id, ct);
        var before = level?.QuantityOnHand ?? 0;

        var after = type switch
        {
            MovementType.Receive or MovementType.Return => before + req.Quantity,
            MovementType.Damage or MovementType.Missing => before - req.Quantity,
            _ => req.Quantity,
        };

        if (after < 0) return BadRequest(new { message = $"Only {before} on hand, so you can't remove {req.Quantity}." });
        if (after > MaxOnHand) return BadRequest(new { message = "That would put stock above the allowed limit." });
        if (after == before)
            return BadRequest(new { message = "The counted quantity matches the current stock, so there's nothing to change." });

        var change = after - before;
        var now = DateTime.UtcNow;
        var userId = currentStore.UserId;

        if (level is null)
        {
            db.InventoryLevels.Add(new InventoryLevel
            {
                StoreId = storeId,
                ProductId = product.Id,
                QuantityOnHand = after,
                UpdatedAt = now,
            });
        }
        else
        {
            // Compare-and-set, so a sale that lands mid-adjustment isn't overwritten
            var updated = await db.InventoryLevels.IgnoreQueryFilters()
                .Where(i => i.StoreId == storeId && i.ProductId == product.Id && i.QuantityOnHand == before)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(i => i.QuantityOnHand, after)
                    .SetProperty(i => i.UpdatedAt, now), ct);
            if (updated == 0)
                return Conflict(new { message = "Stock changed while you were adjusting. Reopen the form and try again." });
        }

        db.StockMovements.Add(new StockMovement
        {
            StoreId = storeId,
            ProductId = product.Id,
            MovementType = type,
            QuantityChange = change,
            QuantityBefore = before,
            QuantityAfter = after,
            UnitCost = product.CostPrice,
            Reason = reason,
            Notes = notes,
            Approval = ApprovalStatus.NotRequired,
            CreatedById = userId,
            CreatedAt = now,
        });

        var summary = $"{product.Sku}: {Label(type)} {(change > 0 ? "+" : "")}{change} ({before} → {after}). Reason: {reason}";
        db.AuditLogs.Add(new AuditLog
        {
            StoreId = storeId,
            ActorId = userId,
            ActorName = ActorName,
            ActorRole = ActorRole,
            Action = "Stock adjusted",
            Entity = "Inventory",
            EntityId = product.Sku,
            Summary = summary.Length <= 500 ? summary : summary[..499] + "…",
            Outcome = AuditOutcome.Success,
            BeforeValue = JsonSerializer.Serialize(new { onHand = before }),
            AfterValue = JsonSerializer.Serialize(new { onHand = after }),
            CreatedAt = now,
        });

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Conflict(new { message = "Stock changed while you were adjusting. Reopen the form and try again." });
        }

        try
        {
            await hub.Clients.Group(StockHub.Group(storeId))
                .SendAsync("stockChanged", new List<StockChange> { new(product.Id, after) }, ct);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "stockChanged broadcast failed for store {StoreId}", storeId);
        }

        return new StockAdjustmentResultDto(product.Id, storeId, type.ToString(), before, after, change);
    }
}