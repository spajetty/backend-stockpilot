using System.Net;
using backend_stockpilot.Models;

namespace StockPilot.IntegrationTests;

public partial class InventoryIntegrationTests
{
    [Fact]
    public async Task Access_ManagerOnlySeesStockFromTheirOwnStore()
    {
        var a = await NewScenarioAsync();
        var b = await NewScenarioAsync();
        var token = NewToken();
        var product = await SeedAsync(a.Store, $"{token} Shared", 4);
        await _t.SetStockAsync(b.Store.Id, product.Id, 6);

        using var managerA = _t.ClientFor(a.Manager);
        using var managerB = _t.ClientFor(b.Manager);
        using var ownerAll = _t.ClientFor(a.Owner);
        using var ownerInA = _t.ClientFor(a.Owner, storeContext: a.Store.Id);

        Assert.Equal(4, Assert.Single((await ListAsync(managerA, $"?search={token}")).Items).OnHand);
        Assert.Equal(6, Assert.Single((await ListAsync(managerB, $"?search={token}")).Items).OnHand);
        Assert.Equal(10, Assert.Single((await ListAsync(ownerAll, $"?search={token}")).Items).OnHand);
        Assert.Equal(4, Assert.Single((await ListAsync(ownerInA, $"?search={token}")).Items).OnHand);
    }

    [Fact]
    public async Task Access_PendingAndRejectedProductsAreNotListed()
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        await SeedAsync(s.Store, $"{token} Approved", 5);
        await _t.CreateProductAsync($"{token} Pending", approval: ApprovalStatus.Pending, isActive: false, requestedByStoreId: s.Store.Id);
        await _t.CreateProductAsync($"{token} Rejected", approval: ApprovalStatus.Rejected, isActive: false, requestedByStoreId: s.Store.Id);

        using var client = _t.ClientFor(s.Manager);
        var page = await ListAsync(client, $"?search={token}");

        var row = Assert.Single(page.Items);
        Assert.EndsWith("Approved", row.Name);
    }

    [Fact]
    public async Task Access_ManagerClerkAndOwnerCanReadInventory()
    {
        var s = await NewScenarioAsync();

        foreach (var user in new[] { s.Manager, s.Clerk, s.Owner })
        {
            using var client = _t.ClientFor(user, storeContext: user.Role == UserRole.Owner ? s.Store.Id : null);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/inventory")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/inventory/summary")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/inventory/options")).StatusCode);
        }
    }

    [Fact]
    public async Task Access_CashierCannotUseTheEndpoints()
    {
        var s = await NewScenarioAsync();
        var cashier = await _t.CreateUserAsync(UserRole.Cashier, s.Store.Id);
        var product = await SeedAsync(s.Store, "Cashier test " + TestSupport.Uid(), 5);
        using var client = _t.ClientFor(cashier);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/inventory")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/inventory/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/inventory/options")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAdjustAsync(client, Adj(product.Id, "Receive", 1))).StatusCode);
        Assert.Equal(5, await _t.GetStockAsync(s.Store.Id, product.Id));
    }

    [Fact]
    public async Task Access_UnauthenticatedRequestsAreRejected()
    {
        using var anonymous = _t.Anonymous();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/inventory")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/inventory/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/inventory/options")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAdjustAsync(anonymous, Adj(1, "Receive", 1))).StatusCode);
    }

    [Fact]
    public async Task Access_ManagerWithoutAStoreCannotAdjustOrReadOptions()
    {
        var storeless = await _t.CreateUserAsync(UserRole.Manager, null);
        var s = await NewScenarioAsync();
        var product = await SeedAsync(s.Store, "Storeless test " + TestSupport.Uid(), 5);
        using var client = _t.ClientFor(storeless);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/inventory/options")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAdjustAsync(client, Adj(product.Id, "Receive", 1))).StatusCode);
    }

    [Fact]
    public async Task Options_ShowTheManagersStoreStockAndReorderLevels()
    {
        var s = await NewScenarioAsync();
        var other = await _t.CreateStoreAsync();
        var token = NewToken();
        var stocked = await SeedAsync(s.Store, $"{token} Stocked", 7, reorder: 10, reorderOverride: 3);
        await _t.SetStockAsync(other.Id, stocked.Id, 99);
        var unstocked = await SeedAsync(s.Store, $"{token} Unstocked", null, reorder: 6);
        var inactive = await SeedAsync(s.Store, $"{token} Inactive", 4, isActive: false);
        var pending = await _t.CreateProductAsync($"{token} Pending", approval: ApprovalStatus.Pending, isActive: false, requestedByStoreId: s.Store.Id);

        using var client = _t.ClientFor(s.Manager);
        var options = await OptionsAsync(client);

        var stockedOption = Assert.Single(options, o => o.ProductId == stocked.Id);
        Assert.Equal(7, stockedOption.OnHand);
        Assert.Equal(3, stockedOption.ReorderLevel);

        var unstockedOption = Assert.Single(options, o => o.ProductId == unstocked.Id);
        Assert.Equal(0, unstockedOption.OnHand);
        Assert.Equal(6, unstockedOption.ReorderLevel);

        Assert.DoesNotContain(options, o => o.ProductId == inactive.Id);
        Assert.DoesNotContain(options, o => o.ProductId == pending.Id);
    }

    [Fact]
    public async Task Options_ManagerCannotPickAnotherStore()
    {
        var a = await NewScenarioAsync();
        var b = await NewScenarioAsync();
        var product = await SeedAsync(a.Store, "Scope test " + TestSupport.Uid(), 4);
        await _t.SetStockAsync(b.Store.Id, product.Id, 9);

        using var managerA = _t.ClientFor(a.Manager);
        var options = await OptionsAsync(managerA, $"?storeId={b.Store.Id}");

        Assert.Equal(4, Assert.Single(options, o => o.ProductId == product.Id).OnHand);
    }

    [Fact]
    public async Task Options_OwnerNeedsAStoreAndCanPickOneByQueryOrHeader()
    {
        var a = await NewScenarioAsync();
        var b = await NewScenarioAsync();
        var product = await SeedAsync(a.Store, "Owner options " + TestSupport.Uid(), 4);
        await _t.SetStockAsync(b.Store.Id, product.Id, 9);

        using (var noStore = _t.ClientFor(a.Owner))
        {
            var response = await noStore.GetAsync("/api/inventory/options");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("Pick a store.", await TestSupport.ReadMessageAsync(response));
        }

        using (var byQuery = _t.ClientFor(a.Owner))
            Assert.Equal(9, Assert.Single(await OptionsAsync(byQuery, $"?storeId={b.Store.Id}"), o => o.ProductId == product.Id).OnHand);

        using (var byHeader = _t.ClientFor(a.Owner, storeContext: a.Store.Id))
            Assert.Equal(4, Assert.Single(await OptionsAsync(byHeader), o => o.ProductId == product.Id).OnHand);

        using (var unknown = _t.ClientFor(a.Owner))
        {
            var response = await unknown.GetAsync($"/api/inventory/options?storeId={int.MaxValue}");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("doesn't exist or is inactive", await TestSupport.ReadMessageAsync(response));
        }
    }
}
