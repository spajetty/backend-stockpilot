using System.Net;
using System.Net.Http.Json;
using backend_stockpilot.Dtos.Products;
using Microsoft.EntityFrameworkCore;

namespace StockPilot.IntegrationTests;

public partial class ProductsIntegrationTests
{
    private static Task<HttpResponseMessage> PostLookupAsync(HttpClient client, string path, string name) =>
        client.PostAsJsonAsync(path, new CreateLookupRequest(name), TestSupport.Json);

    private static async Task<List<LookupOptionDto>> GetLookupsAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await TestSupport.ReadAsync<List<LookupOptionDto>>(response);
    }

    [Fact]
    public async Task Categories_ListIsSortedByName()
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        await _t.CreateCategoryAsync($"{token} B");
        await _t.CreateCategoryAsync($"{token} A");
        using var client = _t.ClientFor(s.Clerk);

        var mine = (await GetLookupsAsync(client, "/api/categories")).Where(c => c.Name.StartsWith(token)).ToList();

        Assert.Equal(new[] { $"{token} A", $"{token} B" }, mine.Select(c => c.Name).ToArray());
    }

    [Fact]
    public async Task Categories_CreateTrimsTheNameAndReturnsTheExistingOneInsteadOfDuplicating()
    {
        var s = await NewScenarioAsync();
        var name = "New category " + TestSupport.Uid();
        using var client = _t.ClientFor(s.Manager);

        var created = await PostLookupAsync(client, "/api/categories", $"  {name}  ");
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var first = await TestSupport.ReadAsync<LookupOptionDto>(created);
        Assert.Equal(name, first.Name);

        var again = await TestSupport.ReadAsync<LookupOptionDto>(await PostLookupAsync(client, "/api/categories", name.ToUpperInvariant()));
        Assert.Equal(first.Id, again.Id);

        await using var db = _t.NewDb();
        Assert.Equal(1, await db.Categories.CountAsync(c => c.Name == name));
    }

    [Fact]
    public async Task Categories_CreateValidatesTheName()
    {
        var s = await NewScenarioAsync();
        using var client = _t.ClientFor(s.Manager);

        var empty = await PostLookupAsync(client, "/api/categories", "   ");
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal("Category name is required.", await TestSupport.ReadMessageAsync(empty));

        var tooLong = await PostLookupAsync(client, "/api/categories", new string('c', 81));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal("Category name is too long (80 characters max).", await TestSupport.ReadMessageAsync(tooLong));

        var exact = await PostLookupAsync(client, "/api/categories", TestSupport.Uid() + new string('c', 72));
        Assert.Equal(HttpStatusCode.OK, exact.StatusCode);
    }

    [Fact]
    public async Task Categories_ConcurrentCreatesOfTheSameNameShareOneCategory()
    {
        var s = await NewScenarioAsync();
        var name = "Race category " + TestSupport.Uid();

        var ids = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            using var client = _t.ClientFor(s.Manager);
            var response = await PostLookupAsync(client, "/api/categories", name);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await TestSupport.ReadAsync<LookupOptionDto>(response)).Id;
        }));

        Assert.Single(ids.Distinct());
        await using var db = _t.NewDb();
        Assert.Equal(1, await db.Categories.CountAsync(c => c.Name == name));
    }

    [Fact]
    public async Task Suppliers_ListShowsOnlyActiveSuppliersSortedByName()
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        await _t.CreateSupplierAsync($"{token} B");
        await _t.CreateSupplierAsync($"{token} A");
        await _t.CreateSupplierAsync($"{token} Closed", isActive: false);
        using var client = _t.ClientFor(s.Clerk);

        var mine = (await GetLookupsAsync(client, "/api/suppliers")).Where(x => x.Name.StartsWith(token)).ToList();

        Assert.Equal(new[] { $"{token} A", $"{token} B" }, mine.Select(x => x.Name).ToArray());
    }

    [Fact]
    public async Task Suppliers_CreateAddsAnActiveSupplierAndReusesAnExistingActiveOne()
    {
        var s = await NewScenarioAsync();
        var name = "New supplier " + TestSupport.Uid();
        using var client = _t.ClientFor(s.Manager);

        var first = await TestSupport.ReadAsync<LookupOptionDto>(await PostLookupAsync(client, "/api/suppliers", $"  {name}  "));
        Assert.Equal(name, first.Name);

        var again = await TestSupport.ReadAsync<LookupOptionDto>(await PostLookupAsync(client, "/api/suppliers", name.ToUpperInvariant()));
        Assert.Equal(first.Id, again.Id);

        await using var db = _t.NewDb();
        var supplier = await db.Suppliers.AsNoTracking().SingleAsync(x => x.Id == first.Id);
        Assert.True(supplier.IsActive);
        Assert.Equal(1, await db.Suppliers.CountAsync(x => x.Name == name));
    }

    [Fact]
    public async Task Suppliers_CreateIgnoresInactiveSuppliersWithTheSameName()
    {
        var s = await NewScenarioAsync();
        var closed = await _t.CreateSupplierAsync("Closed supplier " + TestSupport.Uid(), isActive: false);
        using var client = _t.ClientFor(s.Manager);

        var created = await TestSupport.ReadAsync<LookupOptionDto>(await PostLookupAsync(client, "/api/suppliers", closed.Name));

        Assert.NotEqual(closed.Id, created.Id);
        Assert.Equal(closed.Name, created.Name);
    }

    [Fact]
    public async Task Suppliers_CreateValidatesTheName()
    {
        var s = await NewScenarioAsync();
        using var client = _t.ClientFor(s.Manager);

        var empty = await PostLookupAsync(client, "/api/suppliers", "  ");
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal("Supplier name is required.", await TestSupport.ReadMessageAsync(empty));

        var tooLong = await PostLookupAsync(client, "/api/suppliers", new string('s', 151));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal("Supplier name is too long (150 characters max).", await TestSupport.ReadMessageAsync(tooLong));
    }
}
