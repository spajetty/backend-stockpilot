using System.Net;
using backend_stockpilot.Models;

namespace StockPilot.IntegrationTests;

public partial class ProductsIntegrationTests
{
    [Fact]
    public async Task Listing_ReturnsPaginatedProducts()
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        for (var i = 0; i < 10; i++)
            await _t.CreateProductAsync($"{token} Item {i}");

        using var client = _t.ClientFor(s.Manager);

        var defaults = await ListAsync(client, $"?search={token}");
        Assert.Equal(8, defaults.PageSize);
        Assert.Equal(8, defaults.Items.Count);
        Assert.Equal(10, defaults.TotalCount);
        Assert.Equal(2, defaults.TotalPages);

        var page2 = await ListAsync(client, $"?search={token}&page=2");
        Assert.Equal(2, page2.Items.Count);
        Assert.Empty(defaults.Items.Select(i => i.Id).Intersect(page2.Items.Select(i => i.Id)));

        Assert.Equal(2, (await ListAsync(client, $"?search={token}&page=99")).Page);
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

    private async Task<string> SeedStatusMixAsync(Scenario s)
    {
        var token = NewToken();
        await _t.CreateProductAsync($"{token} Active");
        await _t.CreateProductAsync($"{token} Inactive", isActive: false);
        await _t.CreateProductAsync($"{token} Pending", isActive: false, approval: ApprovalStatus.Pending, requestedByStoreId: s.Store.Id);
        await _t.CreateProductAsync($"{token} Rejected", isActive: false, approval: ApprovalStatus.Rejected, requestedByStoreId: s.Store.Id);
        return token;
    }

    [Theory]
    [InlineData("active", 1, "Active")]
    [InlineData("inactive", 1, "Inactive")]
    [InlineData("pending", 1, "Pending")]
    [InlineData("rejected", 1, "Rejected")]
    public async Task Listing_OwnerFiltersByStatus(string filter, int expectedCount, string expectedStatus)
    {
        var s = await NewScenarioAsync();
        var token = await SeedStatusMixAsync(s);
        using var owner = _t.ClientFor(s.Owner);

        var page = await ListAsync(owner, $"?search={token}&status={filter}");

        Assert.Equal(expectedCount, page.TotalCount);
        Assert.All(page.Items, i => Assert.Equal(expectedStatus, i.Status));
    }

    [Fact]
    public async Task Listing_AllStatusesShowsOnlyApprovedProductsToTheOwner_ButOwnPendingToManagers()
    {
        var s = await NewScenarioAsync();
        var token = await SeedStatusMixAsync(s);

        using var owner = _t.ClientFor(s.Owner);
        using var manager = _t.ClientFor(s.Manager);

        var ownerAll = await ListAsync(owner, $"?search={token}");
        Assert.Equal(new[] { "Active", "Inactive" }, ownerAll.Items.Select(i => i.Status).OrderBy(x => x).ToArray());

        var managerAll = await ListAsync(manager, $"?search={token}&status=all");
        Assert.Equal(4, managerAll.TotalCount);
    }

    [Fact]
    public async Task Listing_RejectsUnknownStatus()
    {
        var s = await NewScenarioAsync();
        using var client = _t.ClientFor(s.Manager);

        var response = await client.GetAsync("/api/products?status=archived");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Unknown status.", await TestSupport.ReadMessageAsync(response));
    }

    [Fact]
    public async Task Listing_FiltersByCategory()
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        var a = await _t.CreateCategoryAsync($"A {token}");
        var b = await _t.CreateCategoryAsync($"B {token}");
        var inA = await _t.CreateProductAsync($"{token} One", category: a);
        await _t.CreateProductAsync($"{token} Two", category: b);

        using var client = _t.ClientFor(s.Manager);
        var page = await ListAsync(client, $"?search={token}&categoryId={a.Id}");

