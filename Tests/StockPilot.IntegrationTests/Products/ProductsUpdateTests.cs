using System.Net;
using System.Text.Json;
using backend_stockpilot.Dtos.Products;
using backend_stockpilot.Models;

namespace StockPilot.IntegrationTests;

public partial class ProductsIntegrationTests
{
    [Fact]
    public async Task Update_ChangesFieldsAndAuditsWhatChanged()
    {
        var s = await NewScenarioAsync();
        var uid = TestSupport.Uid();
        var category = await _t.CreateCategoryAsync("Category " + uid);
        var supplier = await _t.CreateSupplierAsync("Supplier " + uid);
        var product = await _t.CreateProductAsync($"Old {uid}", price: 100m, cost: 60m, reorder: 5);
        var barcode = RandomBarcode();
        var request = new ProductUpdateRequest(
            $"  New   {uid} ", barcode, category.Id, supplier.Id, 70m, 120m, 8,
            "https://example.com/new.png", "New description", false, null);

        using var client = _t.ClientFor(s.Manager);
        var response = await PutAsync(client, product.Id, request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var detail = await TestSupport.ReadAsync<ProductDetailDto>(response);
        Assert.Equal($"New {uid}", detail.Name);
        Assert.Equal(product.Sku, detail.Sku);
        Assert.Equal(barcode, detail.Barcode);
        Assert.Equal(category.Name, detail.CategoryName);
        Assert.Equal(supplier.Name, detail.SupplierName);
        Assert.Equal(70m, detail.CostPrice);
        Assert.Equal(120m, detail.SellingPrice);
        Assert.Equal(8, detail.ReorderLevel);
        Assert.False(detail.AvailableInPos);
        Assert.Equal("New description", detail.Description);

        var log = Assert.Single(await GetAuditLogsAsync(product.Sku));
        Assert.Equal("Product updated", log.Action);
        Assert.Equal(s.Store.Id, log.StoreId);
        Assert.Equal(s.Manager.Id, log.ActorId);
        Assert.StartsWith($"{product.Sku}: ", log.Summary);
        Assert.Contains($"name Old {uid} → New {uid}", log.Summary);
        Assert.Contains($"barcode none → {barcode}", log.Summary);
        Assert.Contains($"category none → Category {uid}", log.Summary);
        Assert.Contains($"supplier none → Supplier {uid}", log.Summary);
        Assert.Contains("cost price ₱60.00 → ₱70.00", log.Summary);
        Assert.Contains("selling price ₱100.00 → ₱120.00", log.Summary);
        Assert.Contains("reorder level 5 → 8", log.Summary);
        Assert.Contains("POS availability available → hidden", log.Summary);
        Assert.Contains("image changed", log.Summary);
        Assert.Contains("description changed", log.Summary);

        using var before = JsonDocument.Parse(log.BeforeValue!);
        using var after = JsonDocument.Parse(log.AfterValue!);
        Assert.Equal("₱100.00", before.RootElement.GetProperty("selling price").GetString());
        Assert.Equal("₱120.00", after.RootElement.GetProperty("selling price").GetString());
        Assert.False(after.RootElement.TryGetProperty("image", out _));
        Assert.False(after.RootElement.TryGetProperty("description", out _));
    }

    [Fact]
    public async Task Update_WithNothingChangedWritesNothing()
    {
        var s = await NewScenarioAsync();
        var product = await _t.CreateProductAsync("Same " + TestSupport.Uid());
        var before = await GetProductAsync(product.Id);
        using var client = _t.ClientFor(s.Manager);

        var response = await PutAsync(client, product.Id, UpdateFrom(product));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(await GetAuditLogsAsync(product.Sku));
        Assert.Equal(before.UpdatedAt, (await GetProductAsync(product.Id)).UpdatedAt);
    }

    [Fact]
    public async Task Update_FieldsAreValidated()
    {
        var s = await NewScenarioAsync();
        var product = await _t.CreateProductAsync("Valid " + TestSupport.Uid());
        var original = UpdateFrom(product);
        using var client = _t.ClientFor(s.Manager);

        var cases = new (ProductUpdateRequest Request, string Message)[]
        {
            (original with { Name = "  " }, "Product name is required."),
            (original with { SellingPrice = -1m }, "Selling price must be between ₱0 and ₱10,000,000."),
            (original with { Barcode = "123" }, "Barcode must be exactly 13 digits"),
            (original with { CategoryId = int.MaxValue }, "That category doesn't exist."),
            (original with { SupplierId = int.MaxValue }, "That supplier doesn't exist or is inactive."),
        };

        foreach (var (request, message) in cases)
        {
            var response = await PutAsync(client, product.Id, request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.StartsWith(message, await TestSupport.ReadMessageAsync(response));
        }

        Assert.Equal(product.Name, (await GetProductAsync(product.Id)).Name);
    }

    [Fact]
    public async Task Update_RejectsNamesAndBarcodesThatBelongToAnotherProduct()
    {
        var s = await NewScenarioAsync();
        var barcode = RandomBarcode();
        var other = await _t.CreateProductAsync("Other " + TestSupport.Uid(), barcode: barcode);
        var product = await _t.CreateProductAsync("Mine " + TestSupport.Uid());
        using var client = _t.ClientFor(s.Manager);

        var sameName = await PutAsync(client, product.Id, UpdateFrom(product) with { Name = other.Name.ToUpperInvariant() });
        Assert.Equal(HttpStatusCode.Conflict, sameName.StatusCode);
        Assert.Contains("already exists", (await ReadDuplicateFieldsAsync(sameName))["name"]);

        var sameBarcode = await PutAsync(client, product.Id, UpdateFrom(product) with { Barcode = barcode });
        Assert.Equal(HttpStatusCode.Conflict, sameBarcode.StatusCode);
        Assert.Contains("already belongs to", (await ReadDuplicateFieldsAsync(sameBarcode))["barcode"]);

        var keepsOwnValues = await PutAsync(client, product.Id, UpdateFrom(product) with { SellingPrice = 111m });
        Assert.Equal(HttpStatusCode.OK, keepsOwnValues.StatusCode);
    }

    [Fact]
    public async Task Update_AllowsAnUnchangedLegacyBarcodeButNotAnotherInvalidOne()
    {
        var s = await NewScenarioAsync();
        var product = await _t.CreateProductAsync("Legacy " + TestSupport.Uid(), barcode: "LEGACY-" + TestSupport.Uid());
        using var client = _t.ClientFor(s.Manager);

        var kept = await PutAsync(client, product.Id, UpdateFrom(product) with { SellingPrice = 130m });
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);

        var changed = await PutAsync(client, product.Id, UpdateFrom(product) with { Barcode = "LEGACY-NEW" });
        Assert.Equal(HttpStatusCode.BadRequest, changed.StatusCode);
    }

    [Fact]
    public async Task Update_ReturnsNotFoundForUnknownProductsAndHidesAnotherStoresPendingOnes()
    {
        var a = await NewScenarioAsync();
        var b = await NewScenarioAsync();
        var pending = await _t.CreateProductAsync(
            "Pending " + TestSupport.Uid(), isActive: false, approval: ApprovalStatus.Pending, requestedByStoreId: a.Store.Id);

        using var managerB = _t.ClientFor(b.Manager);
        using var owner = _t.ClientFor(a.Owner);

        Assert.Equal(HttpStatusCode.NotFound, (await PutAsync(managerB, int.MaxValue, UpdateFrom(pending))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PutAsync(managerB, pending.Id, UpdateFrom(pending))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(owner, pending.Id, UpdateFrom(pending))).StatusCode);
    }

    [Fact]
    public async Task Update_OpeningStockCanBeEditedWhileAProductIsPendingOnly()
    {
        var s = await NewScenarioAsync();
        var pending = await _t.CreateProductAsync(
            "Pending " + TestSupport.Uid(), isActive: false, approval: ApprovalStatus.Pending,
            requestedByStoreId: s.Store.Id, pendingOpeningStock: 5);
        var approved = await _t.CreateProductAsync("Approved " + TestSupport.Uid());
        using var client = _t.ClientFor(s.Manager);

        var edit = await PutAsync(client, pending.Id, UpdateFrom(pending) with { PendingOpeningStock = 12 });
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        Assert.Equal(12, (await TestSupport.ReadAsync<ProductDetailDto>(edit)).PendingOpeningStock);
        var log = Assert.Single(await GetAuditLogsAsync(pending.Sku));
        Assert.Equal(s.Store.Id, log.StoreId);
        Assert.Contains("opening stock 5 → 12", log.Summary);

        var tooMany = await PutAsync(client, pending.Id, UpdateFrom(pending) with { PendingOpeningStock = 1_000_001 });
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        Assert.Equal("Opening stock must be between 0 and 1,000,000.", await TestSupport.ReadMessageAsync(tooMany));

        var ignored = await PutAsync(client, approved.Id, UpdateFrom(approved) with { PendingOpeningStock = 99 });
        Assert.Equal(HttpStatusCode.OK, ignored.StatusCode);
        Assert.Equal(0, (await GetProductAsync(approved.Id)).PendingOpeningStock);
        Assert.Empty(await GetAuditLogsAsync(approved.Sku));
    }

    [Fact]
    public async Task Update_ManagerEditingARejectedProductResubmitsItForApproval()
    {
        var s = await NewScenarioAsync();
        var rejected = await _t.CreateProductAsync(
            "Rejected " + TestSupport.Uid(), isActive: false, approval: ApprovalStatus.Rejected,
            requestedByStoreId: s.Store.Id, rejectionReason: "Too vague", description: "old");
        var untouched = await _t.CreateProductAsync(
            "Rejected too " + TestSupport.Uid(), isActive: false, approval: ApprovalStatus.Rejected,
            requestedByStoreId: s.Store.Id, rejectionReason: "Wrong category");
        using var client = _t.ClientFor(s.Manager);

        var edited = await PutAsync(client, rejected.Id, UpdateFrom(rejected) with { Description = "Better" });
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        var detail = await TestSupport.ReadAsync<ProductDetailDto>(edited);
        Assert.Equal("Pending", detail.Status);
        Assert.Null(detail.RejectionReason);

        var product = await GetProductAsync(rejected.Id);
        Assert.Equal(ApprovalStatus.Pending, product.Approval);
        Assert.Null(product.ReviewedById);
        var log = Assert.Single(await GetAuditLogsAsync(rejected.Sku));
        Assert.Equal("Product resubmitted", log.Action);
        Assert.StartsWith($"{rejected.Sku}: resubmitted for approval. ", log.Summary);
        Assert.Contains("description changed", log.Summary);

        var unchanged = await PutAsync(client, untouched.Id, UpdateFrom(untouched));
        Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);
        Assert.Equal("Pending", (await TestSupport.ReadAsync<ProductDetailDto>(unchanged)).Status);
        Assert.Equal("Product resubmitted", Assert.Single(await GetAuditLogsAsync(untouched.Sku)).Action);
    }

