using System.Net;
using System.Text.Json;
using backend_stockpilot.Models;

namespace StockPilot.IntegrationTests;

public partial class InventoryIntegrationTests
{
    [Fact]
    public async Task Audit_CreatesAStockMovementForTheAdjustment()
    {
        var (s, product) = await NewStockedProductAsync(10);
        using var client = _t.ClientFor(s.Manager);

        await PostAdjustAsync(client, Adj(product.Id, "Damage", 4, "Dropped pallet", notes: "Aisle 3"));

        var movement = Assert.Single(await GetMovementsAsync(s.Store.Id, product.Id));
        Assert.Equal(MovementType.Damage, movement.MovementType);
        Assert.Equal(-4, movement.QuantityChange);
        Assert.Equal(10, movement.QuantityBefore);
        Assert.Equal(6, movement.QuantityAfter);
        Assert.Equal(25m, movement.UnitCost);
        Assert.Equal("Dropped pallet", movement.Reason);
        Assert.Equal("Aisle 3", movement.Notes);
        Assert.Equal(ApprovalStatus.NotRequired, movement.Approval);
        Assert.Equal(s.Manager.Id, movement.CreatedById);
    }

    [Fact]
    public async Task Audit_RecordsTheActorWithBeforeAndAfterValues()
    {
        var (s, product) = await NewStockedProductAsync(10);
        using var client = _t.ClientFor(s.Manager);

        await PostAdjustAsync(client, Adj(product.Id, "Receive", 5, "Supplier delivery"));

        var log = Assert.Single(await GetAuditLogsAsync(product.Sku));
        Assert.Equal(s.Store.Id, log.StoreId);
        Assert.Equal(s.Manager.Id, log.ActorId);
        Assert.Equal(s.Manager.Name, log.ActorName);
        Assert.Equal(UserRole.Manager, log.ActorRole);
        Assert.Equal("Stock adjusted", log.Action);
        Assert.Equal("Inventory", log.Entity);
        Assert.Equal(AuditOutcome.Success, log.Outcome);
        Assert.Contains(product.Sku, log.Summary);
        Assert.Contains("Stock received +5 (10 → 15)", log.Summary);
        Assert.Contains("Supplier delivery", log.Summary);

        using var before = JsonDocument.Parse(log.BeforeValue!);
        using var after = JsonDocument.Parse(log.AfterValue!);
        Assert.Equal(10, before.RootElement.GetProperty("onHand").GetInt32());
        Assert.Equal(15, after.RootElement.GetProperty("onHand").GetInt32());
    }

    [Fact]
    public async Task Audit_RecordsTheClerkAndOwnerRoles()
    {
        var (s, product) = await NewStockedProductAsync(10);

        using (var clerk = _t.ClientFor(s.Clerk))
            await PostAdjustAsync(clerk, Adj(product.Id, "Receive", 1));
        using (var owner = _t.ClientFor(s.Owner, storeContext: s.Store.Id))
            await PostAdjustAsync(owner, Adj(product.Id, "Receive", 1));

        var logs = await GetAuditLogsAsync(product.Sku);
        Assert.Equal(new[] { UserRole.InventoryClerk, UserRole.Owner }, logs.Select(l => l.ActorRole).ToArray());
        Assert.Equal(new[] { s.Clerk.Id, s.Owner.Id }, logs.Select(l => l.ActorId!.Value).ToArray());
    }

    [Fact]
    public async Task Audit_IsNotWrittenForRejectedAdjustments()
    {
        var (s, product) = await NewStockedProductAsync(10);
        using var client = _t.ClientFor(s.Manager);

        await PostAdjustAsync(client, Adj(product.Id, "Damage", 99));

        Assert.Empty(await GetAuditLogsAsync(product.Sku));
        Assert.Empty(await GetMovementsAsync(s.Store.Id, product.Id));
    }

    [Fact]
    public async Task Adjust_RollsBackEverythingWhenSavingFails()
    {
        var (s, product) = await NewStockedProductAsync(10);

        await using var failing = _t.WithFailingAudit("Stock adjusted");
        using var client = _t.ClientFor(s.Manager, host: failing);
        var response = await PostAdjustAsync(client, Adj(product.Id, "Receive", 5));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(10, await _t.GetStockAsync(s.Store.Id, product.Id));
        Assert.Empty(await GetMovementsAsync(s.Store.Id, product.Id));
        Assert.Empty(await GetAuditLogsAsync(product.Sku));

        using var healthy = _t.ClientFor(s.Manager);
        var retry = await PostAdjustAsync(healthy, Adj(product.Id, "Receive", 5));
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(15, await _t.GetStockAsync(s.Store.Id, product.Id));
    }

    [Fact]
    public async Task Adjust_ConcurrentRemovalsNeverTakeStockBelowZero()
    {
        var (s, product) = await NewStockedProductAsync(10);

        var statuses = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            using var client = _t.ClientFor(s.Manager);
            return (await PostAdjustAsync(client, Adj(product.Id, "Damage", 3))).StatusCode;
        }));

        Assert.Equal(3, statuses.Count(x => x == HttpStatusCode.OK));
        Assert.Equal(2, statuses.Count(x => x == HttpStatusCode.BadRequest));
        Assert.Equal(1, await _t.GetStockAsync(s.Store.Id, product.Id));

        var movements = await GetMovementsAsync(s.Store.Id, product.Id);
        Assert.Equal(3, movements.Count);
        Assert.Equal(new int?[] { 7, 4, 1 }, movements.Select(m => m.QuantityAfter).ToArray());
    }

    [Fact]
    public async Task Adjust_ConcurrentReceivesOnAProductWithoutAnInventoryRowAreAllCounted()
    {
        var s = await NewScenarioAsync();
        var product = await SeedAsync(s.Store, "Race " + TestSupport.Uid(), null);

        var statuses = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            using var client = _t.ClientFor(s.Manager);
            return (await PostAdjustAsync(client, Adj(product.Id, "Receive", 2))).StatusCode;
        }));

        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.OK, status));
        Assert.Equal(10, await _t.GetStockAsync(s.Store.Id, product.Id));
        Assert.Equal(5, (await GetMovementsAsync(s.Store.Id, product.Id)).Count);
    }
}
