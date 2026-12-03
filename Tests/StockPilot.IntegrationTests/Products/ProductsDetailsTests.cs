using System.Net;
using backend_stockpilot.Models;

namespace StockPilot.IntegrationTests;

public partial class ProductsIntegrationTests
{
    private static string RandomBarcode() =>
        "48" + string.Concat(Enumerable.Range(0, 11).Select(_ => Random.Shared.Next(10)));

    [Fact]
    public async Task Details_ReturnsFieldsAndInventoryValue()
    {
        var s = await NewScenarioAsync();
        var category = await _t.CreateCategoryAsync("Cat " + TestSupport.Uid());
        var supplier = await _t.CreateSupplierAsync();
        var barcode = RandomBarcode();
        var product = await _t.CreateProductAsync(
            "Detail " + TestSupport.Uid(), price: 200m, cost: 25m, reorder: 10,
            category: category, supplierId: supplier.Id, description: "A product", barcode: barcode);
        await _t.SetStockAsync(s.Store.Id, product.Id, 7);

        using var client = _t.ClientFor(s.Manager);
        var detail = await GetDetailAsync(client, product.Id);

        Assert.Equal(product.Name, detail.Name);
        Assert.Equal(product.Sku, detail.Sku);
        Assert.Equal(barcode, detail.Barcode);
        Assert.Equal(category.Name, detail.CategoryName);
        Assert.Equal(supplier.Name, detail.SupplierName);
        Assert.Equal(25m, detail.CostPrice);
        Assert.Equal(200m, detail.SellingPrice);
        Assert.Equal(87.5m, detail.Margin);
        Assert.Equal(7, detail.Stock);
        Assert.Equal(10, detail.ReorderLevel);
        Assert.Equal("Active", detail.Status);
        Assert.True(detail.AvailableInPos);
        Assert.Equal("A product", detail.Description);
        Assert.Equal(175m, detail.InventoryValue);
        Assert.Null(detail.RejectionReason);
        Assert.Null(detail.RequestedByStoreName);
        Assert.Equal(0, detail.PendingOpeningStock);
    }

    [Fact]
    public async Task Details_ReturnsTheFiveNewestMovementsNewestFirst()
    {
        var s = await NewScenarioAsync();
        var product = await _t.CreateProductAsync("Moves " + TestSupport.Uid());
        var start = DateTime.UtcNow.AddHours(-10);
        for (var i = 1; i <= 6; i++)
            await AddMovementAsync(s.Store.Id, product.Id, MovementType.Receive, i, start.AddHours(i));

        using var client = _t.ClientFor(s.Manager);
        var detail = await GetDetailAsync(client, product.Id);

        Assert.Equal(new[] { 6, 5, 4, 3, 2 }, detail.RecentMovements.Select(m => m.QuantityChange).ToArray());
        Assert.All(detail.RecentMovements, m =>
        {
            Assert.Equal("Receive", m.Type);
            Assert.Equal(s.Store.Code, m.StoreCode);
        });
    }

    [Fact]
    public async Task Details_ReturnsTheFiveNewestSales_AndHidesThemFromInventoryClerks()
    {
        var s = await NewScenarioAsync();
        var product = await _t.CreateProductAsync("Sold " + TestSupport.Uid());
        var start = DateTime.UtcNow.AddHours(-10);
        var sales = new List<Sale>();
        for (var i = 1; i <= 6; i++)
            sales.Add(await AddSaleAsync(s.Store, product, start.AddHours(i)));
        var expected = sales.OrderByDescending(x => x.CreatedAt).Take(5).Select(x => x.SaleNumber).ToArray();

        using var manager = _t.ClientFor(s.Manager);
        using var clerk = _t.ClientFor(s.Clerk);

        var managerDetail = await GetDetailAsync(manager, product.Id);
        Assert.Equal(expected, managerDetail.RecentSales.Select(x => x.SaleNumber).ToArray());
        Assert.All(managerDetail.RecentSales, x => Assert.Equal(112m, x.Total));

        var clerkDetail = await GetDetailAsync(clerk, product.Id);
        Assert.Empty(clerkDetail.RecentSales);
    }

    [Fact]
    public async Task Details_StockByStoreShowsOnlyTheOwnStoreToManagersAndEveryActiveStoreToTheOwner()
    {
        var a = await NewScenarioAsync();
        var storeB = await _t.CreateStoreAsync();
        var inactiveStore = await _t.CreateStoreAsync(isActive: false);
        var product = await _t.CreateProductAsync("Spread " + TestSupport.Uid());
        await _t.SetStockAsync(a.Store.Id, product.Id, 4);
        await _t.SetStockAsync(storeB.Id, product.Id, 6);
        await _t.SetStockAsync(inactiveStore.Id, product.Id, 9);

        using var manager = _t.ClientFor(a.Manager);
        using var owner = _t.ClientFor(a.Owner);

        var managerView = (await GetDetailAsync(manager, product.Id)).StockByStore;
        var only = Assert.Single(managerView);
        Assert.Equal(a.Store.Id, only.StoreId);
        Assert.Equal(4, only.Quantity);

        var ownerView = (await GetDetailAsync(owner, product.Id)).StockByStore;
        Assert.Equal(4, ownerView.Single(x => x.StoreId == a.Store.Id).Quantity);
        Assert.Equal(6, ownerView.Single(x => x.StoreId == storeB.Id).Quantity);
        Assert.DoesNotContain(ownerView, x => x.StoreId == inactiveStore.Id);
    }

    [Fact]
    public async Task Details_ReturnsNotFoundForUnknownProducts()
    {
        var s = await NewScenarioAsync();
        using var client = _t.ClientFor(s.Manager);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/products/{int.MaxValue}")).StatusCode);
    }

    [Fact]
    public async Task Details_HidesAnotherStoresPendingProduct_ButShowsItToTheRequesterAndOwner()
    {
        var a = await NewScenarioAsync();
        var b = await NewScenarioAsync();
        var pending = await _t.CreateProductAsync(
            "Pending " + TestSupport.Uid(), isActive: false, approval: ApprovalStatus.Pending,
            requestedByStoreId: a.Store.Id, pendingOpeningStock: 12);

        using var requester = _t.ClientFor(a.Manager);
        using var otherManager = _t.ClientFor(b.Manager);
        using var owner = _t.ClientFor(a.Owner);

        var seen = await GetDetailAsync(requester, pending.Id);
        Assert.Equal("Pending", seen.Status);
        Assert.Equal(a.Store.Name, seen.RequestedByStoreName);
        Assert.Equal(12, seen.PendingOpeningStock);

        Assert.Equal(HttpStatusCode.NotFound, (await otherManager.GetAsync($"/api/products/{pending.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync($"/api/products/{pending.Id}")).StatusCode);
    }

    [Fact]
    public async Task Details_ShowsTheRejectionReasonOfARejectedProduct()
    {
        var s = await NewScenarioAsync();
        var rejected = await _t.CreateProductAsync(
            "Rejected " + TestSupport.Uid(), isActive: false, approval: ApprovalStatus.Rejected,
            requestedByStoreId: s.Store.Id, rejectionReason: "Photo is unclear");

        using var client = _t.ClientFor(s.Manager);
        var detail = await GetDetailAsync(client, rejected.Id);

        Assert.Equal("Rejected", detail.Status);
        Assert.Equal("Photo is unclear", detail.RejectionReason);
    }
}
