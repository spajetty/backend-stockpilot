using backend_stockpilot.Models;

namespace backend_stockpilot.Dtos.Dashboard;

public record MetricDto(decimal Value, decimal? ChangePct);

public record DashboardSummaryDto(MetricDto Revenue, MetricDto Orders, MetricDto AverageOrder, MetricDto GrossProfit);

public record TrendPointDto(string Date, decimal Revenue, int Orders);

public record CategoryRevenueDto(string Category, decimal Revenue);

public record RecentSaleDto(int Id, string SaleNumber, string CashierName, decimal Total,
    PaymentMethod PaymentMethod, SalePaymentStatus PaymentStatus, DateTime CreatedAt);

public record TopProductDto(int? ProductId, string Name, string? Sku, int UnitsSold, decimal Revenue);

public record DashboardDto(
    DashboardSummaryDto Summary,
    List<TrendPointDto> Trend,
    string TrendBucket,
    List<CategoryRevenueDto> Categories,
    List<RecentSaleDto> RecentSales,
    List<TopProductDto> TopProducts);