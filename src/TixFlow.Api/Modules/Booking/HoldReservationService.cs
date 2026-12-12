using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Events;
using TixFlow.Domain.Identity;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Booking.BookingIdempotencySupport;

namespace TixFlow.Api.Modules.Booking;

internal static class HoldReservationService
{
    public static async Task<Guid> ExecuteCreateHoldAsync(
        CanonicalHoldRequest request,
        User user,
        string createHoldScope,
        string idempotencyKey,
        TixFlowDbContext db,
        BookingOptions options,
        Guid? admissionQueueId,
        CancellationToken cancellationToken)
    {
        SessionLockReference? sessionReference = await db.EventSessions
            .AsNoTracking()
            .Where(item => item.Id == request.EventSessionId)
            .Select(item => new SessionLockReference(item.Id, item.EventId))
            .SingleOrDefaultAsync(cancellationToken);
        if (sessionReference is null)
        {
            throw NotFound();
        }

        Event? eventItem = await db.Events
            .FromSqlInterpolated($"SELECT * FROM events WHERE id = {sessionReference.EventId} FOR SHARE")
            .SingleOrDefaultAsync(cancellationToken);
        EventSession? session = await db.EventSessions
            .FromSqlInterpolated($"SELECT * FROM event_sessions WHERE id = {request.EventSessionId} FOR SHARE")
            .SingleOrDefaultAsync(cancellationToken);
        if (eventItem is null || session is null)
        {
            throw NotFound();
        }

        // Shared parent locks allow independent holds while still excluding catalog changes.
        // Inventory is reserved by the conditional UPDATE below, in stable type order.
        Guid[] typeIds = request.Items.Select(item => item.TicketTypeId).Order().ToArray();
        var ticketTypes = await db.TicketTypes
            .FromSqlInterpolated($"SELECT * FROM ticket_types WHERE id = ANY({typeIds}) ORDER BY id FOR SHARE")
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        foreach (Guid ticketTypeId in typeIds)
        {
            if (!ticketTypes.TryGetValue(ticketTypeId, out TicketType? ticketType) || ticketType.EventSessionId != session.Id)
            {
                throw NotFound();
            }
        }

        Guid[] requestedSeatIds = request.Items
            .SelectMany(item => item.SeatIds)
            .Order()
            .ToArray();
        var seats = requestedSeatIds.Length == 0 ? new Dictionary<Guid, Seat>() : await db.Seats
            .FromSqlInterpolated($"SELECT * FROM seats WHERE id = ANY({requestedSeatIds}) ORDER BY id FOR UPDATE")
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        if (seats.Count != requestedSeatIds.Length) throw NotFound();

        DateTimeOffset decisionTime = await DatabaseTimeAsync(db, cancellationToken);
        ValidateSaleState(eventItem, session, request.Items, ticketTypes, decisionTime);
        await ValidateSelectionsAsync(request.Items, ticketTypes, seats, db, cancellationToken);

        decimal totalAmount = CalculateTotalAmount(request.Items, ticketTypes);

        // Compare under the same ticket-type locks as reservation; a preflight check alone races price changes.
        if (request.Quote is { } quote && (quote.TotalAmount != totalAmount
            || quote.HoldDurationMinutes != options.HoldDurationMinutes
            || ticketTypes.Values.Any(t => t.Currency != quote.Currency)))
            throw new BookingProblemException(409, "QUOTE_CHANGED", "Giá hoặc thời hạn giữ vé đã thay đổi. Vui lòng chuẩn bị và xác nhận lại.");

        DateTimeOffset expiresAt = decisionTime.AddMinutes(options.HoldDurationMinutes);
        string holdIdempotencyDigest = HoldRequestCanonicalizer.Sha256($"{user.Id:N}:{createHoldScope}:{idempotencyKey}");
        var hold = new Hold(
            user.Id,
            session.Id,
            holdIdempotencyDigest,
            totalAmount,
            decisionTime,
            expiresAt,
            admissionQueueId);
        db.Holds.Add(hold);

        foreach (CanonicalHoldItem selection in request.Items.OrderBy(item => item.TicketTypeId))
        {
            TicketType ticketType = ticketTypes[selection.TicketTypeId];
            int affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE ticket_inventories
                SET held_quantity = held_quantity + {selection.Quantity},
                    version = version + 1,
                    updated_at_utc = {decisionTime}
                WHERE ticket_type_id = {selection.TicketTypeId}
                  AND total_quantity - held_quantity - sold_quantity >= {selection.Quantity}
                """, cancellationToken);
            if (affected != 1)
            {
                throw new BookingProblemException(
                    StatusCodes.Status409Conflict,
                    "INSUFFICIENT_CAPACITY",
                    "The requested ticket quantity is no longer available.");
            }

            var holdItem = new HoldItem(
                hold.Id,
                ticketType.Id,
                selection.Quantity,
                ticketType.Price,
                ticketType.MaxPerOrder,
                ticketType.Name);
            db.HoldItems.Add(holdItem);

            foreach (Guid seatId in selection.SeatIds.Order())
            {
                db.SeatAllocations.Add(new SeatAllocation(seatId, holdItem.Id, expiresAt));
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return hold.Id;
    }

    public static async Task ReleaseHoldResourcesAsync(
        TixFlowDbContext db,
        Hold hold,
        DateTimeOffset decisionTime,
        CancellationToken cancellationToken)
    {
        HoldItem[] items = await db.HoldItems
            .Where(item => item.HoldId == hold.Id)
            .OrderBy(item => item.TicketTypeId)
            .ToArrayAsync(cancellationToken);

        foreach (HoldItem item in items)
        {
            _ = await db.TicketInventories
                .FromSqlInterpolated($"SELECT * FROM ticket_inventories WHERE ticket_type_id = {item.TicketTypeId} FOR UPDATE")
                .SingleAsync(cancellationToken);
        }

        foreach (HoldItem item in items)
        {
            int affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE ticket_inventories
                SET held_quantity = held_quantity - {item.Quantity},
                    version = version + 1,
                    updated_at_utc = {decisionTime}
                WHERE ticket_type_id = {item.TicketTypeId}
                  AND held_quantity >= {item.Quantity}
                """, cancellationToken);
            if (affected != 1)
            {
                throw new InvalidOperationException(
                    $"Inventory projection is inconsistent for ticket type {item.TicketTypeId}.");
            }
        }

        Guid[] itemIds = items.Select(item => item.Id).ToArray();
        if (itemIds.Length > 0)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE seat_allocations
                SET status = 'Released', updated_at_utc = {decisionTime}
                WHERE hold_item_id = ANY ({itemIds}) AND status = 'Held'
                """, cancellationToken);
        }
    }

    private static decimal CalculateTotalAmount(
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

    private static void ValidateSaleState(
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

    private static async Task ValidateSelectionsAsync(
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
