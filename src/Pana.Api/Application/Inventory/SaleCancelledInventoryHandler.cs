namespace Pana.Api.Application.Inventory;

using Pana.Api.Domain.Common;
using Pana.Api.Domain.Sales;

/// <summary>
/// Listens for cancelled sales and puts their products back in stock.
/// </summary>
public class SaleCancelledInventoryHandler : IDomainEventHandler<SaleCancelledEvent>
{
    private readonly IInventoryService _inventoryService;

    public SaleCancelledInventoryHandler(IInventoryService inventoryService)
    {
        _inventoryService = inventoryService;
    }

    public Task HandleAsync(SaleCancelledEvent domainEvent, CancellationToken ct) =>
        _inventoryService.ReturnForCancelledSaleAsync(domainEvent.SaleId, ct);
}