        var row = Assert.Single(page.Items);
        Assert.Equal(inA.Id, row.Id);
        Assert.Equal($"A {token}", row.CategoryName);
    }

    [Fact]
    public async Task Listing_SearchesByNameSkuAndBarcode_CaseInsensitively()
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        var barcode = "48" + string.Concat(Enumerable.Range(0, 11).Select(_ => Random.Shared.Next(10)));
        var byName = await _t.CreateProductAsync($"{token} Findable");
        var byBarcode = await _t.CreateProductAsync("Plain " + TestSupport.Uid(), barcode: barcode);

        using var client = _t.ClientFor(s.Manager);

        async Task AssertOnlyAsync(string term, Product expected)
        {
            var page = await ListAsync(client, "?search=" + Uri.EscapeDataString(term));
            Assert.Equal(expected.Id, Assert.Single(page.Items).Id);
        }

        await AssertOnlyAsync($"{token} findable".ToLowerInvariant(), byName);
        await AssertOnlyAsync(byName.Sku.ToLowerInvariant(), byName);
        await AssertOnlyAsync(barcode, byBarcode);
    }

    [Theory]
    [InlineData("%")]
    [InlineData("_")]
    [InlineData("no-such-product-zzzz")]
    public async Task Listing_SearchTreatsWildcardsLiterally(string term)
    {
        var s = await NewScenarioAsync();
        await _t.CreateProductAsync("Wildcard check " + TestSupport.Uid());
        using var client = _t.ClientFor(s.Manager);

        var page = await ListAsync(client, "?search=" + Uri.EscapeDataString(term));

        Assert.Empty(page.Items);
        Assert.Equal(1, page.TotalPages);
    }

    [Theory]
    [InlineData("name", "asc", "ABC")]
    [InlineData("name", "desc", "CBA")]
    [InlineData("sku", "asc", "ABC")]
    [InlineData("sku", "desc", "CBA")]
    [InlineData("cost", "asc", "ABC")]
    [InlineData("cost", "desc", "CBA")]
    [InlineData("price", "asc", "ACB")]
    [InlineData("price", "desc", "BCA")]
    [InlineData("margin", "asc", "CBA")]
    [InlineData("margin", "desc", "ABC")]
    [InlineData("stock", "asc", "BAC")]
    [InlineData("stock", "desc", "CAB")]
    [InlineData("", "", "ABC")]
    [InlineData("unknown", "asc", "ABC")]
    public async Task Listing_Sorts(string sortBy, string sortDir, string expectedOrder)
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        var a = await _t.CreateProductAsync($"{token} A", price: 100m, cost: 10m, sku: $"{token}-1");
        var b = await _t.CreateProductAsync($"{token} B", price: 150m, cost: 50m, sku: $"{token}-2");
        var c = await _t.CreateProductAsync($"{token} C", price: 120m, cost: 80m, sku: $"{token}-3");
        await _t.SetStockAsync(s.Store.Id, a.Id, 5);
        await _t.SetStockAsync(s.Store.Id, b.Id, 1);
        await _t.SetStockAsync(s.Store.Id, c.Id, 9);
        var byLetter = new Dictionary<char, int> { ['A'] = a.Id, ['B'] = b.Id, ['C'] = c.Id };

        using var client = _t.ClientFor(s.Manager);
        var page = await ListAsync(client, $"?search={token}&sortBy={sortBy}&sortDir={sortDir}");

        Assert.Equal(expectedOrder.Select(ch => byLetter[ch]).ToArray(), page.Items.Select(i => i.Id).ToArray());
    }

    [Fact]
    public async Task Listing_ReturnsPricingStockAndRelatedNames()
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        var category = await _t.CreateCategoryAsync($"Cat {token}");
        var supplier = await _t.CreateSupplierAsync($"Supplier {token}");
        var product = await _t.CreateProductAsync(
            $"{token} Full", price: 200m, cost: 150m, reorder: 10, category: category, supplierId: supplier.Id);
        await _t.SetStockAsync(s.Store.Id, product.Id, 7, reorderOverride: 3);

        using var client = _t.ClientFor(s.Manager);
        var row = Assert.Single((await ListAsync(client, $"?search={token}")).Items);

        Assert.Equal($"Cat {token}", row.CategoryName);
        Assert.Equal($"Supplier {token}", row.SupplierName);
        Assert.Equal(150m, row.CostPrice);
        Assert.Equal(200m, row.SellingPrice);
        Assert.Equal(25.0m, row.Margin);
        Assert.Equal(7, row.Stock);
        Assert.Equal(3, row.ReorderLevel);
        Assert.Equal("Active", row.Status);
        Assert.True(row.AvailableInPos);
        Assert.Null(row.RequestedByStoreName);
    }

    [Fact]
    public async Task Listing_ManagersSeeOnlyTheirOwnStoresStockAndTheOwnerSeesTheSum()
    {
        var a = await NewScenarioAsync();
        var storeB = await _t.CreateStoreAsync();
        var token = NewToken();
        var product = await _t.CreateProductAsync($"{token} Shared", reorder: 10);
        await _t.SetStockAsync(a.Store.Id, product.Id, 4, reorderOverride: 2);
        await _t.SetStockAsync(storeB.Id, product.Id, 6);

        using var manager = _t.ClientFor(a.Manager);
        using var owner = _t.ClientFor(a.Owner);
        using var ownerInA = _t.ClientFor(a.Owner, storeContext: a.Store.Id);

        var managerRow = Assert.Single((await ListAsync(manager, $"?search={token}")).Items);
        Assert.Equal(4, managerRow.Stock);
        Assert.Equal(2, managerRow.ReorderLevel);

        var ownerRow = Assert.Single((await ListAsync(owner, $"?search={token}")).Items);
        Assert.Equal(10, ownerRow.Stock);
        Assert.Equal(10, ownerRow.ReorderLevel);

        var ownerStoreRow = Assert.Single((await ListAsync(ownerInA, $"?search={token}")).Items);
        Assert.Equal(4, ownerStoreRow.Stock);
        Assert.Equal(2, ownerStoreRow.ReorderLevel);
    }

    [Fact]
    public async Task Listing_ManagerSeesTheirOwnPendingProductsButNotAnotherStoresAndTheOwnerSeesAllPending()
    {
        var a = await NewScenarioAsync();
        var b = await NewScenarioAsync();
        var token = NewToken();
        await _t.CreateProductAsync($"{token} Mine", isActive: false, approval: ApprovalStatus.Pending, requestedByStoreId: a.Store.Id);
        await _t.CreateProductAsync($"{token} Theirs", isActive: false, approval: ApprovalStatus.Pending, requestedByStoreId: b.Store.Id);

        using var managerA = _t.ClientFor(a.Manager);
        using var owner = _t.ClientFor(a.Owner);

        var mine = Assert.Single((await ListAsync(managerA, $"?search={token}&status=pending")).Items);
        Assert.EndsWith("Mine", mine.Name);
        Assert.Equal(a.Store.Name, mine.RequestedByStoreName);

        var ownerPending = await ListAsync(owner, $"?search={token}&status=pending");
        Assert.Equal(2, ownerPending.TotalCount);
        Assert.Contains(ownerPending.Items, i => i.RequestedByStoreName == b.Store.Name);
    }
}
