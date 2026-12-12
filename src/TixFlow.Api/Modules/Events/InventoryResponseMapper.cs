using TixFlow.Domain.Booking;
using TixFlow.Domain.Events;

namespace TixFlow.Api.Modules.Events;

internal static class InventoryResponseMapper
{
    public static ManagedTicketTypeResponse ToManagedResponse(TicketType item) => new(
        item.Id, item.EventSessionId, item.Name, item.Code, item.Description, item.Price, item.Currency,
        item.InventoryMode.ToString(), item.Capacity, item.MaxPerOrder, item.SaleStartsAtUtc,
        item.SaleEndsAtUtc, item.Version, item.CreatedAtUtc, item.UpdatedAtUtc,
        ToInventoryResponse(item.Inventory), item.Seats.OrderBy(seat => seat.Section)
            .ThenBy(seat => seat.RowLabel).ThenBy(seat => seat.SeatNumber).Select(ToSeatResponse).ToArray());

    public static InventoryResponse ToInventoryResponse(TicketInventory item) => new(
        item.Id, item.TotalQuantity, item.HeldQuantity, item.SoldQuantity, item.AvailableQuantity,
        item.Version, item.UpdatedAtUtc);

    public static SeatResponse ToSeatResponse(Seat item) => new(
        item.Id, item.EventSessionId, item.TicketTypeId,
        item.Section, item.RowLabel, item.SeatNumber, item.IsAccessible, item.IsActive,
        SeatStatus(item), item.CreatedAtUtc);

    public static SeatResponse ToPublicSeatResponse(Seat item) => ToSeatResponse(item);

    public static SeatMapResponse ToSeatMapResponse(TicketType item, bool includeInactive) => new(
        item.Id, item.Version, item.Capacity, item.Inventory.Version, item.Inventory.UpdatedAtUtc,
        item.Seats.Where(seat => includeInactive || seat.IsActive).OrderBy(seat => seat.Section)
            .ThenBy(seat => seat.RowLabel).ThenBy(seat => seat.SeatNumber).Select(ToSeatResponse).ToArray());

    public static TicketAvailabilityResponse ToAvailabilityResponse(TicketType item, DateTimeOffset snapshotAt) => new(
        item.Id, item.EventSessionId, item.Name, item.Code, item.Description, item.Price, item.Currency,
        item.InventoryMode.ToString(), item.Capacity, item.MaxPerOrder, item.SaleStartsAtUtc,
        item.SaleEndsAtUtc, item.Inventory.TotalQuantity, item.Inventory.HeldQuantity,
        item.Inventory.SoldQuantity, item.Inventory.AvailableQuantity, item.Inventory.Version,
        item.Inventory.UpdatedAtUtc, snapshotAt,
        item.InventoryMode == InventoryMode.ReservedSeating
            ? item.Seats.Where(seat => seat.IsActive).OrderBy(seat => seat.Section)
                .ThenBy(seat => seat.RowLabel).ThenBy(seat => seat.SeatNumber)
                .Select(ToPublicSeatResponse).ToArray()
            : []);

    public static string SeatStatus(Seat seat)
    {
        if (!seat.IsActive) return "Unavailable";
        if (seat.Allocations.Any(allocation => allocation.Status == SeatAllocationStatus.Sold)) return "Sold";
        if (seat.Allocations.Any(allocation => allocation.Status == SeatAllocationStatus.Held)) return "Held";
        return "Available";
    }

    public static bool IsActiveAllocation(SeatAllocation allocation) =>
        allocation.Status is SeatAllocationStatus.Held or SeatAllocationStatus.Sold;
}
