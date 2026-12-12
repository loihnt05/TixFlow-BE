using TixFlow.Domain.Booking;
using TixFlow.Domain.Events;

namespace TixFlow.Api.Modules.Booking;

public static partial class BookingModule
{
    public sealed record CreateHoldRequest(
        Guid EventSessionId,
        IReadOnlyList<HoldSelectionRequest> Items,
        HoldQuote? Quote = null);

    public sealed record HoldQuote(decimal TotalAmount, string Currency, int HoldDurationMinutes);

    public sealed record HoldSelectionRequest(
        Guid TicketTypeId,
        InventoryMode InventoryMode,
        int Quantity,
        IReadOnlyList<Guid>? SeatIds);

    public sealed record CancelHoldRequest(string Reason);
}

internal sealed record CanonicalHoldRequest(
    Guid EventSessionId,
    IReadOnlyList<CanonicalHoldItem> Items,
    BookingModule.HoldQuote? Quote);

internal sealed record CanonicalHoldItem(
    Guid TicketTypeId,
    InventoryMode InventoryMode,
    int Quantity,
    IReadOnlyList<Guid> SeatIds);

internal sealed class MutableCanonicalItem(
    Guid ticketTypeId,
    InventoryMode inventoryMode,
    int quantity,
    List<Guid> seatIds)
{
    public Guid TicketTypeId { get; } = ticketTypeId;
    public InventoryMode InventoryMode { get; } = inventoryMode;
    public int Quantity { get; set; } = quantity;
    public List<Guid> SeatIds { get; } = seatIds;
}

internal sealed record SessionLockReference(Guid Id, Guid EventId);

internal sealed record IdempotencyClaim(IdempotencyRecord Record, bool IsNew);

internal sealed record HoldDto(
    Guid Id,
    Guid EventSessionId,
    HoldStatus Status,
    string Currency,
    decimal TotalAmount,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    Guid? OrderId,
    IReadOnlyList<HoldItemDto> Items,
    long Version);

internal sealed record HoldItemDto(
    Guid Id,
    Guid TicketTypeId,
    InventoryMode InventoryMode,
    int Quantity,
    decimal UnitPrice,
    decimal LineTotal,
    IReadOnlyList<Guid> SeatIds,
    int MaxPerOrderSnapshot);

internal class BookingProblemException(
    int status,
    string code,
    string detail,
    bool retryable = false) : Exception(detail)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string Detail { get; } = detail;
    public bool Retryable { get; } = retryable;
}

internal sealed class PersistedBookingProblemException(
    int status,
    string code,
    string detail) : BookingProblemException(status, code, detail);
