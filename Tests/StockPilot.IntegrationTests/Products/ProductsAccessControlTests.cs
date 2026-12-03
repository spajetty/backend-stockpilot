using System.Net;
using System.Net.Http.Json;
using backend_stockpilot.Dtos.Products;
using backend_stockpilot.Models;

namespace StockPilot.IntegrationTests;

public partial class ProductsIntegrationTests
{
    private async Task<(Product Approved, Product Pending)> SeedTargetsAsync(Scenario s)
    {
        var approved = await _t.CreateProductAsync("Target " + TestSupport.Uid());
        var pending = await _t.CreateProductAsync(
            "Pending " + TestSupport.Uid(), isActive: false, approval: ApprovalStatus.Pending, requestedByStoreId: s.Store.Id);
        return (approved, pending);
    }

    private async Task<List<HttpStatusCode>> TryEveryEndpointAsync(HttpClient client, Scenario s)
    {
        var (approved, pending) = await SeedTargetsAsync(s);
        var category = await NewCategoryWithPrefixAsync();

        var responses = new List<HttpResponseMessage>
        {
            await client.GetAsync("/api/products"),
            await client.GetAsync($"/api/products/{approved.Id}"),
            await client.GetAsync("/api/products/export"),
            await client.GetAsync("/api/products/check-duplicates?name=x"),
            await PostCreateAsync(client, NewCreate(category)),
            await PutAsync(client, approved.Id, UpdateFrom(approved)),
            await PostActionAsync(client, approved.Id, "deactivate"),
            await PostActionAsync(client, approved.Id, "reactivate"),
            await PostActionAsync(client, pending.Id, "approve"),
            await RejectAsync(client, pending.Id, "No"),
        };
        return responses.Select(r => r.StatusCode).ToList();
    }

    [Fact]
    public async Task Access_CashiersAreForbiddenEverywhere()
    {
        var s = await NewScenarioAsync();
        using var client = _t.ClientFor(s.Cashier);

        var statuses = await TryEveryEndpointAsync(client, s);

        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.Forbidden, status));
    }

    [Fact]
    public async Task Access_InventoryClerksCanReadButNotChangeProducts()
    {
        var s = await NewScenarioAsync();
        using var client = _t.ClientFor(s.Clerk);

        var statuses = await TryEveryEndpointAsync(client, s);

        Assert.Equal(
            new[]
            {
                HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK,
                HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden,
                HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden,
            },
            statuses.ToArray());
    }

    [Fact]
    public async Task Access_ManagersCanEditButCannotApproveOrReject()
    {
        var s = await NewScenarioAsync();
        using var client = _t.ClientFor(s.Manager);

        var statuses = await TryEveryEndpointAsync(client, s);

        Assert.Equal(HttpStatusCode.OK, statuses[0]);
        Assert.Equal(HttpStatusCode.OK, statuses[1]);
        Assert.Equal(HttpStatusCode.OK, statuses[2]);
        Assert.Equal(HttpStatusCode.OK, statuses[3]);
        Assert.Equal(HttpStatusCode.Created, statuses[4]);
        Assert.Equal(HttpStatusCode.OK, statuses[5]);
        Assert.Equal(HttpStatusCode.OK, statuses[6]);
        Assert.Equal(HttpStatusCode.OK, statuses[7]);
        Assert.Equal(HttpStatusCode.Forbidden, statuses[8]);
        Assert.Equal(HttpStatusCode.Forbidden, statuses[9]);
    }

    [Fact]
    public async Task Access_OwnersCanDoEverything()
    {
        var s = await NewScenarioAsync();
        using var client = _t.ClientFor(s.Owner);

        var statuses = await TryEveryEndpointAsync(client, s);

        Assert.Equal(HttpStatusCode.Created, statuses[4]);
        Assert.Equal(HttpStatusCode.BadRequest, statuses[9]);
        Assert.All(statuses.Where((_, i) => i is not (4 or 9)), code => Assert.Equal(HttpStatusCode.OK, code));
    }

    [Fact]
    public async Task Access_UnauthenticatedRequestsAreRejected()
    {
        using var anonymous = _t.Anonymous();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/products")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/products/1")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/products/export")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/categories")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/suppliers")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/api/products/1/approve", null)).StatusCode);
    }

    [Fact]
    public async Task Access_ManagerWithoutAStoreSeesNothingAndCannotCreate()
    {
        var storeless = await _t.CreateUserAsync(UserRole.Manager, null);
        var token = NewToken();
        await _t.CreateProductAsync($"{token} Visible to others");
        var category = await NewCategoryWithPrefixAsync();
        using var client = _t.ClientFor(storeless);

        Assert.Equal(0, (await ListAsync(client, $"?search={token}")).TotalCount);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostCreateAsync(client, NewCreate(category))).StatusCode);
    }

    [Fact]
    public async Task Access_LookupsAreReadableByStaffButWritableOnlyByOwnersAndManagers()
    {
        var s = await NewScenarioAsync();
        using var clerk = _t.ClientFor(s.Clerk);
        using var cashier = _t.ClientFor(s.Cashier);

        Assert.Equal(HttpStatusCode.OK, (await clerk.GetAsync("/api/categories")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await clerk.GetAsync("/api/suppliers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await cashier.GetAsync("/api/categories")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await cashier.GetAsync("/api/suppliers")).StatusCode);

        var body = new CreateLookupRequest("Nope " + TestSupport.Uid());
        Assert.Equal(HttpStatusCode.Forbidden,
            (await clerk.PostAsJsonAsync("/api/categories", body, TestSupport.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await clerk.PostAsJsonAsync("/api/suppliers", body, TestSupport.Json)).StatusCode);
    }
}
