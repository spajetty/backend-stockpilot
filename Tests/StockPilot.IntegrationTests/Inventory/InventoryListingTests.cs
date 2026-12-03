using System.Net;
using backend_stockpilot.Models;

namespace StockPilot.IntegrationTests;

public partial class InventoryIntegrationTests
{
    [Fact]
    public async Task Summary_CountsActiveProductsUnitsLowOutAndCostValue()
    {
        var s = await NewScenarioAsync();
        using var client = _t.ClientFor(s.Manager);
        var before = await SummaryAsync(client);

        var inStock = await _t.CreateProductAsync(cost: 10m, reorder: 5);
        var low = await _t.CreateProductAsync(cost: 10m, reorder: 5);
        var zero = await _t.CreateProductAsync(cost: 10m, reorder: 5);
        await _t.CreateProductAsync(cost: 10m, reorder: 5);
        var inactive = await _t.CreateProductAsync(cost: 10m, isActive: false);
        await _t.CreateProductAsync(approval: ApprovalStatus.Pending, isActive: false, requestedByStoreId: s.Store.Id);
        await _t.SetStockAsync(s.Store.Id, inStock.Id, 20);
        await _t.SetStockAsync(s.Store.Id, low.Id, 3);
        await _t.SetStockAsync(s.Store.Id, zero.Id, 0);
        await _t.SetStockAsync(s.Store.Id, inactive.Id, 7);

        var after = await SummaryAsync(client);

        Assert.Equal(before.ActiveProducts + 4, after.ActiveProducts);
        Assert.Equal(before.UnitsOnHand + 23, after.UnitsOnHand);
        Assert.Equal(before.LowStock + 1, after.LowStock);
        Assert.Equal(before.OutOfStock + 2, after.OutOfStock);
        Assert.Equal(before.CostValue + 230m, after.CostValue);
    }

    [Fact]
    public async Task Listing_ReturnsPaginatedProducts()
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        for (var i = 0; i < 7; i++)
            await SeedAsync(s.Store, $"{token} Item {i}", 10 + i);

        using var client = _t.ClientFor(s.Manager);

        var defaults = await ListAsync(client, $"?search={token}");
        Assert.Equal(10, defaults.PageSize);
        Assert.Equal(7, defaults.Items.Count);

        var page1 = await ListAsync(client, $"?search={token}&page=1&pageSize=5");
        Assert.Equal(5, page1.Items.Count);
        Assert.Equal(7, page1.TotalCount);
        Assert.Equal(2, page1.TotalPages);

        var page2 = await ListAsync(client, $"?search={token}&page=2&pageSize=5");
        Assert.Equal(2, page2.Items.Count);
        Assert.Empty(page1.Items.Select(i => i.ProductId).Intersect(page2.Items.Select(i => i.ProductId)));

