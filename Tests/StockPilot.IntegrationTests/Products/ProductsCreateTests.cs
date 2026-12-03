using System.Net;
using backend_stockpilot.Dtos.Products;
using backend_stockpilot.Models;
using Microsoft.EntityFrameworkCore;

namespace StockPilot.IntegrationTests;

public partial class ProductsIntegrationTests
{
    private async Task<ProductDetailDto> CreateViaApiAsync(Actor actor, ProductCreateRequest request)
    {
        using var client = _t.ClientFor(actor);
        var response = await PostCreateAsync(client, request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await TestSupport.ReadAsync<ProductDetailDto>(response);
    }

    private async Task<bool> ProductNameExistsAsync(string namePrefix)
    {
        await using var db = _t.NewDb();
        return await db.Products.AnyAsync(p => p.Name.StartsWith(namePrefix));
    }

    [Fact]
    public async Task Create_OwnerCreatesAnApprovedProductWithOpeningStockPerStore()
    {
        var s = await NewScenarioAsync();
        var storeB = await _t.CreateStoreAsync();
        var category = await NewCategoryWithPrefixAsync();
        var request = NewCreate(category) with
        {
            Description = "Cold drink",
            StoreStocks = [new StoreStockRequest(s.Store.Id, 10), new StoreStockRequest(storeB.Id, 0)],
        };

        using var client = _t.ClientFor(s.Owner);
        var response = await PostCreateAsync(client, request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var detail = await TestSupport.ReadAsync<ProductDetailDto>(response);
        Assert.EndsWith($"/api/products/{detail.Id}", response.Headers.Location!.ToString());
        Assert.Equal($"{category.SkuPrefix}-0001", detail.Sku);
        Assert.Equal("Active", detail.Status);
        Assert.Equal(10, detail.Stock);
        Assert.Equal(10, detail.StockByStore.Single(x => x.StoreId == s.Store.Id).Quantity);
        Assert.Equal(0, detail.StockByStore.Single(x => x.StoreId == storeB.Id).Quantity);

        var product = await GetProductAsync(detail.Id);
        Assert.Equal(ApprovalStatus.NotRequired, product.Approval);
        Assert.True(product.IsActive);
        Assert.Null(product.RequestedByStoreId);
        Assert.Equal(0, product.PendingOpeningStock);
        Assert.Equal(s.Owner.Id, product.CreatedById);

        var levels = await GetLevelsAsync(detail.Id);
        Assert.Equal(2, levels.Count);
        Assert.Equal(10, levels.Single(l => l.StoreId == s.Store.Id).QuantityOnHand);
        Assert.Equal(0, levels.Single(l => l.StoreId == storeB.Id).QuantityOnHand);

        var movement = Assert.Single(await GetMovementsAsync(detail.Id));
        Assert.Equal(s.Store.Id, movement.StoreId);
        Assert.Equal(MovementType.Opening, movement.MovementType);
        Assert.Equal(10, movement.QuantityChange);
        Assert.Equal(0, movement.QuantityBefore);
        Assert.Equal(10, movement.QuantityAfter);
        Assert.Equal(60m, movement.UnitCost);
        Assert.Equal("Opening stock", movement.Reason);

        var log = Assert.Single(await GetAuditLogsAsync(detail.Sku));
        Assert.Equal("Product created", log.Action);
        Assert.Equal(s.Owner.Id, log.ActorId);
        Assert.Equal(UserRole.Owner, log.ActorRole);
        Assert.Null(log.StoreId);
        Assert.Contains($"{detail.Sku}: {detail.Name} added (₱100.00, opening stock 10 across 2 stores)", log.Summary);
    }

    [Fact]
    public async Task Create_SkuNumbersIncreaseWithinACategory_AndTheCategoryRemembersItsPrefix()
    {
        var s = await NewScenarioAsync();
        var category = await _t.CreateCategoryAsync("Fresh " + TestSupport.Uid());

        var first = await CreateViaApiAsync(s.Owner, NewCreate(category) with { StoreStocks = [] });
        var second = await CreateViaApiAsync(s.Owner, NewCreate(category) with { StoreStocks = [] });

        var prefix = first.Sku[..^5];
        Assert.Matches("^[A-Z]{3}$", prefix);
        Assert.Equal($"{prefix}-0001", first.Sku);
        Assert.Equal($"{prefix}-0002", second.Sku);

        await using var db = _t.NewDb();
        Assert.Equal(prefix, (await db.Categories.AsNoTracking().SingleAsync(c => c.Id == category.Id)).SkuPrefix);
    }

    [Fact]
    public async Task Create_OwnerWithAStoreSelectedGetsTheOpeningStockInThatStore()
    {
        var s = await NewScenarioAsync();
        var category = await NewCategoryWithPrefixAsync();
        using var client = _t.ClientFor(s.Owner, storeContext: s.Store.Id);

        var response = await PostCreateAsync(client, NewCreate(category) with { OpeningStock = 6 });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var detail = await TestSupport.ReadAsync<ProductDetailDto>(response);
        var level = Assert.Single(await GetLevelsAsync(detail.Id));
        Assert.Equal(s.Store.Id, level.StoreId);
        Assert.Equal(6, level.QuantityOnHand);

        var log = Assert.Single(await GetAuditLogsAsync(detail.Sku));
        Assert.Equal(s.Store.Id, log.StoreId);
        Assert.Contains("opening stock 6", log.Summary);
    }

    [Fact]
    public async Task Create_OwnerWithAnEmptyStoreListCreatesTheProductWithoutStock()
    {
        var s = await NewScenarioAsync();
        var category = await NewCategoryWithPrefixAsync();
        using var client = _t.ClientFor(s.Owner);

        var response = await PostCreateAsync(client, NewCreate(category) with { StoreStocks = [] });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var detail = await TestSupport.ReadAsync<ProductDetailDto>(response);
        Assert.Empty(await GetLevelsAsync(detail.Id));
        Assert.Empty(await GetMovementsAsync(detail.Id));
    }

    [Fact]
    public async Task Create_OwnerStockPlanIsValidated()
    {
        var s = await NewScenarioAsync();
        var inactive = await _t.CreateStoreAsync(isActive: false);
        var category = await NewCategoryWithPrefixAsync();
        var token = NewToken();
        using var client = _t.ClientFor(s.Owner);

        var cases = new (ProductCreateRequest Request, string Message)[]
        {
            (NewCreate(category, $"{token} 1") with { OpeningStock = 5, StoreStocks = [] },
                "Pick at least one store for the opening stock."),
            (NewCreate(category, $"{token} 2") with { OpeningStock = 5 },
                "Pick at least one store for the opening stock."),
            (NewCreate(category, $"{token} 3") with { StoreStocks = [new(s.Store.Id, 1), new(s.Store.Id, 2)] },
                "Each store can only be listed once."),
            (NewCreate(category, $"{token} 4") with { StoreStocks = [new(0, 1)] },
                "Each store can only be listed once."),
            (NewCreate(category, $"{token} 5") with { StoreStocks = [new(s.Store.Id, -1)] },
                "Opening stock must be between 0 and 1,000,000 in every store."),
            (NewCreate(category, $"{token} 6") with { StoreStocks = [new(s.Store.Id, 1_000_001)] },
                "Opening stock must be between 0 and 1,000,000 in every store."),
            (NewCreate(category, $"{token} 7") with { StoreStocks = [new(int.MaxValue, 1)] },
                "One of the selected stores doesn't exist or is inactive."),
            (NewCreate(category, $"{token} 8") with { StoreStocks = [new(inactive.Id, 1)] },
                "One of the selected stores doesn't exist or is inactive."),
            (NewCreate(category, $"{token} 9") with
                { StoreStocks = Enumerable.Range(1, 101).Select(i => new StoreStockRequest(i, 1)).ToList() },
                "Too many stores selected."),
        };

        foreach (var (request, message) in cases)
        {
            var response = await PostCreateAsync(client, request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(message, await TestSupport.ReadMessageAsync(response));
        }

        Assert.False(await ProductNameExistsAsync(token));
    }

    [Fact]
    public async Task Create_ManagerSubmitsAPendingProductWithoutTouchingInventory()
    {
        var s = await NewScenarioAsync();
        var category = await NewCategoryWithPrefixAsync();
        using var client = _t.ClientFor(s.Manager);

        var response = await PostCreateAsync(client, NewCreate(category) with { OpeningStock = 8 });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var detail = await TestSupport.ReadAsync<ProductDetailDto>(response);
        Assert.Equal($"{category.SkuPrefix}-0001", detail.Sku);
        Assert.Equal("Pending", detail.Status);
        Assert.Equal(s.Store.Name, detail.RequestedByStoreName);
        Assert.Equal(8, detail.PendingOpeningStock);
        Assert.Equal(0, detail.Stock);

        var product = await GetProductAsync(detail.Id);
        Assert.Equal(ApprovalStatus.Pending, product.Approval);
        Assert.False(product.IsActive);
        Assert.Equal(s.Store.Id, product.RequestedByStoreId);
        Assert.Empty(await GetLevelsAsync(detail.Id));
        Assert.Empty(await GetMovementsAsync(detail.Id));

        var log = Assert.Single(await GetAuditLogsAsync(detail.Sku));
        Assert.Equal("Product submitted", log.Action);
        Assert.Equal(s.Store.Id, log.StoreId);
        Assert.Equal(UserRole.Manager, log.ActorRole);
        Assert.Contains("submitted for owner approval (₱100.00, opening stock 8)", log.Summary);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1_000_001)]
    public async Task Create_ManagerOpeningStockMustBeInRange(int openingStock)
    {
        var s = await NewScenarioAsync();
        var category = await NewCategoryWithPrefixAsync();
        var name = NewToken();
        using var client = _t.ClientFor(s.Manager);

        var response = await PostCreateAsync(client, NewCreate(category, name) with { OpeningStock = openingStock });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Opening stock must be between 0 and 1,000,000.", await TestSupport.ReadMessageAsync(response));
        Assert.False(await ProductNameExistsAsync(name));
    }

    [Fact]
    public async Task Create_FieldsAreValidated()
    {
        var s = await NewScenarioAsync();
        var category = await NewCategoryWithPrefixAsync();
        var inactiveSupplier = await _t.CreateSupplierAsync(isActive: false);
        var token = NewToken();
        using var client = _t.ClientFor(s.Manager);

        var cases = new (ProductCreateRequest Request, string Message)[]
        {
            (NewCreate(category, "   "), "Product name is required."),
            (NewCreate(category, token + new string('a', 201)), "Product name is too long (200 characters max)."),
            (NewCreate(category, $"{token} b1") with { Barcode = "123" }, "Barcode must be exactly 13 digits"),
            (NewCreate(category, $"{token} c1") with { CostPrice = -1m }, "Cost price must be between ₱0 and ₱10,000,000."),
            (NewCreate(category, $"{token} p1") with { SellingPrice = 10_000_001m }, "Selling price must be between ₱0 and ₱10,000,000."),
            (NewCreate(category, $"{token} r1") with { ReorderLevel = -1 }, "Reorder level must be between 0 and 1,000,000."),
            (NewCreate(category, $"{token} d1") with { Description = new string('d', 1001) }, "Description is too long (1,000 characters max)."),
            (NewCreate(category, $"{token} i1") with { ImageUrl = "ftp://example.com/a.png" }, "Image URL must start with http:// or https://."),
            (NewCreate(category, $"{token} k1") with { CategoryId = null }, "Pick a category. It sets the product's SKU."),
            (NewCreate(category, $"{token} k2") with { CategoryId = int.MaxValue }, "That category doesn't exist."),
            (NewCreate(category, $"{token} s1") with { SupplierId = int.MaxValue }, "That supplier doesn't exist or is inactive."),
            (NewCreate(category, $"{token} s2") with { SupplierId = inactiveSupplier.Id }, "That supplier doesn't exist or is inactive."),
        };

        foreach (var (request, message) in cases)
        {
            var response = await PostCreateAsync(client, request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.StartsWith(message, await TestSupport.ReadMessageAsync(response));
        }

        Assert.False(await ProductNameExistsAsync(token));
    }

    [Fact]
    public async Task Create_RejectsProductsThatAlreadyExist()
    {
        var s = await NewScenarioAsync();
        var category = await NewCategoryWithPrefixAsync();
        var barcode = RandomBarcode();
        var image = $"https://example.com/{TestSupport.Uid()}.png";
        var original = await CreateViaApiAsync(
            s.Owner, NewCreate(category) with { Barcode = barcode, ImageUrl = image, StoreStocks = [] });
        using var client = _t.ClientFor(s.Manager);

        var sameName = await PostCreateAsync(client, NewCreate(category, $"  {original.Name.ToUpperInvariant()}  "));
        Assert.Equal(HttpStatusCode.Conflict, sameName.StatusCode);
        Assert.Equal("This looks like a product that already exists. Check the highlighted fields.",
            await TestSupport.ReadMessageAsync(sameName));
        var nameFields = await ReadDuplicateFieldsAsync(sameName);
        Assert.Contains("already exists", nameFields["name"]);
        Assert.Contains(original.Sku, nameFields["name"]);

        var sameBarcode = await PostCreateAsync(client, NewCreate(category) with { Barcode = barcode });
        Assert.Equal(HttpStatusCode.Conflict, sameBarcode.StatusCode);
        Assert.Contains("already belongs to", (await ReadDuplicateFieldsAsync(sameBarcode))["barcode"]);

        var sameImage = await PostCreateAsync(client, NewCreate(category) with { ImageUrl = image });
        Assert.Equal(HttpStatusCode.Conflict, sameImage.StatusCode);
        Assert.Contains("already uses this image", (await ReadDuplicateFieldsAsync(sameImage))["imageUrl"]);

        var everything = await PostCreateAsync(client, NewCreate(category, original.Name) with { Barcode = barcode, ImageUrl = image });
        Assert.Equal(new[] { "barcode", "imageUrl", "name" }, (await ReadDuplicateFieldsAsync(everything)).Keys.OrderBy(k => k).ToArray());
    }

    [Fact]
    public async Task Create_AllowsTheSharedPlaceholderImageOnManyProducts()
    {
        var s = await NewScenarioAsync();
        var category = await NewCategoryWithPrefixAsync();
        const string placeholder =
            "https://readdy.ai/api/search-image?query=plain%20retail%20product%20placeholder&width=400&height=400";

        await CreateViaApiAsync(s.Owner, NewCreate(category) with { ImageUrl = placeholder, StoreStocks = [] });
        await CreateViaApiAsync(s.Owner, NewCreate(category) with { ImageUrl = placeholder, StoreStocks = [] });
    }

    [Fact]
    public async Task Create_DoesNotRevealAnotherStoresPendingProductWhenItIsADuplicate()
    {
        var a = await NewScenarioAsync();
        var b = await NewScenarioAsync();
        var category = await NewCategoryWithPrefixAsync();
        var pending = await CreateViaApiAsync(a.Manager, NewCreate(category));

        using var managerB = _t.ClientFor(b.Manager);
        var hidden = await PostCreateAsync(managerB, NewCreate(category, pending.Name));
        Assert.Equal(HttpStatusCode.Conflict, hidden.StatusCode);
        Assert.Equal("A product with this name already exists.", (await ReadDuplicateFieldsAsync(hidden))["name"]);

        using var owner = _t.ClientFor(a.Owner);
        var revealed = await PostCreateAsync(owner, NewCreate(category, pending.Name));
        Assert.Contains(pending.Sku, (await ReadDuplicateFieldsAsync(revealed))["name"]);
    }

    [Fact]
    public async Task Create_ConcurrentRequestsGetUniqueSequentialSkus()
    {
        var s = await NewScenarioAsync();
        var category = await NewCategoryWithPrefixAsync();

        var skus = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
            (await CreateViaApiAsync(s.Owner, NewCreate(category) with { StoreStocks = [] })).Sku));

        Assert.Equal(
            Enumerable.Range(1, 5).Select(n => $"{category.SkuPrefix}-{n:D4}").ToArray(),
            skus.OrderBy(x => x).ToArray());
    }

    [Fact]
    public async Task Create_ConcurrentRequestsWithTheSameBarcodeOnlyLetOneThrough()
    {
        var s = await NewScenarioAsync();
        var category = await NewCategoryWithPrefixAsync();
        var barcode = RandomBarcode();

        var statuses = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            using var client = _t.ClientFor(s.Owner);
            var request = NewCreate(category) with { Barcode = barcode, StoreStocks = [] };
            return (await PostCreateAsync(client, request)).StatusCode;
        }));

        Assert.Equal(1, statuses.Count(x => x == HttpStatusCode.Created));
        Assert.Equal(3, statuses.Count(x => x == HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task Create_RollsBackTheProductAndThePrefixWhenSavingFails()
    {
        var s = await NewScenarioAsync();
        var category = await _t.CreateCategoryAsync("Rollback " + TestSupport.Uid());
        var name = NewToken();

        await using var failing = _t.WithFailingAudit("Product created");
        using (var client = _t.ClientFor(s.Owner, host: failing))
        {
            var response = await PostCreateAsync(client, NewCreate(category, name) with { StoreStocks = [] });
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        }

        Assert.False(await ProductNameExistsAsync(name));
        await using (var db = _t.NewDb())
            Assert.Null((await db.Categories.AsNoTracking().SingleAsync(c => c.Id == category.Id)).SkuPrefix);

        var retry = await CreateViaApiAsync(s.Owner, NewCreate(category, name) with { StoreStocks = [] });
        Assert.EndsWith("-0001", retry.Sku);
    }
}
