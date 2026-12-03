using System.Net;
using backend_stockpilot.Dtos.Inventory;
using backend_stockpilot.Models;

namespace StockPilot.IntegrationTests;

public partial class InventoryIntegrationTests
{
    private async Task<(Scenario S, Product Product)> NewStockedProductAsync(int stock = 10)
    {
        var s = await NewScenarioAsync();
        var product = await SeedAsync(s.Store, "Adjust " + TestSupport.Uid(), stock, cost: 25m);
        return (s, product);
    }

    [Theory]
    [InlineData("Receive", 5, 10, 15, 5)]
    [InlineData("Return", 3, 10, 13, 3)]
    [InlineData("Damage", 4, 10, 6, -4)]
    [InlineData("Missing", 10, 10, 0, -10)]
    [InlineData("Correction", 7, 10, 7, -3)]
    [InlineData("Correction", 12, 10, 12, 2)]
    [InlineData("Correction", 0, 10, 0, -10)]
    [InlineData("receive", 1, 10, 11, 1)]
    public async Task Adjust_AppliesEachAdjustmentType(string type, int quantity, int before, int after, int change)
    {
        var (s, product) = await NewStockedProductAsync(before);
        using var client = _t.ClientFor(s.Manager);

        var response = await PostAdjustAsync(client, Adj(product.Id, type, quantity));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await TestSupport.ReadAsync<StockAdjustmentResultDto>(response);
        Assert.Equal(product.Id, result.ProductId);
        Assert.Equal(s.Store.Id, result.StoreId);
        Assert.Equal(before, result.QuantityBefore);
        Assert.Equal(after, result.QuantityAfter);
        Assert.Equal(change, result.QuantityChange);
        Assert.Equal(after, await _t.GetStockAsync(s.Store.Id, product.Id));
    }

    [Fact]
    public async Task Adjust_CreatesTheInventoryRowWhenTheProductHadNone()
    {
        var s = await NewScenarioAsync();
        var product = await SeedAsync(s.Store, "No row " + TestSupport.Uid(), null);
        using var client = _t.ClientFor(s.Manager);

        var response = await PostAdjustAsync(client, Adj(product.Id, "Receive", 8));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(8, await _t.GetStockAsync(s.Store.Id, product.Id));
        var movement = Assert.Single(await GetMovementsAsync(s.Store.Id, product.Id));
        Assert.Equal(0, movement.QuantityBefore);
        Assert.Equal(8, movement.QuantityAfter);
    }

    [Fact]
    public async Task Adjust_RejectsRemovingMoreThanIsOnHand()
    {
        var (s, product) = await NewStockedProductAsync(10);
        using var client = _t.ClientFor(s.Manager);

        var response = await PostAdjustAsync(client, Adj(product.Id, "Damage", 11));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Only 10 on hand, so you can't remove 11.", await TestSupport.ReadMessageAsync(response));
        Assert.Equal(10, await _t.GetStockAsync(s.Store.Id, product.Id));
        Assert.Empty(await GetMovementsAsync(s.Store.Id, product.Id));
        Assert.Empty(await GetAuditLogsAsync(product.Sku));
    }

    [Fact]
    public async Task Adjust_RejectsACorrectionThatMatchesCurrentStock()
    {
        var (s, product) = await NewStockedProductAsync(10);
        using var client = _t.ClientFor(s.Manager);

        var response = await PostAdjustAsync(client, Adj(product.Id, "Correction", 10));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("nothing to change", await TestSupport.ReadMessageAsync(response));
        Assert.Empty(await GetMovementsAsync(s.Store.Id, product.Id));
    }

    [Theory]
    [InlineData("Receive", 0)]
    [InlineData("Receive", -1)]
    [InlineData("Receive", 1_000_001)]
    [InlineData("Damage", 0)]
    [InlineData("Correction", -1)]
    [InlineData("Correction", 1_000_001)]
    public async Task Adjust_RejectsQuantitiesOutsideTheAllowedRange(string type, int quantity)
    {
        var (s, product) = await NewStockedProductAsync(10);
        using var client = _t.ClientFor(s.Manager);

        var response = await PostAdjustAsync(client, Adj(product.Id, type, quantity));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(10, await _t.GetStockAsync(s.Store.Id, product.Id));
    }

    [Fact]
    public async Task Adjust_RejectsPuttingStockAboveTheLimit()
    {
        var s = await NewScenarioAsync();
        var product = await SeedAsync(s.Store, "Huge " + TestSupport.Uid(), 99_500_000);
        using var client = _t.ClientFor(s.Manager);

        var response = await PostAdjustAsync(client, Adj(product.Id, "Receive", 1_000_000));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("above the allowed limit", await TestSupport.ReadMessageAsync(response));
        Assert.Equal(99_500_000, await _t.GetStockAsync(s.Store.Id, product.Id));
    }

