using System.Globalization;
using backend_stockpilot.Controllers;
using backend_stockpilot.Models;

namespace StockPilot.UnitTests;

public class ProductsControllerTests
{
    private static decimal D(string value) => decimal.Parse(value, CultureInfo.InvariantCulture);

    private static ProductsController.Fields Valid(
        string name = "Coca Cola 1L",
        string? barcode = null,
        string cost = "60",
        string price = "100",
        int reorder = 5,
        string? imageUrl = null,
        string? description = null) =>
        ProductsController.ToFields(name, "BEV-0001", barcode, 1, null, D(cost), D(price), reorder, imageUrl, description, true);

    [Theory]
    [InlineData(ApprovalStatus.Pending, true, "Pending")]
    [InlineData(ApprovalStatus.Pending, false, "Pending")]
    [InlineData(ApprovalStatus.Rejected, true, "Rejected")]
    [InlineData(ApprovalStatus.Rejected, false, "Rejected")]
    [InlineData(ApprovalStatus.Approved, true, "Active")]
    [InlineData(ApprovalStatus.Approved, false, "Inactive")]
    [InlineData(ApprovalStatus.NotRequired, true, "Active")]
    [InlineData(ApprovalStatus.NotRequired, false, "Inactive")]
    public void StatusOf_CombinesApprovalAndActiveFlag(ApprovalStatus approval, bool isActive, string expected)
    {
        Assert.Equal(expected, ProductsController.StatusOf(approval, isActive));
    }

    [Theory]
    [InlineData("60", "100", "40.0")]
    [InlineData("66.66", "100", "33.3")]
    [InlineData("1", "3", "66.7")]
    [InlineData("120", "100", "-20.0")]
    [InlineData("99.9", "200", "50.1")]
    [InlineData("10", "0", "0")]
    [InlineData("0", "100", "100.0")]
    public void MarginOf_IsAPercentageOfThePriceRoundedAwayFromZero(string cost, string price, string expected)
    {
        Assert.Equal(D(expected), ProductsController.MarginOf(D(cost), D(price)));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("plain", "plain")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("line1\nline2", "\"line1\nline2\"")]
    [InlineData("=SUM(A1:A9)", "'=SUM(A1:A9)")]
    [InlineData("+1", "'+1")]
    [InlineData("-1", "'-1")]
    [InlineData("@cmd", "'@cmd")]
    [InlineData("=a,b", "\"'=a,b\"")]
    [InlineData("safe=value", "safe=value")]
    public void Csv_QuotesCellsAndNeutralisesFormulas(string? input, string expected)
    {
        Assert.Equal(expected, ProductsController.Csv(input));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(" x ", "x")]
    public void Blank_TrimsAndTurnsEmptyIntoNull(string? input, string? expected)
    {
        Assert.Equal(expected, ProductsController.Blank(input));
    }

    [Theory]
    [InlineData("2.345", "2.35")]
    [InlineData("2.344", "2.34")]
    [InlineData("10.005", "10.01")]
    [InlineData("-2.345", "-2.35")]
    public void Round_UsesAwayFromZero(string input, string expected)
    {
        Assert.Equal(D(expected), ProductsController.Round(D(input)));
    }

    [Fact]
    public void ToFields_NormalisesTextAndNumbers()
    {
        var f = ProductsController.ToFields(
            "  Coca   Cola \t 1L  ", " bev-0001 ", "  ", 0, -3, D("10.005"), D("99.999"), 5, "   ", "  Cold drink  ", false);

        Assert.Equal("Coca Cola 1L", f.Name);
        Assert.Equal("BEV-0001", f.Sku);
        Assert.Null(f.Barcode);
        Assert.Null(f.CategoryId);
        Assert.Null(f.SupplierId);
        Assert.Equal(10.01m, f.Cost);
        Assert.Equal(100.00m, f.Price);
        Assert.Null(f.ImageUrl);
        Assert.Equal("Cold drink", f.Description);
        Assert.False(f.AvailableInPos);
    }

    [Fact]
    public void ToFields_KeepsPositiveIdsAndHandlesNulls()
    {
        var f = ProductsController.ToFields(null, null, " 4805000000002 ", 7, 9, 1m, 2m, 3, null, null, true);

        Assert.Equal("", f.Name);
        Assert.Equal("", f.Sku);
        Assert.Equal("4805000000002", f.Barcode);
        Assert.Equal(7, f.CategoryId);
        Assert.Equal(9, f.SupplierId);
    }

    [Fact]
    public void Validate_AcceptsAValidProduct()
    {
        Assert.Null(ProductsController.Validate(Valid()));
        Assert.Null(ProductsController.Validate(Valid(barcode: "4805000000002", imageUrl: "https://example.com/a.png")));
    }

    [Fact]
    public void Validate_NameRules()
    {
        Assert.Equal("Product name is required.", ProductsController.Validate(Valid(name: "   ")));
        Assert.Equal("Product name is too long (200 characters max).", ProductsController.Validate(Valid(name: new string('a', 201))));
        Assert.Null(ProductsController.Validate(Valid(name: new string('a', 200))));
    }

