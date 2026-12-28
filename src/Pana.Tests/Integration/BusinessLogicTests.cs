using Microsoft.EntityFrameworkCore;
using Pana.Api.Application.Analytics;
using Pana.Api.Application.Inventory;
using Pana.Api.Application.Operations;
using Pana.Api.Application.Production;
using Pana.Api.Application.Sales;
using Pana.Api.Domain.Common;
using Pana.Api.Domain.Inventory;
using Pana.Api.Domain.Operations;
using Pana.Api.Domain.Production;
using Pana.Api.Domain.Products;
using Pana.Api.Domain.Sales;
using Pana.Api.Infrastructure.Data;

namespace Pana.Tests.Integration;

public class BusinessLogicTests : IDisposable
{
    private static readonly Guid UserId = Guid.NewGuid();
    private readonly FakeTenantContext _tenant = new();
    private readonly PanaDbContext _db;
    private readonly InventoryService _inventory;
    private readonly SalesService _sales;
    private readonly RecipeService _recipes;
    private readonly RawMaterialService _materials;
    private readonly ProductionCaptureService _production;
    private readonly AnalyticsService _analytics;
    private readonly Product _concha;

    public BusinessLogicTests()
    {
        _db = new PanaDbContext(
            new DbContextOptionsBuilder<PanaDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, _tenant);
        _inventory = new InventoryService(_db, _tenant);
        _sales = new SalesService(_db, _tenant, new DomainEventDispatcher());
        _recipes = new RecipeService(_db, _tenant);
        _materials = new RawMaterialService(_db, _tenant);
        _production = new ProductionCaptureService(_db, _tenant);
        _analytics = new AnalyticsService(_db);

        _concha = new Product(_tenant.TenantId, "Concha", "CON", 20m, 5m);
        _db.Products.Add(_concha);
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private async Task<decimal> StockAsync() =>
        (await _inventory.GetStockLevelsAsync()).SingleOrDefault(s => s.ProductId == _concha.Id)?.CurrentStock ?? 0;

    // ── Inventory ─────────────────────────────────────────────

    [Theory]
    [InlineData(4)]
    [InlineData(0)]
    [InlineData(15)]
    public async Task Adjust_LeavesTheCountedStock(int counted)
    {
        await _inventory.StockInAsync(new StockInRequest(_concha.Id, 10));

        await _inventory.AdjustAsync(new AdjustmentRequest(_concha.Id, counted));

        Assert.Equal(counted, await StockAsync());
    }

    [Fact]
    public async Task CancelCompletedSale_ReturnsStockOnlyOnce()
    {
        await _inventory.StockInAsync(new StockInRequest(_concha.Id, 10));
        var sale = await _sales.CreateAsync(new CreateSaleRequest([new(_concha.Id, 20m, 3)]));
        await _sales.ConfirmAsync(sale.Id);
        await _inventory.DeductForSaleAsync(_concha.Id, 3, sale.Id);
        Assert.Equal(7, await StockAsync());

        await _sales.CancelAsync(sale.Id);
        var handler = new SaleCancelledInventoryHandler(_inventory);
        await handler.HandleAsync(new SaleCancelledEvent(sale.Id, _tenant.TenantId), default);
        await handler.HandleAsync(new SaleCancelledEvent(sale.Id, _tenant.TenantId), default);

        Assert.Equal(10, await StockAsync());
    }

    // ── Production day ────────────────────────────────────────

    [Fact]
    public async Task ReopenAndClose_RecordsOnlyTheDifference()
    {
        await AddEventAsync(ProductionEvent.Types.Inicial, 5);
        await AddEventAsync(ProductionEvent.Types.Produccion, 20);
        await _production.CloseTodayAsync(UserId);
        Assert.Equal(20, await StockAsync());

        await _production.ReopenTodayAsync();
        await AddEventAsync(ProductionEvent.Types.Produccion, 10);
        await AddEventAsync(ProductionEvent.Types.Devolucion, 2);
        var closed = await _production.CloseTodayAsync(UserId);

        Assert.Equal(28, await StockAsync());
        var line = Assert.Single(closed.Lines);
        Assert.Equal((5m, 30m, 2m), (line.Inicial, line.Produccion, line.Devolucion));
    }

    [Fact]
    public async Task LoweringACapturedLineAfterReopening_LowersTheStock()
    {
        await UpsertLineAsync(produccion: 20);
        await _production.CloseTodayAsync(UserId);
        await _production.ReopenTodayAsync();
        await UpsertLineAsync(produccion: 12);
        await _production.CloseTodayAsync(UserId);

        Assert.Equal(12, await StockAsync());
    }

    [Fact]
    public async Task WasteAnalysis_CountsRecordedWaste_OverInitialPlusProduced()
    {
        await AddEventAsync(ProductionEvent.Types.Inicial, 10);
        await AddEventAsync(ProductionEvent.Types.Produccion, 40);
        await _production.CloseTodayAsync(UserId);
        // Waste recorded before this fix (StockOut with a category) and after it
        _db.InventoryMovements.Add(new InventoryMovement(_tenant.TenantId, _concha.Id,
            InventoryMovement.Types.StockOut, 3, wasteCategoryId: Guid.NewGuid()));
        _db.InventoryMovements.Add(new InventoryMovement(_tenant.TenantId, _concha.Id,
            InventoryMovement.Types.ProductionOut, 2));
        // A plain stock-out is not waste
        _db.InventoryMovements.Add(new InventoryMovement(_tenant.TenantId, _concha.Id,
            InventoryMovement.Types.StockOut, 7));
        await _db.SaveChangesAsync();

        var waste = await _analytics.GetWasteAnalysisAsync(BusinessClock.Today, BusinessClock.Today);

        Assert.Equal(5, waste.TotalMerma);
        Assert.Equal(10m, Assert.Single(waste.Products).MermaPct); // 5 / (10 + 40)
    }

    // ── Pre-orders ────────────────────────────────────────────

    [Theory]
    [InlineData(100, Sale.PaymentStatuses.Paid)]
    [InlineData(40, Sale.PaymentStatuses.PartiallyPaid)]
    [InlineData(0, Sale.PaymentStatuses.Unpaid)]
    public async Task PreOrder_PaymentStatusComparesDepositWithTotal(int deposit, string expected)
    {
        var sale = await CreatePreOrderAsync(deposit);

        Assert.Equal(expected, sale.PaymentStatus);
    }

    [Fact]
    public async Task RecordPayment_CannotExceedTheBalance()
    {
        var sale = await CreatePreOrderAsync(40);

        await Assert.ThrowsAsync<ArgumentException>(() => _sales.RecordPaymentAsync(sale.Id, 60.01m));
        await _sales.RecordPaymentAsync(sale.Id, 60m);

        var paid = await _sales.GetByIdAsync(sale.Id);
        Assert.Equal((Sale.PaymentStatuses.Paid, 0m), (paid!.PaymentStatus, paid.BalanceDue));
    }

    [Fact]
    public async Task PreOrder_ScheduledWithoutOffset_IsBakeryTime()
    {
        var sale = await CreatePreOrderAsync(0, new DateTime(2026, 12, 30, 9, 0, 0));

        Assert.Equal(DateTimeKind.Utc, sale.ScheduledDate!.Value.Kind);
        Assert.Equal(9, BusinessClock.ToLocal(sale.ScheduledDate.Value).Hour);
    }

    [Fact]
    public void DepositAboveTotal_IsRejected()
    {
        var request = new CreateSaleRequest([new(_concha.Id, 20m, 1)], DepositAmount: 21m);

        Assert.False(new CreateSaleRequestValidator().Validate(request).IsValid);
    }

    // ── Recipes and costs ─────────────────────────────────────

    [Theory]
    [InlineData("kg")]
    [InlineData("g")]
    public async Task RecipeCost_IsTheSameWhateverTheBaseUnit(string baseUnit)
    {
        var flour = await CreateFlourAsync(baseUnit, 20m);
        var recipe = await CreateRecipeAsync("Concha", flour.Id);
        Assert.Equal(2m, recipe.CostPerUnit); // 100 g at $20 per kg

        Assert.Equal(2m, (await _recipes.RecalculateCostsAsync(recipe.Id))!.CostPerUnit);

        await SellAsync(1);
        var pl = await _analytics.GetProfitLossAsync(BusinessClock.Today, BusinessClock.Today);
        Assert.Equal(2m, pl.TotalCOGS);
    }

    [Fact]
    public async Task ChangingAMaterialPrice_UpdatesItsRecipes()
    {
        var flour = await CreateFlourAsync("g", 20m);
        var recipe = await CreateRecipeAsync("Concha", flour.Id);

        await _materials.UpdateAsync(flour.Id, FlourRequest("g", 40m));

        Assert.Equal(4m, (await _recipes.GetByIdAsync(recipe.Id))!.CostPerUnit);
    }

    [Fact]
    public async Task RenamingARecipe_KeepsItsProduct()
    {
        var flour = await CreateFlourAsync("g", 20m);
        var recipe = await CreateRecipeAsync("Concha", flour.Id);

        var updated = await _recipes.UpdateAsync(recipe.Id, new UpdateRecipeRequest(Name: "Concha chica", Yield: 2));

        Assert.Equal(_concha.Id, updated!.ProductId);
        Assert.Equal((2m, "pza"), (updated.Yield, updated.YieldUnit));
    }

    [Fact]
    public async Task ProfitLoss_AcceptsTwoRecipesForTheSameProduct()
    {
        var flour = await CreateFlourAsync("g", 20m);
        await CreateRecipeAsync("Concha", flour.Id);
        await CreateRecipeAsync("Concha de otra forma", flour.Id);
        await SellAsync(1);

        var pl = await _analytics.GetProfitLossAsync(BusinessClock.Today, BusinessClock.Today);

        Assert.Equal(2m, pl.TotalCOGS);
    }

    [Fact]
    public async Task RepeatedRecipeName_IsRejected()
    {
        var flour = await CreateFlourAsync("g", 20m);
        await CreateRecipeAsync("Concha", flour.Id);

        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateRecipeAsync("Concha", flour.Id));
    }

