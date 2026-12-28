using Microsoft.AspNetCore.Authorization;
using Pana.Api.Domain.Common;
using Microsoft.AspNetCore.Mvc;
using Pana.Api.Application.Analytics;
using Pana.Api.Application.Products;
using Pana.Api.Application.Sales;
using Pana.Api.Web.ViewModels;

namespace Pana.Api.Web.Controllers;

[Authorize(Roles = "Admin")]
[Route("reports")]
public class ReportsController : Controller
{
    [HttpGet("")]
    public async Task<IActionResult> Index(
        [FromServices] IAnalyticsService analyticsService,
        [FromServices] ISalesService salesService,
        [FromServices] IProductService productService,
        [FromQuery] string? period = "today",
        CancellationToken ct = default)
    {
        var today = BusinessClock.Today;
        var (from, to, periodLabel) = period switch
        {
            "yesterday" => (today.AddDays(-1), today.AddDays(-1), "Ayer"),
            "week" => (today.AddDays(-6), today, "Últimos 7 días"),
            "month" => (today.AddDays(-29), today, "Últimos 30 días"),
            _ => (today, today, "Hoy")
        };

        // Get analytics data
        var trends = await analyticsService.GetSalesTrendsAsync(from, to, ct);
        var sales = await salesService.GetAllAsync(ct);

        // Filter sales to period
        var periodSales = sales
            .Where(s => BusinessClock.ToLocal(s.CreatedAt).Date >= from && BusinessClock.ToLocal(s.CreatedAt).Date <= to)
            .ToList();

        var completedSales = periodSales.Where(s => s.Status is "Completed" or "Delivered").ToList();

        // Previous period of the same length, for growth comparison
        var prevFrom = from.AddDays(-(to - from).Days - 1);
        var prevTo = from.AddDays(-1);
        var prevTrends = await analyticsService.GetSalesTrendsAsync(prevFrom, prevTo, ct);

        var prevTotalSales = prevTrends.VentasTotales;
        var prevTotalTrans = prevTrends.TotalTransacciones;

        var salesGrowth = prevTotalSales > 0
            ? ((trends.VentasTotales - prevTotalSales) / prevTotalSales) * 100
            : 0m;
        var transGrowth = prevTotalTrans > 0
            ? ((decimal)(trends.TotalTransacciones - prevTotalTrans) / prevTotalTrans) * 100
            : 0m;

        var metrics = new ReportsMetricsViewModel(
            TotalSales: trends.VentasTotales,
            TotalTransactions: trends.TotalTransacciones,
            TotalCustomers: completedSales.Select(s => s.Id).Distinct().Count(), // proxy
            NetProfit: 0, // Integration point — P&L data not yet available via direct service
            SalesGrowthPct: Math.Round(salesGrowth, 1),
            TransactionGrowthPct: Math.Round(transGrowth, 1),
            CustomerGrowthPct: 0, // Integration point
            ProfitGrowthPct: 0  // Integration point
        );

        var dailyTrend = trends.DailyTrend.Select(d => new DailyTrendPointViewModel(
            d.Date, d.Label, d.Ventas, d.Transacciones
        )).ToList();

        // Top products from completed sales
        var productSalesMap = completedSales
            .SelectMany(s => s.Items.Where(i => !i.IsVoided))
            .GroupBy(i => i.ProductId)
            .Select(g => new { ProductId = g.Key, TotalQty = g.Sum(i => i.Quantity), TotalOrders = g.Count() })
            .OrderByDescending(x => x.TotalQty)
            .Take(6)
            .ToList();

        var productIds = productSalesMap.Select(x => x.ProductId).ToList();
        var allProducts = await productService.GetAllAsync(ct);
        var productDict = allProducts.ToDictionary(p => p.Id);

        var topProducts = productSalesMap.Select(x =>
        {
            productDict.TryGetValue(x.ProductId, out var p);
            return new TopProductViewModel(
                x.ProductId,
                p?.Name ?? "Producto desconocido",
                p?.ProductType ?? "",
                x.TotalOrders,
                x.TotalQty
            );
        }).ToList();

        var allOrders = sales.Select((s, i) => new OrderHistoryItemViewModel(
            s.Id, i + 1, s.CreatedAt,
            s.CustomerName is not null ? $"{s.CustomerName} — #{s.Id.ToString()[..8]}" : $"Venta #{s.Id.ToString()[..8]}",
            s.Status,
            s.TotalAmount,
            s.PaymentStatus,
            s.OrderType,
            s.CustomerName
        )).ToList();

        ViewData["Title"] = "Reportes";
        ViewData["ActiveNav"] = "reports";

        // BCG Matrix (last 30 days)
        var bcgFrom = today.AddDays(-29);
        var bcgTo = today;
        var bcg = await analyticsService.GetBcgMatrixAsync(bcgFrom, bcgTo, ct);
        var bcgProducts = bcg.Products.Select(p => new BcgProductViewModel(
            p.ProductId, p.ProductName, p.UnitsSold, p.Revenue,
            p.Quadrant, p.Strategy, BcgProductViewModel.GetIcon(p.Quadrant))).ToList();

        var vm = new ReportsViewModel(
            periodLabel, from, to, metrics, dailyTrend, topProducts, allOrders, bcgProducts);
        return View(vm);
    }
}