    [Theory]
    [InlineData("123456789012")]
    [InlineData("12345678901234")]
    [InlineData("480500000000A")]
    [InlineData("4805 000000002")]
    public void Validate_RejectsBarcodesThatAreNotThirteenDigits(string barcode)
    {
        var error = ProductsController.Validate(Valid(barcode: barcode));

        Assert.NotNull(error);
        Assert.StartsWith("Barcode must be exactly 13 digits", error);
    }

    [Fact]
    public void Validate_AllowsAnUnchangedLegacyBarcode()
    {
        Assert.Null(ProductsController.Validate(Valid(barcode: "LEGACY-1"), currentBarcode: "LEGACY-1"));
        Assert.NotNull(ProductsController.Validate(Valid(barcode: "LEGACY-2"), currentBarcode: "LEGACY-1"));
    }

    [Theory]
    [InlineData("-0.01", "100", "Cost price must be between ₱0 and ₱10,000,000.")]
    [InlineData("10000001", "100", "Cost price must be between ₱0 and ₱10,000,000.")]
    [InlineData("60", "-0.01", "Selling price must be between ₱0 and ₱10,000,000.")]
    [InlineData("60", "10000001", "Selling price must be between ₱0 and ₱10,000,000.")]
    public void Validate_PriceBounds(string cost, string price, string expected)
    {
        Assert.Equal(expected, ProductsController.Validate(Valid(cost: cost, price: price)));
    }

    [Fact]
    public void Validate_AcceptsPricesAtTheLimits()
    {
        Assert.Null(ProductsController.Validate(Valid(cost: "0", price: "0")));
        Assert.Null(ProductsController.Validate(Valid(cost: "10000000", price: "10000000")));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(1_000_000, true)]
    [InlineData(1_000_001, false)]
    public void Validate_ReorderLevelBounds(int reorder, bool valid)
    {
        var error = ProductsController.Validate(Valid(reorder: reorder));

        Assert.Equal(valid, error is null);
        if (!valid) Assert.Equal("Reorder level must be between 0 and 1,000,000.", error);
    }

    [Fact]
    public void Validate_DescriptionLimit()
    {
        Assert.Null(ProductsController.Validate(Valid(description: new string('d', 1000))));
        Assert.Equal("Description is too long (1,000 characters max).",
            ProductsController.Validate(Valid(description: new string('d', 1001))));
    }

    [Theory]
    [InlineData("https://example.com/a.png", true)]
    [InlineData("http://example.com/a.png", true)]
    [InlineData("ftp://example.com/a.png", false)]
    [InlineData("not a url", false)]
    [InlineData("javascript:alert(1)", false)]
    public void Validate_ImageUrlMustBeHttpOrHttps(string url, bool valid)
    {
        var error = ProductsController.Validate(Valid(imageUrl: url));

        Assert.Equal(valid, error is null);
        if (!valid) Assert.Equal("Image URL must start with http:// or https://.", error);
    }

    [Fact]
    public void Validate_ImageUrlLengthLimit()
    {
        var error = ProductsController.Validate(Valid(imageUrl: "https://example.com/" + new string('a', 490)));

        Assert.Equal("Image URL is too long (500 characters max).", error);
    }

    [Theory]
    [InlineData("Beverages", "BEV")]
    [InlineData("beverages", "BEV")]
    [InlineData("Home & Hardware", "HWH")]
    [InlineData("Health & Pharmacy", "HLT")]
    [InlineData("Electronics", "ELE")]
    public void PrefixCandidates_StartWithTheDefaultPrefixForKnownCategories(string category, string expected)
    {
        Assert.Equal(expected, ProductsController.PrefixCandidates(category).First());
    }

    [Fact]
    public void PrefixCandidates_FallBackToLettersAndConsonants()
    {
        Assert.Equal(new[] { "SNA", "SNC" }, ProductsController.PrefixCandidates("Snacks").Take(2).ToArray());
        Assert.Equal(new[] { "CAT", "CTF" }, ProductsController.PrefixCandidates("Cat-2 Food!").Take(2).ToArray());
    }

    [Fact]
    public void PrefixCandidates_PadShortNamesAndHandleNamesWithoutLetters()
    {
        Assert.Equal("GOX", ProductsController.PrefixCandidates("Go").First());
        Assert.Equal("PRD", ProductsController.PrefixCandidates("123").First());
    }

    [Fact]
    public void PrefixCandidates_AlwaysHaveManyThreeLetterOptions()
    {
        var all = ProductsController.PrefixCandidates("Snacks").ToList();

        Assert.True(all.Distinct().Count() > 600);
        Assert.All(all, c =>
        {
            Assert.Equal(3, c.Length);
            Assert.Equal(c.ToUpperInvariant(), c);
        });
    }

    [Theory]
    [InlineData("abc", 5, "abc")]
    [InlineData("abcde", 5, "abcde")]
    [InlineData("abcdef", 5, "abcd…")]
    public void Truncate_KeepsTheResultWithinTheLimit(string input, int max, string expected)
    {
        var result = ProductsController.Truncate(input, max);

        Assert.Equal(expected, result);
        Assert.True(result.Length <= max);
    }

    [Theory]
    [InlineData("1234.5", "₱1,234.50")]
    [InlineData("0", "₱0.00")]
    [InlineData("99.999", "₱100.00")]
    public void Money_FormatsPesosWithTwoDecimals(string value, string expected)
    {
        Assert.Equal(expected, ProductsController.Money(D(value)));
    }
}