    // ── The bakery's day ──────────────────────────────────────

    [Fact]
    public void AnEveningSale_BelongsToTheSameDay()
    {
        var sevenPm = BusinessClock.ToUtc(new DateTime(2026, 12, 28, 19, 0, 0));

        Assert.Equal(29, sevenPm.Day); // already tomorrow in UTC
        Assert.Equal(28, BusinessClock.ToLocal(sevenPm).Day);
        Assert.InRange(sevenPm,
            BusinessClock.StartOfDayUtc(new DateTime(2026, 12, 28)),
            BusinessClock.StartOfDayUtc(new DateTime(2026, 12, 29)).AddTicks(-1));
    }

    // ── Helpers ───────────────────────────────────────────────

    private Task<ProductionEventDto> AddEventAsync(string type, decimal quantity) =>
        _production.AddEventAsync(new AddProductionEventRequest(_concha.Id, "Concha", type, quantity, null), UserId);

    private Task<DailyProductionDto> UpsertLineAsync(decimal produccion) =>
        _production.UpsertTodayAsync(new UpsertDailyProductionRequest([new(_concha.Id, "Concha", 0, produccion, 0)]));

    private Task<SaleDto> CreatePreOrderAsync(decimal deposit, DateTime? scheduled = null) =>
        _sales.CreateAsync(new CreateSaleRequest([new(_concha.Id, 100m, 1)], OrderType: Sale.OrderTypes.PreOrder,
            ScheduledDate: scheduled ?? DateTime.UtcNow.AddDays(1), DepositAmount: deposit));

    private async Task SellAsync(int quantity)
    {
        var sale = await _sales.CreateAsync(new CreateSaleRequest([new(_concha.Id, 20m, quantity)]));
        await _sales.ConfirmAsync(sale.Id);
    }

    private static RawMaterialRequest FlourRequest(string baseUnit, decimal price) =>
        new("Harina", RawMaterial.Categories.Flours, "kg", price, 1, baseUnit, 100);

    private Task<RawMaterialDto> CreateFlourAsync(string baseUnit, decimal price) =>
        _materials.CreateAsync(FlourRequest(baseUnit, price));

    private Task<RecipeDto> CreateRecipeAsync(string name, Guid materialId) =>
        _recipes.CreateAsync(new CreateRecipeRequest(name, 1, "pza", ProductId: _concha.Id,
            Ingredients: [new(materialId, 100, "g")]));
}
