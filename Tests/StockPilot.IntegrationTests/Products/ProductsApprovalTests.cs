using System.Net;
using backend_stockpilot.Dtos.Products;
using backend_stockpilot.Models;

namespace StockPilot.IntegrationTests;

public partial class ProductsIntegrationTests
{
    private Task<Product> NewPendingAsync(Scenario s, int openingStock = 12, decimal cost = 40m) =>
        _t.CreateProductAsync(
            "Pending " + TestSupport.Uid(), cost: cost, isActive: false, approval: ApprovalStatus.Pending,
            requestedByStoreId: s.Store.Id, pendingOpeningStock: openingStock);

    [Fact]
    public async Task Approve_ActivatesTheProductAndAddsItsOpeningStockToTheRequestingStore()
    {
        var s = await NewScenarioAsync();
        var otherStore = await _t.CreateStoreAsync();
        var pending = await NewPendingAsync(s, openingStock: 12, cost: 40m);
        using var client = _t.ClientFor(s.Owner, storeContext: otherStore.Id);

        var response = await PostActionAsync(client, pending.Id, "approve");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Active", (await TestSupport.ReadAsync<ProductDetailDto>(response)).Status);

        var product = await GetProductAsync(pending.Id);
        Assert.Equal(ApprovalStatus.Approved, product.Approval);
        Assert.True(product.IsActive);
        Assert.Equal(0, product.PendingOpeningStock);
        Assert.Null(product.RejectionReason);
        Assert.Equal(s.Owner.Id, product.ReviewedById);
        Assert.NotNull(product.ReviewedAt);

        var level = Assert.Single(await GetLevelsAsync(pending.Id));
        Assert.Equal(s.Store.Id, level.StoreId);
        Assert.Equal(12, level.QuantityOnHand);

        var movement = Assert.Single(await GetMovementsAsync(pending.Id));
        Assert.Equal(s.Store.Id, movement.StoreId);
        Assert.Equal(MovementType.Opening, movement.MovementType);
        Assert.Equal(12, movement.QuantityChange);
        Assert.Equal(0, movement.QuantityBefore);
        Assert.Equal(12, movement.QuantityAfter);
        Assert.Equal(40m, movement.UnitCost);
        Assert.Equal("Opening stock (approved by owner)", movement.Reason);
        Assert.Equal(s.Owner.Id, movement.CreatedById);

        var log = Assert.Single(await GetAuditLogsAsync(pending.Sku));
        Assert.Equal("Product approved", log.Action);
        Assert.Equal(s.Store.Id, log.StoreId);
        Assert.Equal(UserRole.Owner, log.ActorRole);
        Assert.Contains("12 units added as opening stock", log.Summary);
    }

    [Fact]
    public async Task Approve_WithoutOpeningStockCreatesNoInventory()
    {
        var s = await NewScenarioAsync();
        var pending = await NewPendingAsync(s, openingStock: 0);
        using var client = _t.ClientFor(s.Owner);

        var response = await PostActionAsync(client, pending.Id, "approve");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(await GetLevelsAsync(pending.Id));
        Assert.Empty(await GetMovementsAsync(pending.Id));
        Assert.DoesNotContain("units", Assert.Single(await GetAuditLogsAsync(pending.Sku)).Summary);
    }

    [Fact]
    public async Task Approve_AlsoAcceptsARejectedProduct()
    {
        var s = await NewScenarioAsync();
        var rejected = await _t.CreateProductAsync(
            "Rejected " + TestSupport.Uid(), isActive: false, approval: ApprovalStatus.Rejected,
            requestedByStoreId: s.Store.Id, rejectionReason: "Too vague");
        using var client = _t.ClientFor(s.Owner);

        var response = await PostActionAsync(client, rejected.Id, "approve");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var product = await GetProductAsync(rejected.Id);
        Assert.Equal(ApprovalStatus.Approved, product.Approval);
        Assert.Null(product.RejectionReason);
    }

