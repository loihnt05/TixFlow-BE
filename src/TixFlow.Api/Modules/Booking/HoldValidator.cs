using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Events;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Booking.BookingIdempotencySupport;

namespace TixFlow.Api.Modules.Booking;

internal static class HoldValidator
{
    public static decimal CalculateTotalAmount(
        IReadOnlyList<CanonicalHoldItem> selections,
        IReadOnlyDictionary<Guid, TicketType> ticketTypes)
    {
        decimal totalAmount = 0;
        foreach (CanonicalHoldItem selection in selections)
        {
            TicketType ticketType = ticketTypes[selection.TicketTypeId];
            try
            {
                totalAmount = checked(totalAmount + (ticketType.Price * selection.Quantity));
            }
            catch (OverflowException)
            {
                throw Validation("The hold total exceeds the supported monetary range.");
            }
        }

        if (totalAmount > 999999999999.99m)
        {
            throw Validation("The hold total exceeds the supported monetary range.");
        }

        return totalAmount;
    }

    public static void ValidateSaleState(
        Event eventItem,
        EventSession session,
        IReadOnlyList<CanonicalHoldItem> selections,
        IReadOnlyDictionary<Guid, TicketType> ticketTypes,
        DateTimeOffset decisionTime)
    {
        if (eventItem.Status != EventStatus.Published
            || session.Status is SessionStatus.Cancelled or SessionStatus.Completed)
        {
            throw new BookingProblemException(
                StatusCodes.Status409Conflict,
                "EVENT_NOT_ON_SALE",
                "The event or session is not available for new holds.");
        }

        foreach (CanonicalHoldItem selection in selections)
        {
            TicketType ticketType = ticketTypes[selection.TicketTypeId];
            DateTimeOffset? effectiveStart = Max(eventItem.SaleStartsAtUtc, ticketType.SaleStartsAtUtc);
            DateTimeOffset effectiveEnd = Min(
                session.StartsAtUtc,
                eventItem.SaleEndsAtUtc,
                ticketType.SaleEndsAtUtc);
            if ((effectiveStart.HasValue && decisionTime < effectiveStart.Value)
                || decisionTime >= effectiveEnd)
            {
                throw new BookingProblemException(
                    StatusCodes.Status409Conflict,
                    "SALES_WINDOW_CLOSED",
                    "The sales window is closed for one or more selected ticket types.");
            }
        }
    }

    public static async Task ValidateSelectionsAsync(
        IReadOnlyList<CanonicalHoldItem> selections,
        IReadOnlyDictionary<Guid, TicketType> ticketTypes,
        IReadOnlyDictionary<Guid, Seat> seats,
        TixFlowDbContext db,
        CancellationToken cancellationToken)
    {
        foreach (CanonicalHoldItem selection in selections)
        {
            TicketType ticketType = ticketTypes[selection.TicketTypeId];
            if (ticketType.InventoryMode != selection.InventoryMode)
            {
                throw new BookingProblemException(
                    StatusCodes.Status422UnprocessableEntity,
                    "INVENTORY_MODE_MISMATCH",
                    "The requested inventory mode does not match the ticket type.");
            }

            if (selection.Quantity > ticketType.MaxPerOrder)
            {
                throw new BookingProblemException(
                    StatusCodes.Status422UnprocessableEntity,
                    "ORDER_LIMIT_EXCEEDED",
                    $"Ticket type {ticketType.Id} allows at most {ticketType.MaxPerOrder} tickets per hold.");
            }

            if (selection.InventoryMode == InventoryMode.GeneralAdmission)
            {
                if (selection.SeatIds.Count != 0)
                {
                    throw Validation("General admission selections cannot contain seat IDs.");
                }

                continue;
            }

            if (selection.SeatIds.Count != selection.Quantity)
            {
                throw Validation("Reserved seating quantity must equal the number of selected seats.");
            }

            foreach (Guid seatId in selection.SeatIds)
            {
                Seat seat = seats[seatId];
                if (!seat.IsActive
                    || seat.EventSessionId != ticketType.EventSessionId
                    || seat.TicketTypeId != ticketType.Id)
                {
                    throw new BookingProblemException(
                        StatusCodes.Status409Conflict,
                        "SEAT_UNAVAILABLE",
                        "One or more selected seats are inactive or do not belong to the ticket type.");
                }
            }
        }

        if (seats.Count > 0)
        {
            Guid[] seatIds = seats.Keys.ToArray();
            bool occupied = await db.SeatAllocations.AnyAsync(
                item => seatIds.Contains(item.SeatId)
                    && (item.Status == SeatAllocationStatus.Held
                        || item.Status == SeatAllocationStatus.Sold),
                cancellationToken);
            if (occupied)
            {
                throw new BookingProblemException(
                    StatusCodes.Status409Conflict,
                    "SEAT_UNAVAILABLE",
                    "One or more selected seats are already held or sold.");
            }
        }
    }

    private static DateTimeOffset? Max(DateTimeOffset? left, DateTimeOffset? right)
    {
        if (!left.HasValue) return right;
        if (!right.HasValue) return left;
        return left.Value >= right.Value ? left : right;
    }

    private static DateTimeOffset Min(
        DateTimeOffset required,
        DateTimeOffset? first,
        DateTimeOffset? second)
    {
        DateTimeOffset result = required;
        if (first.HasValue && first.Value < result) result = first.Value;
        if (second.HasValue && second.Value < result) result = second.Value;
        return result;
    }
}
