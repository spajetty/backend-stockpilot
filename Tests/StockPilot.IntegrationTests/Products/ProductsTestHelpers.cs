using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using backend_stockpilot.Dtos.Products;
using backend_stockpilot.Models;
using Microsoft.EntityFrameworkCore;

namespace StockPilot.IntegrationTests;

[Collection("Integration Tests")]
public partial class ProductsIntegrationTests
{
    private readonly TestSupport _t;

    public ProductsIntegrationTests(CustomWebApplicationFactory factory) => _t = new TestSupport(factory);

    private sealed record Scenario(Store Store, Actor Manager, Actor Clerk, Actor Cashier, Actor Owner);

    private async Task<Scenario> NewScenarioAsync()
    {
        var store = await _t.CreateStoreAsync();
        var manager = await _t.CreateUserAsync(UserRole.Manager, store.Id);
        var clerk = await _t.CreateUserAsync(UserRole.InventoryClerk, store.Id);
        var cashier = await _t.CreateUserAsync(UserRole.Cashier, store.Id);
        var owner = await _t.CreateUserAsync(UserRole.Owner, null);
        return new Scenario(store, manager, clerk, cashier, owner);
    }

    private static string NewToken() => "PRD" + TestSupport.Uid(6);

    private static string RandomLetters(int count) =>
        new(Enumerable.Range(0, count).Select(_ => (char)('A' + Random.Shared.Next(26))).ToArray());

    private Task<Category> NewCategoryWithPrefixAsync() =>
        _t.CreateCategoryAsync("Cat " + TestSupport.Uid(), RandomLetters(3));

    private static async Task<ProductsPageDto> ListAsync(HttpClient client, string query = "")
    {
        var response = await client.GetAsync("/api/products" + query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await TestSupport.ReadAsync<ProductsPageDto>(response);
    }

    private static async Task<ProductDetailDto> GetDetailAsync(HttpClient client, int id)
    {
        var response = await client.GetAsync($"/api/products/{id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await TestSupport.ReadAsync<ProductDetailDto>(response);
    }

    private static ProductCreateRequest NewCreate(Category category, string? name = null) => new(
        name ?? "Product " + TestSupport.Uid(),
        null,
        category.Id,
        null,
        60m,
        100m,
        5,
        null,
        null,
        true,
        0,
        null);

    private static ProductUpdateRequest UpdateFrom(Product p) => new(
        p.Name, p.Barcode, p.CategoryId, p.SupplierId, p.CostPrice, p.SellingPrice,
        p.ReorderLevel, p.ImageUrl, p.Description, p.AvailableInPos, null);

    private static Task<HttpResponseMessage> PostCreateAsync(HttpClient client, ProductCreateRequest request) =>
        client.PostAsJsonAsync("/api/products", request, TestSupport.Json);

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, int id, ProductUpdateRequest request) =>
        client.PutAsJsonAsync($"/api/products/{id}", request, TestSupport.Json);

    private static Task<HttpResponseMessage> PostActionAsync(HttpClient client, int id, string action) =>
        client.PostAsync($"/api/products/{id}/{action}", null);

    private static Task<HttpResponseMessage> RejectAsync(HttpClient client, int id, string? reason) =>
        client.PostAsJsonAsync($"/api/products/{id}/reject", new RejectProductRequest(reason!), TestSupport.Json);

    private async Task<Product> GetProductAsync(int id)
    {
        await using var db = _t.NewDb();
        return await db.Products.AsNoTracking().SingleAsync(p => p.Id == id);
    }

    private async Task<List<AuditLog>> GetAuditLogsAsync(string sku)
    {
        await using var db = _t.NewDb();
        return await db.AuditLogs.AsNoTracking()
            .Where(a => a.Entity == "Product" && a.EntityId == sku)
            .OrderBy(a => a.Id)
            .ToListAsync();
    }

    private async Task<List<StockMovement>> GetMovementsAsync(int productId)
    {
        await using var db = _t.NewDb();
        return await db.StockMovements.AsNoTracking()
            .Where(m => m.ProductId == productId)
            .OrderBy(m => m.Id)
            .ToListAsync();
    }

    private async Task<List<InventoryLevel>> GetLevelsAsync(int productId)
    {
        await using var db = _t.NewDb();
        return await db.InventoryLevels.AsNoTracking()
            .Where(l => l.ProductId == productId)
            .OrderBy(l => l.StoreId)
            .ToListAsync();
    }

    private async Task AddMovementAsync(int storeId, int productId, MovementType type, int change, DateTime at)
    {
        await using var db = _t.NewDb();
        db.StockMovements.Add(new StockMovement
        {
            StoreId = storeId,
            ProductId = productId,
            MovementType = type,
            QuantityChange = change,
            QuantityBefore = 0,
            QuantityAfter = change,
            UnitCost = 1m,
            Reason = $"Seed {change}",
            Approval = ApprovalStatus.NotRequired,
            CreatedAt = at,
        });
        await db.SaveChangesAsync();
    }

    private async Task<Sale> AddSaleAsync(Store store, Product product, DateTime at)
    {
        await using var db = _t.NewDb();
        var sale = new Sale
        {
            StoreId = store.Id,
            SaleNumber = "SP-TEST-" + TestSupport.Uid(),
            CashierName = "Seed Cashier",
            PaymentMethod = PaymentMethod.Cash,
            PaymentStatus = SalePaymentStatus.Paid,
            Status = SaleStatus.Completed,
            Subtotal = 100m,
            Discount = 0m,
            Tax = 12m,
            Total = 112m,
            CreatedAt = at,
        };
        sale.Items.Add(new SaleItem
        {
            ProductId = product.Id,
            ProductName = product.Name,
            Sku = product.Sku,
            Quantity = 1,
            UnitPrice = 100m,
            UnitCost = product.CostPrice,
            LineTotal = 100m,
        });
        db.Sales.Add(sale);
        await db.SaveChangesAsync();
        return sale;
    }

    private static async Task<Dictionary<string, string>> ReadDuplicateFieldsAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("fields").EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
    }
}