    [Fact]
    public async Task Approve_RejectsProductsThatAreNotWaitingAndUnknownIds()
    {
        var s = await NewScenarioAsync();
        var approved = await _t.CreateProductAsync("Approved " + TestSupport.Uid());
        using var client = _t.ClientFor(s.Owner);

        var notWaiting = await PostActionAsync(client, approved.Id, "approve");
        Assert.Equal(HttpStatusCode.BadRequest, notWaiting.StatusCode);
        Assert.Equal("This product isn't waiting for approval.", await TestSupport.ReadMessageAsync(notWaiting));

        Assert.Equal(HttpStatusCode.NotFound, (await PostActionAsync(client, int.MaxValue, "approve")).StatusCode);
    }

    [Fact]
    public async Task Approve_ConflictsWhenStockAlreadyExistsInTheStore_AndChangesNothing()
    {
        var s = await NewScenarioAsync();
        var pending = await NewPendingAsync(s);
        await _t.SetStockAsync(s.Store.Id, pending.Id, 3);
        using var client = _t.ClientFor(s.Owner);

        var response = await PostActionAsync(client, pending.Id, "approve");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("This product already has stock recorded in that store.", await TestSupport.ReadMessageAsync(response));
        Assert.Equal(ApprovalStatus.Pending, (await GetProductAsync(pending.Id)).Approval);
        Assert.Empty(await GetMovementsAsync(pending.Id));
        Assert.Empty(await GetAuditLogsAsync(pending.Sku));
    }

