using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using backend_stockpilot.Data;
using backend_stockpilot.Hubs;
using backend_stockpilot.Models;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Moq;

namespace StockPilot.IntegrationTests;

internal sealed record Actor(int Id, string Email, string Name, UserRole Role, int? StoreId);

internal sealed class TestSupport(CustomWebApplicationFactory factory)
{
    public const string StoreContextHeader = "X-Store-Id";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public AppDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(factory.DbConnectionString)
            .Options;
        return new AppDbContext(options);
    }

    public static string Uid(int length = 8) =>
        Guid.NewGuid().ToString("N")[..length].ToUpperInvariant();

    public async Task<Store> CreateStoreAsync(bool isActive = true)
    {
        await using var db = NewDb();
        var store = new Store
        {
            Code = "T" + Uid(6),
            Name = "Test Store " + Uid(6),
            IsActive = isActive,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.Stores.Add(store);
        await db.SaveChangesAsync();
        return store;
    }

    public async Task<Actor> CreateUserAsync(UserRole role, int? storeId)
    {
        var uid = Uid();
        await using var db = NewDb();
        var user = new User
        {
            Email = $"{role}.{uid}@tests.local".ToLowerInvariant(),
            PasswordHash = "not-a-real-hash",
            FirstName = role.ToString(),
            Surname = uid,
            Role = role,
            IsActive = true,
            IsFirstLogin = false,
            StoreId = storeId,
            CreatedAt = DateTime.UtcNow,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return new Actor(user.Id, user.Email, $"{role} {uid}", role, storeId);
    }

    public async Task<Supplier> CreateSupplierAsync(string? name = null, bool isActive = true)
    {
        await using var db = NewDb();
        var supplier = new Supplier
        {
            Name = name ?? "Supplier " + Uid(),
            IsActive = isActive,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.Suppliers.Add(supplier);
        await db.SaveChangesAsync();
        return supplier;
    }

    public async Task<Category> CreateCategoryAsync(string? name = null, string? skuPrefix = null)
    {
        await using var db = NewDb();
        var category = new Category { Name = name ?? "Category " + Uid(), SkuPrefix = skuPrefix, CreatedAt = DateTime.UtcNow };
        db.Categories.Add(category);
        await db.SaveChangesAsync();
        return category;
    }

    public async Task<Product> CreateProductAsync(
        string? name = null,
        decimal price = 100m,
        decimal cost = 60m,
        int reorder = 5,
        bool isActive = true,
        ApprovalStatus approval = ApprovalStatus.NotRequired,
        int? requestedByStoreId = null,
        Category? category = null,
        string? barcode = null,
        string? sku = null,
        string? description = null,
        string? rejectionReason = null,
        int pendingOpeningStock = 0,
        int? supplierId = null,
        bool availableInPos = true,
        string? imageUrl = null)
    {
        await using var db = NewDb();
        var product = new Product
        {
            Name = name ?? "Test Product " + Uid(),
            Sku = sku ?? "SKU-" + Uid(),
            Barcode = barcode,
            Description = description,
            ImageUrl = imageUrl,
            SupplierId = supplierId,
            AvailableInPos = availableInPos,
            PendingOpeningStock = pendingOpeningStock,
            RejectionReason = rejectionReason,
            CategoryId = category?.Id,
            SellingPrice = price,
            CostPrice = cost,
            ReorderLevel = reorder,
            IsActive = isActive,
            Approval = approval,
            RequestedByStoreId = requestedByStoreId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }

    public async Task SetStockAsync(int storeId, int productId, int quantity, int? reorderOverride = null)
    {
        await using var db = NewDb();
        db.InventoryLevels.Add(new InventoryLevel
        {
            StoreId = storeId,
            ProductId = productId,
            QuantityOnHand = quantity,
            ReorderLevelOverride = reorderOverride,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    public async Task<int?> GetStockAsync(int storeId, int productId)
    {
        await using var db = NewDb();
        var level = await db.InventoryLevels.AsNoTracking()
            .FirstOrDefaultAsync(i => i.StoreId == storeId && i.ProductId == productId);
        return level?.QuantityOnHand;
    }

    public static string Token(Actor user)
    {
        var claims = new List<Claim>
        {
            new("sub", user.Id.ToString()),
            new("email", user.Email),
            new("name", user.Name),
            new("role", user.Role.ToString()),
        };
        if (user.StoreId is int storeId) claims.Add(new Claim("store_id", storeId.ToString()));

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(CustomWebApplicationFactory.JwtKey));
        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Issuer = CustomWebApplicationFactory.JwtIssuer,
            Audience = CustomWebApplicationFactory.JwtAudience,
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
        };
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    public HttpClient ClientFor(Actor user, int? storeContext = null, WebApplicationFactory<Program>? host = null)
    {
        WebApplicationFactory<Program> target = host ?? factory;
        var client = target.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(user));
        if (storeContext is int storeId)
            client.DefaultRequestHeaders.Add(StoreContextHeader, storeId.ToString());
        return client;
    }

    public HttpClient Anonymous() => factory.CreateClient();

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        var value = await response.Content.ReadFromJsonAsync<T>(Json);
        return value ?? throw new InvalidOperationException("Empty response body.");
    }

    public static async Task<string> ReadMessageAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("message").GetString() ?? "";
    }

    public async Task<(HubConnection Connection, TaskCompletionSource<JsonElement> FirstMessage)> ListenAsync(
        Actor user, int storeId, WebApplicationFactory<Program>? host = null)
    {
        WebApplicationFactory<Program> target = host ?? factory;
        var received = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);

        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(target.Server.BaseAddress, "/hubs/stock"), options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => target.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult<string?>(Token(user));
            })
            .Build();

        connection.On<JsonElement>("stockChanged", payload => received.TrySetResult(payload));

        await connection.StartAsync();
        await connection.InvokeAsync("JoinStore", storeId);
        return (connection, received);
    }

    public static async Task<JsonElement?> WaitForAsync(TaskCompletionSource<JsonElement> message, TimeSpan timeout)
    {
        var finished = await Task.WhenAny(message.Task, Task.Delay(timeout));
        return finished == message.Task ? await message.Task : null;
    }

    public static (int ProductId, int Quantity) ReadChange(JsonElement payload, int index)
    {
        var properties = payload[index].EnumerateObject().ToList();
        return (properties[0].Value.GetInt32(), properties[1].Value.GetInt32());
    }

    public WebApplicationFactory<Program> WithFailingAudit(string auditAction) =>
        factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.ConfigureDbContext<AppDbContext>(o =>
                    o.AddInterceptors(new FailOnAuditActionInterceptor(auditAction)))));

    public (WebApplicationFactory<Program> Host, Mock<IClientProxy> Proxy) WithBrokenHub()
    {
        var proxy = new Mock<IClientProxy>();
        proxy
            .Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated hub failure."));
        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns(proxy.Object);
        var hubContext = new Mock<IHubContext<StockHub>>();
        hubContext.SetupGet(h => h.Clients).Returns(clients.Object);

        var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton(hubContext.Object)));
        return (host, proxy);
    }
}

internal sealed class FailOnAuditActionInterceptor(string action) : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        var matches = eventData.Context!.ChangeTracker.Entries<AuditLog>()
            .Any(e => e.State == EntityState.Added && e.Entity.Action == action);

        if (matches)
            throw new InvalidOperationException("Simulated failure while saving.");

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}