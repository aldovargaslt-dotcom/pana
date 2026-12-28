using Microsoft.EntityFrameworkCore;
using Pana.Api.Domain.Common;
using Pana.Api.Domain.Inventory;
using Pana.Api.Domain.Production;
using Pana.Api.Domain.Sales;
using Pana.Api.Infrastructure.Data;

namespace Pana.Api.Application.Analytics;

/// <summary>
/// Final sale states — sales that count as completed for analytics.
/// </summary>
file static class FinalSaleStatuses
{
    public static readonly string[] Values = [Sale.Statuses.Delivered, Sale.Statuses.Completed];
}

public interface IAnalyticsService
{
    Task<PlSummaryDto> GetProfitLossAsync(DateTime from, DateTime to, CancellationToken ct = default);
    Task<WasteAnalysisDto> GetWasteAnalysisAsync(DateTime from, DateTime to, CancellationToken ct = default);
    Task<SalesTrendsDto> GetSalesTrendsAsync(DateTime from, DateTime to, CancellationToken ct = default);
    Task<BcgMatrixDto> GetBcgMatrixAsync(DateTime from, DateTime to, CancellationToken ct = default);
}

public class AnalyticsService : IAnalyticsService
{
    private readonly PanaDbContext _db;

    public AnalyticsService(PanaDbContext db)
    {
        _db = db;
    }

    public async Task<PlSummaryDto> GetProfitLossAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        var fromDate = BusinessClock.StartOfDayUtc(from);
        var toDate = BusinessClock.StartOfDayUtc(to.Date.AddDays(1)); // inclusive end

        // ── Fetch completed (delivered) sales in range ──
        var sales = await _db.Sales
            .Where(s => FinalSaleStatuses.Values.Contains(s.Status)
                     && s.CreatedAt >= fromDate
                     && s.CreatedAt < toDate)
            .Include(s => s.Items)
            .OrderBy(s => s.CreatedAt)
            .ToListAsync(ct);

        // ── Fetch all raw materials for cost calculation ──
        // Inactive ones too: a recipe that still uses one still costs money
        var materials = await _db.RawMaterials.ToDictionaryAsync(m => m.Id, ct);

        // ── Build recipe cost map ──
        var recipeCostMap = new Dictionary<Guid, decimal>(); // recipeId → costPerUnit
        var allRecipes = await _db.Recipes
            .Where(r => r.IsActive)
            .Include(r => r.Ingredients)
            .ToListAsync(ct);

        // Several recipes can point to the same product: the latest one gives its cost
        var recipeProductMap = allRecipes
            .Where(r => r.ProductId != null)
            .GroupBy(r => r.ProductId!.Value)
            .ToDictionary(g => g.Key, g => g.MaxBy(r => r.UpdatedAt ?? r.CreatedAt)!);

        foreach (var recipe in allRecipes)
        {
            var rawCost = recipe.Ingredients.Sum(i =>
            {
                if (!materials.TryGetValue(i.MaterialId, out var material))
                    return 0m;
                return UnitConversion.CalculateIngredientCost(i.Qty, i.Unit, material.BaseUnit, material.CostPerBaseUnit);
            });
            var totalCost = rawCost + (recipe.LaborCostPerUnit * recipe.Yield) + recipe.EnergyCost
                          + (rawCost * recipe.OverheadPct / 100m);
            var costPerUnit = recipe.Yield > 0 ? totalCost / recipe.Yield : 0;
            recipeCostMap[recipe.Id] = costPerUnit;
        }

        // ── Aggregate by product ──
        var productMap = new Dictionary<Guid, (string Name, int Qty, decimal Ingreso, decimal COGS)>();
        foreach (var sale in sales)
        {
            foreach (var item in sale.Items.Where(i => !i.IsVoided))
            {
                if (!productMap.ContainsKey(item.ProductId))
                    productMap[item.ProductId] = (item.ProductName, 0, 0, 0);

                var cogsPerUnit = 0m;
                if (recipeProductMap.TryGetValue(item.ProductId, out var recipe))
                    recipeCostMap.TryGetValue(recipe.Id, out cogsPerUnit);

                var entry = productMap[item.ProductId];
                productMap[item.ProductId] = (
                    entry.Name,
                    entry.Qty + item.Quantity,
                    entry.Ingreso + item.LineTotal,
                    entry.COGS + (cogsPerUnit * item.Quantity)
                );
            }
        }

        var totalIngresos = sales.Sum(s => s.TotalAmount);
        var totalCOGS = productMap.Values.Sum(p => p.COGS);
        var utilidadBruta = totalIngresos - totalCOGS;
        var margenBrutoPct = totalIngresos > 0 ? (utilidadBruta / totalIngresos) * 100 : 0;

        var productBreakdown = productMap
            .Select(kvp => new PlProductBreakdownDto(
                kvp.Key,
                kvp.Value.Name,
                kvp.Value.Qty,
                kvp.Value.Ingreso,
                kvp.Value.COGS,
                kvp.Value.Qty > 0 ? kvp.Value.COGS / kvp.Value.Qty : 0,
                kvp.Value.Ingreso - kvp.Value.COGS,
                kvp.Value.Ingreso > 0 ? ((kvp.Value.Ingreso - kvp.Value.COGS) / kvp.Value.Ingreso) * 100 : 0
            ))
            .OrderByDescending(p => p.Ingreso)
            .ToList();