    [Theory]
    [InlineData("Opening")]
    [InlineData("Refund")]
    [InlineData("Bogus")]
    [InlineData("")]
    public async Task Adjust_RejectsUnknownOrNonAdjustmentTypes(string type)
    {
        var (s, product) = await NewStockedProductAsync(10);
        using var client = _t.ClientFor(s.Manager);

        var response = await PostAdjustAsync(client, Adj(product.Id, type, 1));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Unknown adjustment type.", await TestSupport.ReadMessageAsync(response));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Adjust_RejectsEmptyReasons(string reason)
    {
        var (s, product) = await NewStockedProductAsync(10);
        using var client = _t.ClientFor(s.Manager);

        var response = await PostAdjustAsync(client, Adj(product.Id, "Receive", 1, reason));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("A reason is required.", await TestSupport.ReadMessageAsync(response));
    }

    [Fact]
    public async Task Adjust_RejectsReasonsOver500Characters_ButAcceptsExactly500()
    {
        var (s, product) = await NewStockedProductAsync(10);
        using var client = _t.ClientFor(s.Manager);

        var tooLong = await PostAdjustAsync(client, Adj(product.Id, "Receive", 1, new string('x', 501)));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Contains("too long", await TestSupport.ReadMessageAsync(tooLong));

        var exact = await PostAdjustAsync(client, Adj(product.Id, "Receive", 1, new string('x', 500)));
        Assert.Equal(HttpStatusCode.OK, exact.StatusCode);

        var log = Assert.Single(await GetAuditLogsAsync(product.Sku));
        Assert.True(log.Summary.Length <= 500);
    }

    [Fact]
    public async Task Adjust_RejectsNotesOver1000Characters_AndStoresTrimmedNotes()
    {
        var (s, product) = await NewStockedProductAsync(10);
        using var client = _t.ClientFor(s.Manager);

        var tooLong = await PostAdjustAsync(client, Adj(product.Id, "Receive", 1, notes: new string('n', 1001)));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);

        var blank = await PostAdjustAsync(client, Adj(product.Id, "Receive", 1, notes: "   "));
        var padded = await PostAdjustAsync(client, Adj(product.Id, "Receive", 1, notes: "  Supplier delivery  "));
        Assert.Equal(HttpStatusCode.OK, blank.StatusCode);
        Assert.Equal(HttpStatusCode.OK, padded.StatusCode);

        var movements = await GetMovementsAsync(s.Store.Id, product.Id);
        Assert.Null(movements[0].Notes);
        Assert.Equal("Supplier delivery", movements[1].Notes);
    }

    [Fact]
    public async Task Adjust_ReturnsNotFoundForUnknownProducts()
    {
        var s = await NewScenarioAsync();
        using var client = _t.ClientFor(s.Manager);

        var response = await PostAdjustAsync(client, Adj(int.MaxValue, "Receive", 1));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData(ApprovalStatus.Pending)]
    [InlineData(ApprovalStatus.Rejected)]
    public async Task Adjust_RejectsProductsThatAreNotApproved(ApprovalStatus approval)
    {
        var s = await NewScenarioAsync();
        var product = await _t.CreateProductAsync(approval: approval, isActive: false, requestedByStoreId: s.Store.Id);
        using var client = _t.ClientFor(s.Manager);

        var response = await PostAdjustAsync(client, Adj(product.Id, "Receive", 1));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("This product isn't approved yet.", await TestSupport.ReadMessageAsync(response));
        Assert.Null(await _t.GetStockAsync(s.Store.Id, product.Id));
    }

    [Fact]
    public async Task Adjust_ManagerAlwaysAdjustsTheirOwnStore_EvenWhenBodyNamesAnother()
    {
        var a = await NewScenarioAsync();
        var b = await NewScenarioAsync();
        var product = await SeedAsync(a.Store, "Scope " + TestSupport.Uid(), 10);
        await _t.SetStockAsync(b.Store.Id, product.Id, 20);
        using var managerA = _t.ClientFor(a.Manager);

        var response = await PostAdjustAsync(managerA, Adj(product.Id, "Receive", 5, storeId: b.Store.Id));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(15, await _t.GetStockAsync(a.Store.Id, product.Id));
        Assert.Equal(20, await _t.GetStockAsync(b.Store.Id, product.Id));
    }

    [Fact]
    public async Task Adjust_InventoryClerkCanAdjustTheirStore()
    {
        var (s, product) = await NewStockedProductAsync(10);
        using var client = _t.ClientFor(s.Clerk);

        var response = await PostAdjustAsync(client, Adj(product.Id, "Receive", 2));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(12, await _t.GetStockAsync(s.Store.Id, product.Id));
    }

    [Fact]
    public async Task Adjust_OwnerPicksTheStoreByBodyOrHeader_AndMustPickOne()
    {
        var a = await NewScenarioAsync();
        var b = await NewScenarioAsync();
        var product = await SeedAsync(a.Store, "Owner " + TestSupport.Uid(), 10);
        await _t.SetStockAsync(b.Store.Id, product.Id, 20);

        using (var byBody = _t.ClientFor(a.Owner))
            Assert.Equal(HttpStatusCode.OK, (await PostAdjustAsync(byBody, Adj(product.Id, "Receive", 1, storeId: b.Store.Id))).StatusCode);
        Assert.Equal(21, await _t.GetStockAsync(b.Store.Id, product.Id));

        using (var byHeader = _t.ClientFor(a.Owner, storeContext: a.Store.Id))
            Assert.Equal(HttpStatusCode.OK, (await PostAdjustAsync(byHeader, Adj(product.Id, "Receive", 1))).StatusCode);
        Assert.Equal(11, await _t.GetStockAsync(a.Store.Id, product.Id));

        using (var neither = _t.ClientFor(a.Owner))
        {
            var response = await PostAdjustAsync(neither, Adj(product.Id, "Receive", 1));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("Pick a store.", await TestSupport.ReadMessageAsync(response));
        }

        using (var unknownStore = _t.ClientFor(a.Owner))
        {
            var response = await PostAdjustAsync(unknownStore, Adj(product.Id, "Receive", 1, storeId: int.MaxValue));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("doesn't exist or is inactive", await TestSupport.ReadMessageAsync(response));
        }
    }
}
