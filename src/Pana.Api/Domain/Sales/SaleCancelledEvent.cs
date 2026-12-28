namespace Pana.Api.Domain.Sales;

using Pana.Api.Domain.Common;

/// <summary>
/// Raised when a sale that already deducted inventory is cancelled.
/// </summary>
public record SaleCancelledEvent(Guid SaleId, Guid TenantId) : IDomainEvent
{
    public DateTime OccurredAt { get; } = DateTime.UtcNow;
}
