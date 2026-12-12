using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Events;
using TixFlow.Domain.Identity;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Booking.BookingHttpHelpers;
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
        HoldValidator.ValidateSaleState(eventItem, session, request.Items, ticketTypes, decisionTime);
        await HoldValidator.ValidateSelectionsAsync(request.Items, ticketTypes, seats, db, cancellationToken);

        decimal totalAmount = HoldValidator.CalculateTotalAmount(request.Items, ticketTypes);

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
}
