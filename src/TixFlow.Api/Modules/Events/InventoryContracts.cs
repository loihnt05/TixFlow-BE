using TixFlow.Domain.Events;

namespace TixFlow.Api.Modules.Events;

internal sealed record TicketTypeRequest(
    string Name,
    string Code,
    string? Description,
    decimal Price,
    InventoryMode InventoryMode,
    int Capacity,
    int MaxPerOrder = 10,
    DateTimeOffset? SaleStartsAtUtc = null,
    DateTimeOffset? SaleEndsAtUtc = null,
    SeatRequest[]? Seats = null);

internal sealed record TicketTypeUpdateRequest(
    string Name,
    string Code,
    string? Description,
    decimal Price,
    int MaxPerOrder,
    DateTimeOffset? SaleStartsAtUtc,
    DateTimeOffset? SaleEndsAtUtc,
    long Version);

internal sealed record CapacityRequest(int Capacity, long Version);

internal sealed record SeatMapRequest(long Version, SeatRequest[] Seats);

internal sealed record SeatRequest(
    Guid? Id,
    string Section,
    string RowLabel,
    string SeatNumber,
    bool IsAccessible = false,
    bool IsActive = true);

internal sealed record InventoryResponse(
    Guid Id,
    int TotalQuantity,
    int HeldQuantity,
    int SoldQuantity,
    int AvailableQuantity,
    long Version,
    DateTimeOffset UpdatedAtUtc);

internal sealed record SeatResponse(
    Guid Id,
    Guid EventSessionId,
    Guid TicketTypeId,
    string Section,
    string RowLabel,
    string SeatNumber,
    bool IsAccessible,
    bool IsActive,
    string Status,
    DateTimeOffset CreatedAtUtc);

internal sealed record ManagedTicketTypeResponse(
    Guid Id,
    Guid EventSessionId,
    string Name,
    string Code,
    string? Description,
    decimal Price,
    string Currency,
    string InventoryMode,
    int Capacity,
    int MaxPerOrder,
    DateTimeOffset? SaleStartsAtUtc,
    DateTimeOffset? SaleEndsAtUtc,
    long Version,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    InventoryResponse Inventory,
    SeatResponse[] Seats);

internal sealed record SeatMapResponse(
    Guid TicketTypeId,
    long Version,
    int Capacity,
    long InventoryVersion,
    DateTimeOffset UpdatedAtUtc,
    SeatResponse[] Seats);

internal sealed record TicketAvailabilityResponse(
    Guid Id,
    Guid EventSessionId,
    string Name,
    string Code,
    string? Description,
    decimal Price,
    string Currency,
    string InventoryMode,
    int Capacity,
    int MaxPerOrder,
    DateTimeOffset? SaleStartsAtUtc,
    DateTimeOffset? SaleEndsAtUtc,
    int TotalQuantity,
    int HeldQuantity,
    int SoldQuantity,
    int AvailableQuantity,
    long Version,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset SnapshotAtUtc,
    SeatResponse[] Seats);

internal sealed record SessionAvailabilityResponse(
    Guid EventSessionId,
    long Version,
    DateTimeOffset SnapshotAtUtc,
    TicketAvailabilityResponse[] TicketTypes);

internal sealed record SeatAvailabilityResponse(
    Guid EventSessionId,
    Guid? TicketTypeId,
    DateTimeOffset SnapshotAtUtc,
    SeatResponse[] Seats);