        var clamped = await ListAsync(client, $"?search={token}&page=99&pageSize=5");
        Assert.Equal(2, clamped.Page);
    }

    [Fact]
    public async Task Listing_EnforcesPageSizeLimits()
    {
        var s = await NewScenarioAsync();
        using var client = _t.ClientFor(s.Manager);

        Assert.Equal(1, (await ListAsync(client, "?pageSize=0")).PageSize);
        Assert.Equal(1, (await ListAsync(client, "?pageSize=-5")).PageSize);
        Assert.Equal(50, (await ListAsync(client, "?pageSize=1000")).PageSize);
    }

    [Theory]
    [InlineData("instock", 1, "InStock")]
    [InlineData("low", 1, "Low")]
    [InlineData("out", 2, "OutOfStock")]
    [InlineData("inactive", 1, "Inactive")]
    public async Task Listing_FiltersByStatus(string filter, int expectedCount, string expectedStatus)
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        await SeedAsync(s.Store, $"{token} InStock", 20);
        await SeedAsync(s.Store, $"{token} Low", 3);
        await SeedAsync(s.Store, $"{token} Zero", 0);
        await SeedAsync(s.Store, $"{token} NoRow", null);
        await SeedAsync(s.Store, $"{token} Off", 7, isActive: false);

        using var client = _t.ClientFor(s.Manager);

        var filtered = await ListAsync(client, $"?search={token}&status={filter}");
        Assert.Equal(expectedCount, filtered.TotalCount);
        Assert.All(filtered.Items, i => Assert.Equal(expectedStatus, i.Status));

        Assert.Equal(5, (await ListAsync(client, $"?search={token}&status=all")).TotalCount);
    }

    [Fact]
    public async Task Listing_RejectsUnknownStatus()
    {
        var s = await NewScenarioAsync();
        using var client = _t.ClientFor(s.Manager);

        var response = await client.GetAsync("/api/inventory?status=archived");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Unknown status.", await TestSupport.ReadMessageAsync(response));
    }

    [Fact]
    public async Task Listing_SearchesByNameSkuBarcodeAndCategory()
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        var category = await _t.CreateCategoryAsync($"Cat {token}");
        var barcode = "48" + string.Concat(Enumerable.Range(0, 11).Select(_ => Random.Shared.Next(10)));
        var byName = await SeedAsync(s.Store, $"{token} Findable", 5);
        var byBarcode = await SeedAsync(s.Store, "Plain " + TestSupport.Uid(), 5, barcode: barcode);
        var byCategory = await SeedAsync(s.Store, "Plain " + TestSupport.Uid(), 5, category: category);

        using var client = _t.ClientFor(s.Manager);

        async Task AssertOnlyAsync(string term, Product expected)
        {
            var page = await ListAsync(client, "?search=" + Uri.EscapeDataString(term));
            var row = Assert.Single(page.Items);
            Assert.Equal(expected.Id, row.ProductId);
        }

        await AssertOnlyAsync($"{token} Findable".ToLowerInvariant(), byName);
        await AssertOnlyAsync(byName.Sku, byName);
        await AssertOnlyAsync(barcode, byBarcode);
        await AssertOnlyAsync($"Cat {token}", byCategory);

        var none = await ListAsync(client, "?search=" + Uri.EscapeDataString("no-such-thing-" + TestSupport.Uid()));
        Assert.Empty(none.Items);
        Assert.Equal(1, none.TotalPages);
    }

    [Fact]
    public async Task Listing_ShowsTheCategoryName()
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        var category = await _t.CreateCategoryAsync($"Cat {token}");
        await SeedAsync(s.Store, $"{token} Item", 5, category: category);

        using var client = _t.ClientFor(s.Manager);
        var row = Assert.Single((await ListAsync(client, $"?search={token}")).Items);

        Assert.Equal($"Cat {token}", row.CategoryName);
    }

    [Theory]
    [InlineData("name", "asc", "ABC")]
    [InlineData("name", "desc", "CBA")]
    [InlineData("onhand", "asc", "BAC")]
    [InlineData("onhand", "desc", "CAB")]
    [InlineData("reorder", "asc", "CAB")]
    [InlineData("reorder", "desc", "BAC")]
    [InlineData("", "", "BAC")]
    public async Task Listing_SortsByNameOnHandAndReorderLevel(string sortBy, string sortDir, string expectedOrder)
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        var a = await SeedAsync(s.Store, $"{token} A", 5, reorder: 3);
        var b = await SeedAsync(s.Store, $"{token} B", 1, reorder: 8);
        var c = await SeedAsync(s.Store, $"{token} C", 9, reorder: 1);
        var byLetter = new Dictionary<char, int> { ['A'] = a.Id, ['B'] = b.Id, ['C'] = c.Id };

        using var client = _t.ClientFor(s.Manager);
        var page = await ListAsync(client, $"?search={token}&sortBy={sortBy}&sortDir={sortDir}");

        Assert.Equal(expectedOrder.Select(ch => byLetter[ch]).ToArray(), page.Items.Select(i => i.ProductId).ToArray());
    }

    [Fact]
    public async Task Listing_SortsByStatusMostUrgentFirst()
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        await SeedAsync(s.Store, $"{token} InStock", 20);
        await SeedAsync(s.Store, $"{token} Off", 7, isActive: false);
        await SeedAsync(s.Store, $"{token} Zero", 0);
        await SeedAsync(s.Store, $"{token} Low", 3);

        using var client = _t.ClientFor(s.Manager);
        var page = await ListAsync(client, $"?search={token}&sortBy=status&sortDir=asc");

        Assert.Equal(new[] { "OutOfStock", "Low", "InStock", "Inactive" }, page.Items.Select(i => i.Status).ToArray());
    }

    [Fact]
    public async Task Listing_UsesTheStoresReorderOverride()
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        await SeedAsync(s.Store, $"{token} Override", 5, reorder: 10, reorderOverride: 2);
        await SeedAsync(s.Store, $"{token} Default", 5, reorder: 10);

        using var client = _t.ClientFor(s.Manager);
        var page = await ListAsync(client, $"?search={token}");

        var overridden = page.Items.Single(i => i.Name.EndsWith("Override"));
        Assert.Equal(2, overridden.ReorderLevel);
        Assert.Equal("InStock", overridden.Status);

        var normal = page.Items.Single(i => i.Name.EndsWith("Default"));
        Assert.Equal(10, normal.ReorderLevel);
        Assert.Equal("Low", normal.Status);
    }

    [Fact]
    public async Task Listing_OwnerSeesStockSummedAcrossStoresAndSumsReorderLevels()
    {
        var a = await NewScenarioAsync();
        var storeB = await _t.CreateStoreAsync();
        var token = NewToken();
        var product = await SeedAsync(a.Store, $"{token} Shared", 3, reorder: 10, reorderOverride: 2);
        await _t.SetStockAsync(storeB.Id, product.Id, 4);

        using var everywhere = _t.ClientFor(a.Owner);
        var all = Assert.Single((await ListAsync(everywhere, $"?search={token}")).Items);
        Assert.Equal(7, all.OnHand);
        Assert.Equal(12, all.ReorderLevel);
        Assert.Equal("Low", all.Status);

        using var inStoreA = _t.ClientFor(a.Owner, storeContext: a.Store.Id);
        var single = Assert.Single((await ListAsync(inStoreA, $"?search={token}")).Items);
        Assert.Equal(3, single.OnHand);
        Assert.Equal(2, single.ReorderLevel);
        Assert.Equal("InStock", single.Status);
    }

    [Fact]
    public async Task Listing_ShowsTheLastMovement()
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        var product = await SeedAsync(s.Store, $"{token} Moved", 10);
        using var client = _t.ClientFor(s.Manager);

        var adjust = await PostAdjustAsync(client, Adj(product.Id, "Receive", 5));
        Assert.Equal(HttpStatusCode.OK, adjust.StatusCode);

        var row = Assert.Single((await ListAsync(client, $"?search={token}")).Items);
        Assert.NotNull(row.LastMovement);
        Assert.Equal("Receive", row.LastMovement!.Type);
        Assert.Equal(5, row.LastMovement.QuantityChange);
        Assert.Equal(15, row.OnHand);
    }
}
