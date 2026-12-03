using System.Net;
using System.Net.Http.Json;
using backend_stockpilot.Dtos.Inventory;
using backend_stockpilot.Models;
using Microsoft.EntityFrameworkCore;

namespace StockPilot.IntegrationTests;

[Collection("Integration Tests")]
public partial class InventoryIntegrationTests
{
    private readonly TestSupport _t;

    public InventoryIntegrationTests(CustomWebApplicationFactory factory) => _t = new TestSupport(factory);

    private sealed record Scenario(Store Store, Actor Manager, Actor Clerk, Actor Owner);

    private async Task<Scenario> NewScenarioAsync()
    {
        var store = await _t.CreateStoreAsync();
        var manager = await _t.CreateUserAsync(UserRole.Manager, store.Id);
        var clerk = await _t.CreateUserAsync(UserRole.InventoryClerk, store.Id);
        var owner = await _t.CreateUserAsync(UserRole.Owner, null);
        return new Scenario(store, manager, clerk, owner);
    }

    private static string NewToken() => "INV" + TestSupport.Uid(6);

    private async Task<Product> SeedAsync(
        Store store,
        string name,
        int? stock,
        int reorder = 5,
        bool isActive = true,
        int? reorderOverride = null,
        Category? category = null,
        string? barcode = null,
        decimal cost = 60m)
    {
        var product = await _t.CreateProductAsync(
            name, cost: cost, reorder: reorder, isActive: isActive, category: category, barcode: barcode);
        if (stock is int quantity)
            await _t.SetStockAsync(store.Id, product.Id, quantity, reorderOverride);
        return product;
    }

    private static async Task<InventoryPageDto> ListAsync(HttpClient client, string query = "")
    {
        var response = await client.GetAsync("/api/inventory" + query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await TestSupport.ReadAsync<InventoryPageDto>(response);
    }

    private static async Task<InventorySummaryDto> SummaryAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/inventory/summary");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await TestSupport.ReadAsync<InventorySummaryDto>(response);
    }

    private static async Task<List<StockOptionDto>> OptionsAsync(HttpClient client, string query = "")
    {
        var response = await client.GetAsync("/api/inventory/options" + query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await TestSupport.ReadAsync<List<StockOptionDto>>(response);
    }

    private static StockAdjustmentRequest Adj(
        int productId, string type, int quantity, string? reason = "Test adjustment",
        int? storeId = null, string? notes = null) =>
        new(productId, storeId, type, quantity, reason!, notes);

    private static Task<HttpResponseMessage> PostAdjustAsync(HttpClient client, StockAdjustmentRequest request) =>
        client.PostAsJsonAsync("/api/inventory/adjustments", request, TestSupport.Json);

    private async Task<List<StockMovement>> GetMovementsAsync(int storeId, int productId)
    {
        await using var db = _t.NewDb();
        return await db.StockMovements.AsNoTracking()
            .Where(m => m.StoreId == storeId && m.ProductId == productId)
            .OrderBy(m => m.Id)
            .ToListAsync();
    }

    private async Task<List<AuditLog>> GetAuditLogsAsync(string sku)
    {
        await using var db = _t.NewDb();
        return await db.AuditLogs.AsNoTracking()
            .Where(a => a.Entity == "Inventory" && a.EntityId == sku)
            .OrderBy(a => a.Id)
            .ToListAsync();
    }
}
