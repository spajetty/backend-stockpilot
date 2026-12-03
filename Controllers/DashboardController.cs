using backend_stockpilot.Data;
using backend_stockpilot.Dtos.Dashboard;
using backend_stockpilot.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace backend_stockpilot.Controllers;

[ApiController]
[Route("api/dashboard")]
[Authorize(Roles = "Owner,Manager")]
public class DashboardController(AppDbContext db) : ControllerBase
{
    private static readonly TimeSpan PhOffset = TimeSpan.FromHours(8);

    private static DateTime Utc(DateTime local) => DateTime.SpecifyKind(local - PhOffset, DateTimeKind.Utc);

    private static MetricDto Metric(decimal current, decimal previous) =>
        new(current, previous == 0 ? null : Math.Round((current - previous) / previous * 100, 1));

    [HttpGet]
    public async Task<ActionResult<DashboardDto>> Get([FromQuery] string range = "30d", CancellationToken ct = default)
    {
        var today = (DateTime.UtcNow + PhOffset).Date;
        var monthStart = new DateTime(today.Year, today.Month, 1);

        var (start, prevStart, bucket) = range switch
        {
            "7d" => (today.AddDays(-6), today.AddDays(-13), "day"),
            "90d" => (today.AddDays(-89), today.AddDays(-179), "week"),
            "12m" => (monthStart.AddMonths(-11), monthStart.AddMonths(-23), "month"),
            _ => (today.AddDays(-29), today.AddDays(-59), "day"),
        };

        var startUtc = Utc(start);
        var prevStartUtc = Utc(prevStart);
        var toUtc = Utc(today.AddDays(1));

        var sales = await db.Sales.AsNoTracking()
            .Where(s => s.Status == SaleStatus.Completed && s.CreatedAt >= prevStartUtc && s.CreatedAt < toUtc)
            .Select(s => new { s.CreatedAt, s.Total })
            .ToListAsync(ct);

        var refunds = await db.Refunds.AsNoTracking()
            .Where(r => r.CreatedAt >= prevStartUtc && r.CreatedAt < toUtc)
            .Select(r => new { r.CreatedAt, r.Amount })
            .ToListAsync(ct);

        var items = await db.SaleItems.AsNoTracking()
            .Where(i => i.Sale.Status == SaleStatus.Completed && i.Sale.CreatedAt >= prevStartUtc && i.Sale.CreatedAt < toUtc)
            .Select(i => new { i.Sale.CreatedAt, i.ProductId, i.ProductName, i.Sku, i.Quantity, i.LineTotal, i.UnitCost })
            .ToListAsync(ct);

        var categoryByProduct = await db.Products.AsNoTracking()
            .Select(p => new { p.Id, Name = p.Category != null ? p.Category.Name : "Uncategorized" })
            .ToDictionaryAsync(p => p.Id, p => p.Name, ct);

        var recent = await db.Sales.AsNoTracking()
            .OrderByDescending(s => s.CreatedAt)
            .Take(5)
            .Select(s => new RecentSaleDto(s.Id, s.SaleNumber, s.CashierName, s.Total,
                s.PaymentMethod, s.PaymentStatus, s.CreatedAt))
            .ToListAsync(ct);

        var cur = sales.Where(s => s.CreatedAt >= startUtc).ToList();
        var prev = sales.Where(s => s.CreatedAt < startUtc).ToList();
        var curItems = items.Where(i => i.CreatedAt >= startUtc).ToList();
        var prevItems = items.Where(i => i.CreatedAt < startUtc).ToList();

        var curRevenue = cur.Sum(s => s.Total) - refunds.Where(r => r.CreatedAt >= startUtc).Sum(r => r.Amount);
        var prevRevenue = prev.Sum(s => s.Total) - refunds.Where(r => r.CreatedAt < startUtc).Sum(r => r.Amount);
        var curAvg = cur.Count == 0 ? 0 : Math.Round(cur.Sum(s => s.Total) / cur.Count, 2);
        var prevAvg = prev.Count == 0 ? 0 : Math.Round(prev.Sum(s => s.Total) / prev.Count, 2);
        var curProfit = curItems.Sum(i => i.LineTotal - i.UnitCost * i.Quantity);
        var prevProfit = prevItems.Sum(i => i.LineTotal - i.UnitCost * i.Quantity);

        var summary = new DashboardSummaryDto(
            Metric(curRevenue, prevRevenue),
            Metric(cur.Count, prev.Count),
            Metric(curAvg, prevAvg),
            Metric(curProfit, prevProfit));

        DateTime Key(DateTime d) => bucket switch
        {
            "week" => start.AddDays((d - start).Days / 7 * 7),
            "month" => new DateTime(d.Year, d.Month, 1),
            _ => d,
        };

        var grouped = cur
            .GroupBy(s => Key((s.CreatedAt + PhOffset).Date))
            .ToDictionary(g => g.Key, g => (Revenue: g.Sum(s => s.Total), Orders: g.Count()));

        var trend = new List<TrendPointDto>();
        for (var d = start; d <= today; d = bucket switch
        {
            "week" => d.AddDays(7),
            "month" => d.AddMonths(1),
            _ => d.AddDays(1),
        })
        {
            var (revenue, orders) = grouped.TryGetValue(d, out var v) ? v : (0m, 0);
            trend.Add(new TrendPointDto(d.ToString("yyyy-MM-dd"), revenue, orders));
        }

        var categories = curItems
            .GroupBy(i => i.ProductId is int id && categoryByProduct.TryGetValue(id, out var name) ? name : "Uncategorized")
            .Select(g => new CategoryRevenueDto(g.Key, g.Sum(i => i.LineTotal)))
            .OrderByDescending(c => c.Revenue)
            .ToList();

        var top = curItems
            .GroupBy(i => new { i.ProductId, i.ProductName, i.Sku })
            .Select(g => new TopProductDto(g.Key.ProductId, g.Key.ProductName, g.Key.Sku,
                g.Sum(i => i.Quantity), g.Sum(i => i.LineTotal)))
            .OrderByDescending(p => p.Revenue)
            .Take(5)
            .ToList();

        return new DashboardDto(summary, trend, bucket, categories, recent, top);
    }
}