    [Fact]
    public async Task Update_OwnerEditingARejectedProductDoesNotResubmitIt()
    {
        var s = await NewScenarioAsync();
        var rejected = await _t.CreateProductAsync(
            "Rejected " + TestSupport.Uid(), isActive: false, approval: ApprovalStatus.Rejected,
            requestedByStoreId: s.Store.Id, rejectionReason: "Too vague");
        using var client = _t.ClientFor(s.Owner);

        var response = await PutAsync(client, rejected.Id, UpdateFrom(rejected) with { Description = "Owner edit" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Rejected", (await TestSupport.ReadAsync<ProductDetailDto>(response)).Status);
        Assert.Equal("Product updated", Assert.Single(await GetAuditLogsAsync(rejected.Sku)).Action);
    }

    [Fact]
    public async Task Update_RollsBackWhenSavingFails()
    {
        var s = await NewScenarioAsync();
        var product = await _t.CreateProductAsync("Rollback " + TestSupport.Uid(), price: 100m);

        await using var failing = _t.WithFailingAudit("Product updated");
        using var client = _t.ClientFor(s.Manager, host: failing);
        var response = await PutAsync(client, product.Id, UpdateFrom(product) with { SellingPrice = 150m });

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(100m, (await GetProductAsync(product.Id)).SellingPrice);
        Assert.Empty(await GetAuditLogsAsync(product.Sku));
    }
}
