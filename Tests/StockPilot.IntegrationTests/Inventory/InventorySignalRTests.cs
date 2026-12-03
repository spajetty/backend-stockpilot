using System.Net;
using Moq;

namespace StockPilot.IntegrationTests;

public partial class InventoryIntegrationTests
{
    private static readonly TimeSpan HubWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan NoMessageWait = TimeSpan.FromMilliseconds(1500);

    [Fact]
    public async Task SignalR_BroadcastsStockChangedToTheAdjustedStoreOnly()
    {
        var (s, product) = await NewStockedProductAsync(10);
        var other = await NewScenarioAsync();

        var (connection, message) = await _t.ListenAsync(s.Manager, s.Store.Id);
        await using var _ = connection;
        var (outsiderConnection, outsiderMessage) = await _t.ListenAsync(other.Manager, other.Store.Id);
        await using var __ = outsiderConnection;

        using var client = _t.ClientFor(s.Manager);
        var response = await PostAdjustAsync(client, Adj(product.Id, "Receive", 5));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payload = await TestSupport.WaitForAsync(message, HubWait);
        Assert.NotNull(payload);
        Assert.Equal(1, payload!.Value.GetArrayLength());
        var change = TestSupport.ReadChange(payload.Value, 0);
        Assert.Equal(product.Id, change.ProductId);
        Assert.Equal(15, change.Quantity);

        Assert.Null(await TestSupport.WaitForAsync(outsiderMessage, NoMessageWait));
    }

    [Fact]
    public async Task SignalR_DoesNotBroadcastWhenTheAdjustmentIsRejected()
    {
        var (s, product) = await NewStockedProductAsync(10);

        var (connection, message) = await _t.ListenAsync(s.Manager, s.Store.Id);
        await using var _ = connection;
        using var client = _t.ClientFor(s.Manager);

        var rejected = await PostAdjustAsync(client, Adj(product.Id, "Damage", 99));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Null(await TestSupport.WaitForAsync(message, NoMessageWait));

        var accepted = await PostAdjustAsync(client, Adj(product.Id, "Damage", 1));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var payload = await TestSupport.WaitForAsync(message, HubWait);
        Assert.NotNull(payload);
        Assert.Equal(9, TestSupport.ReadChange(payload!.Value, 0).Quantity);
    }

    [Fact]
    public async Task SignalR_BroadcastFailureDoesNotUndoACommittedAdjustment()
    {
        var (s, product) = await NewStockedProductAsync(10);
        var (host, proxy) = _t.WithBrokenHub();
        await using var _ = host;

        using var client = _t.ClientFor(s.Manager, host: host);
        var response = await PostAdjustAsync(client, Adj(product.Id, "Receive", 5));

        proxy.Verify(
            p => p.SendCoreAsync("stockChanged", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(15, await _t.GetStockAsync(s.Store.Id, product.Id));
        Assert.Single(await GetMovementsAsync(s.Store.Id, product.Id));
        Assert.Single(await GetAuditLogsAsync(product.Sku));
    }
}
