using System.Net;
using System.Text;

namespace StockPilot.IntegrationTests;

public partial class ProductsIntegrationTests
{
    private const string ExportHeader =
        "Name,SKU,Barcode,Category,Supplier,Cost price,Selling price,Margin %,Stock,Reorder level,Status";

    private static async Task<(HttpResponseMessage Response, byte[] Bytes, string[] Lines)> ExportAsync(
        HttpClient client, string query = "")
    {
        var response = await client.GetAsync("/api/products/export" + query);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        var text = bytes.Length >= 3 ? Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3) : "";
        var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        return (response, bytes, lines);
    }

    [Fact]
    public async Task Export_ReturnsACsvFileWithABomAndHeader()
    {
        var s = await NewScenarioAsync();
        using var client = _t.ClientFor(s.Manager);

        var (response, bytes, lines) = await ExportAsync(client, "?search=" + NewToken());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray());
        var disposition = response.Content.Headers.ContentDisposition!;
        Assert.StartsWith("stockpilot-products-", (disposition.FileNameStar ?? disposition.FileName)!.Trim('"'));
        Assert.Equal(ExportHeader, Assert.Single(lines));
    }

    [Fact]
    public async Task Export_WritesOneRowPerProductWithPricingAndStock()
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        var category = await _t.CreateCategoryAsync($"Cat {token}");
        var supplier = await _t.CreateSupplierAsync($"Supplier {token}");
        var barcode = RandomBarcode();
        var product = await _t.CreateProductAsync(
            $"{token} Export", price: 100m, cost: 60m, reorder: 5,
            category: category, supplierId: supplier.Id, barcode: barcode);
        await _t.SetStockAsync(s.Store.Id, product.Id, 7);

        using var client = _t.ClientFor(s.Manager);
        var (_, _, lines) = await ExportAsync(client, $"?search={token}");

        Assert.Equal(2, lines.Length);
        Assert.Equal(
            $"{token} Export,{product.Sku},{barcode},Cat {token},Supplier {token},60.00,100.00,40.0,7,5,Active",
            lines[1]);
    }

    [Fact]
    public async Task Export_AppliesTheSameFiltersAndSortAsTheList()
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        await _t.CreateProductAsync($"{token} B");
        await _t.CreateProductAsync($"{token} A");
        await _t.CreateProductAsync($"{token} Off", isActive: false);

        using var client = _t.ClientFor(s.Manager);

        var (_, _, sorted) = await ExportAsync(client, $"?search={token}&status=active&sortBy=name&sortDir=desc");
        Assert.Equal(new[] { $"{token} B", $"{token} A" }, sorted.Skip(1).Select(l => l.Split(',')[0]).ToArray());

        var (_, _, inactive) = await ExportAsync(client, $"?search={token}&status=inactive");
        Assert.Single(inactive.Skip(1));
        Assert.EndsWith(",Inactive", inactive[1]);
    }

    [Fact]
    public async Task Export_QuotesCellsAndNeutralisesSpreadsheetFormulas()
    {
        var s = await NewScenarioAsync();
        var token = NewToken();
        await _t.CreateProductAsync($"=1+1 {token}");
        await _t.CreateProductAsync($"{token}, Inc");

        using var client = _t.ClientFor(s.Manager);
        var (_, _, lines) = await ExportAsync(client, $"?search={token}&sortBy=name&sortDir=desc");

        Assert.Equal(3, lines.Length);
        Assert.StartsWith($"\"{token}, Inc\",", lines[1]);
        Assert.StartsWith($"'=1+1 {token},", lines[2]);
    }

    [Fact]
    public async Task Export_RejectsAnUnknownStatus()
    {
        var s = await NewScenarioAsync();
        using var client = _t.ClientFor(s.Manager);

        var response = await client.GetAsync("/api/products/export?status=archived");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Unknown status.", await TestSupport.ReadMessageAsync(response));
    }
}