        var dailySales = sales
            .GroupBy(s => BusinessClock.ToLocal(s.CreatedAt).Date)
            .Select(g => new PlDailySaleDto(
                g.Key,
                g.Key.ToString("ddd dd/MM"),
                g.Sum(s => s.TotalAmount),
                g.Count()
            ))
            .OrderBy(d => d.Date)
            .ToList();

        return new PlSummaryDto(totalIngresos, totalCOGS, utilidadBruta, margenBrutoPct, productBreakdown, dailySales, from, to);
    }

    public async Task<WasteAnalysisDto> GetWasteAnalysisAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        var fromDate = BusinessClock.StartOfDayUtc(from);
        var toDate = BusinessClock.StartOfDayUtc(to.Date.AddDays(1));

        // ── Production in (what was made) ──
        var productionMovements = await _db.InventoryMovements
            .Where(m => m.MovementType == InventoryMovement.Types.ProductionIn
                     && m.CreatedAt >= fromDate && m.CreatedAt < toDate)
            .GroupBy(m => m.ProductId)
            .Select(g => new { ProductId = g.Key, Total = g.Sum(m => m.Quantity) })
            .ToListAsync(ct);

        // ── Waste out (what was wasted) ──
        var wasteMovements = await _db.InventoryMovements
            .Where(InventoryMovement.IsWaste)
            .Where(m => m.CreatedAt >= fromDate && m.CreatedAt < toDate)
            .ToListAsync(ct);

        // ── Initial stock of each day: it is also part of what could be wasted ──
        var firstDay = BusinessClock.DateLabel(from);
        var lastDay = BusinessClock.DateLabel(to);
        var inicialByProduct = await _db.DailyProductions
            .Where(d => d.IsClosed && d.Date >= firstDay && d.Date <= lastDay)
            .SelectMany(d => d.Lines)
            .GroupBy(l => l.ProductId)
            .Select(g => new { ProductId = g.Key, Total = g.Sum(l => l.Inicial) })
            .ToDictionaryAsync(x => x.ProductId, x => x.Total, ct);

        // ── Product lookup ──
        var allProductIds = productionMovements.Select(p => p.ProductId)
            .Concat(wasteMovements.Select(w => w.ProductId))
            .Distinct()
            .ToList();
        var products = await _db.Products
            .Where(p => allProductIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, ct);

        // ── Waste category lookup ──
        var wasteCategoryIds = wasteMovements
            .Where(w => w.WasteCategoryId.HasValue)
            .Select(w => w.WasteCategoryId!.Value)
            .Distinct()
            .ToList();
        var wasteCategories = await _db.WasteCategories
            .Where(w => wasteCategoryIds.Contains(w.Id))
            .ToDictionaryAsync(w => w.Id, w => w.Name, ct);

        var prodByProduct = productionMovements.ToDictionary(p => p.ProductId, p => p.Total);
        var wasteByProduct = wasteMovements
            .GroupBy(w => w.ProductId)
            .ToDictionary(g => g.Key, g => new
            {
                Total = -g.Sum(w => w.Quantity),
                TopCategoryId = g.Where(w => w.WasteCategoryId.HasValue)
                    .GroupBy(w => w.WasteCategoryId!.Value)
                    .OrderByDescending(x => -x.Sum(w => w.Quantity))
                    .FirstOrDefault()?.Key
            });

        var allIds = new HashSet<Guid>(prodByProduct.Keys);
        foreach (var id in wasteByProduct.Keys) allIds.Add(id);

        var totalProducido = prodByProduct.Values.Sum();
        var totalMerma = wasteByProduct.Values.Sum(w => w.Total);

        var productStats = allIds
            .Select(id =>
            {
                products.TryGetValue(id, out var product);
                prodByProduct.TryGetValue(id, out var prod);
                var waste = wasteByProduct.GetValueOrDefault(id);
                var mermaQty = waste?.Total ?? 0;
                var costoPorUnidad = product?.Cost ?? 0;
                // WasteRate = waste / (initial + produced), see design/production-module.md
                var available = inicialByProduct.GetValueOrDefault(id) + prod;
                var mermaPct = available > 0 ? mermaQty / available * 100 : 0;
                var topCategory = waste?.TopCategoryId is { } catId && wasteCategories.TryGetValue(catId, out var catName)
                    ? catName : null;

                return new WasteProductStatDto(
                    id,
                    product?.Name ?? "(desconocido)",
                    prod,
                    mermaQty,
                    Math.Round(mermaPct, 1),
                    costoPorUnidad,
                    mermaQty * costoPorUnidad,
                    topCategory
                );
            })
            .OrderByDescending(p => p.Merma)
            .ToList();

        var eficiencia = totalProducido > 0 ? ((totalProducido - totalMerma) / totalProducido) * 100 : 0;
        var costoTotalMerma = productStats.Sum(p => p.CostoTotalMerma);

        return new WasteAnalysisDto(totalProducido, totalMerma, Math.Round(eficiencia, 1), costoTotalMerma, productStats, from, to);
    }

    public async Task<SalesTrendsDto> GetSalesTrendsAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        var fromDate = BusinessClock.StartOfDayUtc(from);
        var toDate = BusinessClock.StartOfDayUtc(to.Date.AddDays(1));

        var sales = await _db.Sales
            .Where(s => FinalSaleStatuses.Values.Contains(s.Status)
                     && s.CreatedAt >= fromDate && s.CreatedAt < toDate)
            .OrderBy(s => s.CreatedAt)
            .ToListAsync(ct);

        var ventasTotales = sales.Sum(s => s.TotalAmount);
        var totalTransacciones = sales.Count;
        var ticketPromedio = totalTransacciones > 0 ? ventasTotales / totalTransacciones : 0;

        // Payment methods — note: Sale entity doesn't have PaymentMethod yet,
        // so we default to "Efectivo" until that field is added
        var paymentMethods = new List<PaymentMethodBreakdownDto>
        {
            new("General", sales.Count, ventasTotales)
        };

        var dailyTrend = sales
            .GroupBy(s => BusinessClock.ToLocal(s.CreatedAt).Date)
            .Select(g => new DailyTrendPointDto(
                g.Key,
                g.Key.ToString("ddd dd/MM"),
                g.Sum(s => s.TotalAmount),
                g.Count(),
                g.Count() > 0 ? g.Sum(s => s.TotalAmount) / g.Count() : 0
            ))
            .OrderBy(d => d.Date)
            .ToList();

        return new SalesTrendsDto(ventasTotales, totalTransacciones, ticketPromedio, paymentMethods, dailyTrend, from, to);
    }

    public async Task<BcgMatrixDto> GetBcgMatrixAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        var fromDate = BusinessClock.StartOfDayUtc(from);
        var toDate = BusinessClock.StartOfDayUtc(to.Date.AddDays(1));
        var periodDays = (to.Date - from.Date).Days + 1;
        var prevFrom = BusinessClock.StartOfDayUtc(from.Date.AddDays(-periodDays));

        // Current period sales
        var currentSales = await _db.Sales
            .Where(s => FinalSaleStatuses.Values.Contains(s.Status)
                     && s.CreatedAt >= fromDate && s.CreatedAt < toDate)
            .Include(s => s.Items)
            .ToListAsync(ct);

        // Previous period sales
        var prevSales = await _db.Sales
            .Where(s => FinalSaleStatuses.Values.Contains(s.Status)
                     && s.CreatedAt >= prevFrom && s.CreatedAt < fromDate)
            .Include(s => s.Items)
            .ToListAsync(ct);

        // Aggregate by product
        var currentByProduct = currentSales
            .SelectMany(s => s.Items.Where(i => !i.IsVoided))
            .GroupBy(i => i.ProductId)
            .ToDictionary(g => g.Key, g => (
                Name: g.First().ProductName,
                Qty: g.Sum(i => (decimal)i.Quantity),
                Revenue: g.Sum(i => i.LineTotal)
            ));

        var prevByProduct = prevSales
            .SelectMany(s => s.Items.Where(i => !i.IsVoided))
            .GroupBy(i => i.ProductId)
            .ToDictionary(g => g.Key, g => g.Sum(i => (decimal)i.Quantity));

        if (currentByProduct.Count == 0)
            return new BcgMatrixDto([], from, to, 0, 0);

        var avgSales = currentByProduct.Values.Average(p => p.Qty);

        var growthRates = new Dictionary<Guid, decimal>();
        foreach (var (productId, curr) in currentByProduct)
        {
            var prevQty = prevByProduct.GetValueOrDefault(productId, 0m);
            growthRates[productId] = prevQty > 0
                ? ((curr.Qty - prevQty) / prevQty) * 100m
                : 100m;
        }
        var avgGrowth = growthRates.Values.Average();

        var products = currentByProduct
            .Select(kvp =>
            {
                var relativeShare = avgSales > 0 ? kvp.Value.Qty / avgSales : 0m;
                var growth = growthRates.GetValueOrDefault(kvp.Key, 0m);
                var quadrant = BcgProductDto.DeriveQuadrant(relativeShare, growth, avgGrowth);
                return new BcgProductDto(
                    kvp.Key, kvp.Value.Name, kvp.Value.Qty, kvp.Value.Revenue,
                    Math.Round(relativeShare, 2), Math.Round(growth, 1),
                    quadrant, BcgProductDto.DeriveStrategy(quadrant));
            })
            .OrderByDescending(p => p.Quadrant == "Star" ? 4
                : p.Quadrant == "CashCow" ? 3
                : p.Quadrant == "QuestionMark" ? 2 : 1)
            .ThenByDescending(p => p.Revenue)
            .ToList();

        return new BcgMatrixDto(products, from, to, Math.Round(avgSales, 2), Math.Round(avgGrowth, 1));
    }
}