    [Fact]
    public async Task Approve_ConcurrentClicksAddTheOpeningStockOnce()
    {
        var s = await NewScenarioAsync();
        var pending = await NewPendingAsync(s, openingStock: 12);

        var statuses = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            using var client = _t.ClientFor(s.Owner);
            return (await PostActionAsync(client, pending.Id, "approve")).StatusCode;
        }));

        Assert.Equal(1, statuses.Count(x => x == HttpStatusCode.OK));
        Assert.Equal(4, statuses.Count(x => x == HttpStatusCode.BadRequest));
        Assert.Equal(12, Assert.Single(await GetLevelsAsync(pending.Id)).QuantityOnHand);
        Assert.Single(await GetMovementsAsync(pending.Id));
        Assert.Single(await GetAuditLogsAsync(pending.Sku));
    }

    [Fact]
    public async Task Approve_RollsBackWhenSavingFails()
    {
        var s = await NewScenarioAsync();
        var pending = await NewPendingAsync(s);

        await using var failing = _t.WithFailingAudit("Product approved");
        using var client = _t.ClientFor(s.Owner, host: failing);
        var response = await PostActionAsync(client, pending.Id, "approve");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(ApprovalStatus.Pending, (await GetProductAsync(pending.Id)).Approval);
        Assert.Empty(await GetLevelsAsync(pending.Id));
        Assert.Empty(await GetMovementsAsync(pending.Id));

        using var healthy = _t.ClientFor(s.Owner);
        Assert.Equal(HttpStatusCode.OK, (await PostActionAsync(healthy, pending.Id, "approve")).StatusCode);
        Assert.Equal(12, Assert.Single(await GetLevelsAsync(pending.Id)).QuantityOnHand);
    }

    [Fact]
    public async Task Reject_RecordsTheTrimmedReasonAndDeactivatesTheProduct()
    {
        var s = await NewScenarioAsync();
        var pending = await NewPendingAsync(s);
        using var owner = _t.ClientFor(s.Owner);

        var response = await RejectAsync(owner, pending.Id, "  Photo is unclear  ");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var detail = await TestSupport.ReadAsync<ProductDetailDto>(response);
        Assert.Equal("Rejected", detail.Status);
        Assert.Equal("Photo is unclear", detail.RejectionReason);

        var product = await GetProductAsync(pending.Id);
        Assert.Equal(ApprovalStatus.Rejected, product.Approval);
        Assert.False(product.IsActive);
        Assert.Equal(s.Owner.Id, product.ReviewedById);
        Assert.Empty(await GetLevelsAsync(pending.Id));

        var log = Assert.Single(await GetAuditLogsAsync(pending.Sku));
        Assert.Equal("Product rejected", log.Action);
        Assert.Equal(s.Store.Id, log.StoreId);
        Assert.Equal($"{pending.Sku}: {pending.Name} rejected. Reason: Photo is unclear", log.Summary);

        using var manager = _t.ClientFor(s.Manager);
        Assert.Equal("Photo is unclear", (await GetDetailAsync(manager, pending.Id)).RejectionReason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Reject_RequiresAReason(string reason)
    {
        var s = await NewScenarioAsync();
        var pending = await NewPendingAsync(s);
        using var client = _t.ClientFor(s.Owner);

        var response = await RejectAsync(client, pending.Id, reason);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("A reason is required.", await TestSupport.ReadMessageAsync(response));
        Assert.Equal(ApprovalStatus.Pending, (await GetProductAsync(pending.Id)).Approval);
    }

    [Fact]
    public async Task Reject_ReasonOf500CharactersIsAcceptedAndTheAuditSummaryStaysWithinItsLimit()
    {
        var s = await NewScenarioAsync();
        var tooLong = await NewPendingAsync(s);
        var exact = await NewPendingAsync(s);
        using var client = _t.ClientFor(s.Owner);

        var rejectedLong = await RejectAsync(client, tooLong.Id, new string('x', 501));
        Assert.Equal(HttpStatusCode.BadRequest, rejectedLong.StatusCode);
        Assert.Contains("too long", await TestSupport.ReadMessageAsync(rejectedLong));

        var accepted = await RejectAsync(client, exact.Id, new string('x', 500));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(500, (await GetProductAsync(exact.Id)).RejectionReason!.Length);
        Assert.True(Assert.Single(await GetAuditLogsAsync(exact.Sku)).Summary.Length <= 500);
    }

    [Fact]
    public async Task Reject_OnlyAppliesToPendingProducts()
    {
        var s = await NewScenarioAsync();
        var approved = await _t.CreateProductAsync("Approved " + TestSupport.Uid());
        var pending = await NewPendingAsync(s);
        using var client = _t.ClientFor(s.Owner);

        var onApproved = await RejectAsync(client, approved.Id, "Nope");
        Assert.Equal(HttpStatusCode.BadRequest, onApproved.StatusCode);
        Assert.Equal("This product isn't waiting for approval.", await TestSupport.ReadMessageAsync(onApproved));

        Assert.Equal(HttpStatusCode.OK, (await RejectAsync(client, pending.Id, "First")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await RejectAsync(client, pending.Id, "Again")).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await RejectAsync(client, int.MaxValue, "Nope")).StatusCode);
    }

    [Fact]
    public async Task Lifecycle_SubmitRejectResubmitAndApprove()
    {
        var s = await NewScenarioAsync();
        var category = await NewCategoryWithPrefixAsync();
        using var manager = _t.ClientFor(s.Manager);
        using var owner = _t.ClientFor(s.Owner);

        var submitted = await TestSupport.ReadAsync<ProductDetailDto>(
            await PostCreateAsync(manager, NewCreate(category) with { OpeningStock = 9 }));
        Assert.Equal("Pending", submitted.Status);

        Assert.Equal(HttpStatusCode.OK, (await RejectAsync(owner, submitted.Id, "Add a description")).StatusCode);
        Assert.Equal("Rejected", (await GetDetailAsync(manager, submitted.Id)).Status);

        var product = await GetProductAsync(submitted.Id);
        var resubmit = await PutAsync(manager, submitted.Id, UpdateFrom(product) with { Description = "Now described" });
        Assert.Equal("Pending", (await TestSupport.ReadAsync<ProductDetailDto>(resubmit)).Status);

        var approved = await PostActionAsync(owner, submitted.Id, "approve");
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var detail = await TestSupport.ReadAsync<ProductDetailDto>(approved);
        Assert.Equal("Active", detail.Status);
        Assert.Null(detail.RejectionReason);
        Assert.Equal(9, Assert.Single(await GetLevelsAsync(submitted.Id)).QuantityOnHand);

        var actions = (await GetAuditLogsAsync(submitted.Sku)).Select(l => l.Action).ToArray();
        Assert.Equal(new[] { "Product submitted", "Product rejected", "Product resubmitted", "Product approved" }, actions);
    }
}
