using System.Net;
using backend_stockpilot.Dtos.Products;
using backend_stockpilot.Models;

namespace StockPilot.IntegrationTests;

public partial class ProductsIntegrationTests
{
    [Fact]
    public async Task Status_DeactivateAndReactivateToggleTheProductAndAuditIt()
    {
        var s = await NewScenarioAsync();
        var product = await _t.CreateProductAsync("Toggle " + TestSupport.Uid());
        using var client = _t.ClientFor(s.Manager);

        var off = await PostActionAsync(client, product.Id, "deactivate");
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        Assert.Equal("Inactive", (await TestSupport.ReadAsync<ProductDetailDto>(off)).Status);
        var deactivated = await GetProductAsync(product.Id);
        Assert.False(deactivated.IsActive);
        Assert.NotNull(deactivated.ArchivedAt);

        var on = await PostActionAsync(client, product.Id, "reactivate");
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        Assert.Equal("Active", (await TestSupport.ReadAsync<ProductDetailDto>(on)).Status);
        var reactivated = await GetProductAsync(product.Id);
        Assert.True(reactivated.IsActive);
        Assert.Null(reactivated.ArchivedAt);

        var logs = await GetAuditLogsAsync(product.Sku);
        Assert.Equal(new[] { "Product deactivated", "Product reactivated" }, logs.Select(l => l.Action).ToArray());
        Assert.Equal($"{product.Sku}: deactivated, hidden from the POS in all stores", logs[0].Summary);
        Assert.Equal($"{product.Sku}: reactivated, available again in the catalogue", logs[1].Summary);
        Assert.All(logs, l =>
        {
            Assert.Equal(s.Store.Id, l.StoreId);
            Assert.Equal(s.Manager.Id, l.ActorId);
        });
    }

    [Fact]
    public async Task Status_RepeatingTheSameChangeIsHarmlessAndNotAudited()
    {
        var s = await NewScenarioAsync();
        var product = await _t.CreateProductAsync("Idempotent " + TestSupport.Uid());
        using var client = _t.ClientFor(s.Manager);

        Assert.Equal(HttpStatusCode.OK, (await PostActionAsync(client, product.Id, "reactivate")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostActionAsync(client, product.Id, "deactivate")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostActionAsync(client, product.Id, "deactivate")).StatusCode);

        Assert.Single(await GetAuditLogsAsync(product.Sku));
    }

    [Fact]
    public async Task Status_OwnerAuditsAgainstTheSelectedStoreOrNone()
    {
        var s = await NewScenarioAsync();
        var first = await _t.CreateProductAsync("Owner one " + TestSupport.Uid());
        var second = await _t.CreateProductAsync("Owner two " + TestSupport.Uid());

        using (var everywhere = _t.ClientFor(s.Owner))
            await PostActionAsync(everywhere, first.Id, "deactivate");
        using (var inStore = _t.ClientFor(s.Owner, storeContext: s.Store.Id))
            await PostActionAsync(inStore, second.Id, "deactivate");

        Assert.Null(Assert.Single(await GetAuditLogsAsync(first.Sku)).StoreId);
        Assert.Equal(s.Store.Id, Assert.Single(await GetAuditLogsAsync(second.Sku)).StoreId);
    }

    [Theory]
    [InlineData(ApprovalStatus.Pending, "deactivate")]
    [InlineData(ApprovalStatus.Pending, "reactivate")]
    [InlineData(ApprovalStatus.Rejected, "deactivate")]
    [InlineData(ApprovalStatus.Rejected, "reactivate")]
    public async Task Status_ProductsAwaitingApprovalCannotBeToggled(ApprovalStatus approval, string action)
    {
        var s = await NewScenarioAsync();
        var product = await _t.CreateProductAsync(
            "Waiting " + TestSupport.Uid(), isActive: false, approval: approval, requestedByStoreId: s.Store.Id);
        using var client = _t.ClientFor(s.Manager);

        var response = await PostActionAsync(client, product.Id, action);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Only approved products can be deactivated or reactivated.", await TestSupport.ReadMessageAsync(response));
        Assert.Empty(await GetAuditLogsAsync(product.Sku));
    }

    [Fact]
    public async Task Status_UnknownAndHiddenProductsAreNotFound()
    {
        var a = await NewScenarioAsync();
        var b = await NewScenarioAsync();
        var pending = await _t.CreateProductAsync(
            "Hidden " + TestSupport.Uid(), isActive: false, approval: ApprovalStatus.Pending, requestedByStoreId: a.Store.Id);
        using var managerB = _t.ClientFor(b.Manager);

        Assert.Equal(HttpStatusCode.NotFound, (await PostActionAsync(managerB, int.MaxValue, "deactivate")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostActionAsync(managerB, pending.Id, "deactivate")).StatusCode);
    }

    [Fact]
    public async Task DuplicateCheck_ReportsNameBarcodeAndImageMatches()
    {
        var s = await NewScenarioAsync();
        var barcode = RandomBarcode();
        var image = $"https://example.com/{TestSupport.Uid()}.png";
        var existing = await _t.CreateProductAsync("Dupe " + TestSupport.Uid(), barcode: barcode, imageUrl: image);
        using var client = _t.ClientFor(s.Manager);

        async Task<Dictionary<string, string>> CheckAsync(string query)
        {
            var response = await client.GetAsync("/api/products/check-duplicates" + query);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await TestSupport.ReadAsync<DuplicateCheckDto>(response)).Fields;
        }

        var byName = await CheckAsync($"?name={Uri.EscapeDataString("  " + existing.Name.ToUpperInvariant())}");
        Assert.Equal(new[] { "name" }, byName.Keys.ToArray());
        Assert.Contains(existing.Sku, byName["name"]);

        Assert.Equal(new[] { "barcode" }, (await CheckAsync($"?barcode={barcode}")).Keys.ToArray());
        Assert.Equal(new[] { "imageUrl" }, (await CheckAsync($"?imageUrl={Uri.EscapeDataString(image)}")).Keys.ToArray());
        Assert.Empty(await CheckAsync($"?name={Uri.EscapeDataString("Nothing like it " + TestSupport.Uid())}"));
        Assert.Empty(await CheckAsync(""));
    }

    [Fact]
    public async Task DuplicateCheck_IgnoresTheProductBeingEditedAndThePlaceholderImage()
    {
        var s = await NewScenarioAsync();
        const string placeholder =
            "https://readdy.ai/api/search-image?query=plain%20retail%20product%20placeholder&width=400";
        var existing = await _t.CreateProductAsync("Self " + TestSupport.Uid(), imageUrl: placeholder);
        using var client = _t.ClientFor(s.Manager);

        var excluded = await client.GetAsync(
            $"/api/products/check-duplicates?name={Uri.EscapeDataString(existing.Name)}&excludeId={existing.Id}");
        Assert.Empty((await TestSupport.ReadAsync<DuplicateCheckDto>(excluded)).Fields);

        var shared = await client.GetAsync($"/api/products/check-duplicates?imageUrl={Uri.EscapeDataString(placeholder)}");
        Assert.Empty((await TestSupport.ReadAsync<DuplicateCheckDto>(shared)).Fields);
    }
}
