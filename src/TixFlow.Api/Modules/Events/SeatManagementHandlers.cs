using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Events;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Events.InventoryHelpers;
using static TixFlow.Api.Modules.Events.InventoryResponseMapper;

namespace TixFlow.Api.Modules.Events;

internal static class SeatManagementHandlers
{
    public static async Task<IResult> CreateSeatAsync(
        Guid ticketTypeId,
        SeatRequest request,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        TicketType? item = await ScopedTicketTypes(dbContext.TicketTypes
                .Include(ticket => ticket.EventSession).ThenInclude(session => session.Event)
                .Include(ticket => ticket.Inventory), context)
            .SingleOrDefaultAsync(ticket => ticket.Id == ticketTypeId, cancellationToken);
        if (item is null) return NotFound("TICKET_TYPE_NOT_FOUND", "Ticket type was not found.");
        if (item.EventSession.Event.Status != EventStatus.Draft)
            return Conflict("INVALID_EVENT_STATE", "Seats can only be edited while the event is a draft.");
        if (item.InventoryMode != InventoryMode.ReservedSeating)
            return Conflict("INVALID_INVENTORY_MODE", "Only reserved seating ticket types have seats.");
        if (!request.IsActive) return BadRequest("INVALID_SEAT", "New seats must be active.");
        try
        {
            var seat = new Seat(item.EventSessionId, item.Id, request.Section, request.RowLabel,
                request.SeatNumber, request.IsAccessible);
            item.SetCapacity(item.Capacity + 1);
            item.Inventory.SetTotalQuantity(item.Capacity);
            dbContext.Seats.Add(seat);
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Created($"/api/v1/management/seats/{seat.Id}", ToSeatResponse(seat));
        }
        catch (ArgumentException exception)
        {
            return BadRequest("INVALID_SEAT", exception.Message);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            return Conflict("SEAT_CODE_CONFLICT", "Seat codes must be unique within a session.");
        }
    }

    public static async Task<IResult> GetSeatAsync(
        Guid seatId,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        Seat? seat = await ScopedSeats(dbContext.Seats.AsNoTracking().Include(item => item.Allocations), context)
            .SingleOrDefaultAsync(item => item.Id == seatId, cancellationToken);
        return seat is null ? NotFound("SEAT_NOT_FOUND", "Seat was not found.")
            : Results.Ok(ToSeatResponse(seat));
    }

    public static async Task<IResult> UpdateSeatAsync(
        Guid seatId,
        SeatRequest request,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        Seat? seat = await ScopedSeats(dbContext.Seats
                .Include(item => item.EventSession).ThenInclude(session => session.Event)
                .Include(item => item.TicketType).ThenInclude(ticket => ticket.Inventory)
                .Include(item => item.Allocations), context)
            .SingleOrDefaultAsync(item => item.Id == seatId, cancellationToken);
        if (seat is null) return NotFound("SEAT_NOT_FOUND", "Seat was not found.");
        if (seat.EventSession.Event.Status != EventStatus.Draft)
            return Conflict("INVALID_EVENT_STATE", "Seats can only be edited while the event is a draft.");
        if (!request.IsActive && seat.Allocations.Any(IsActiveAllocation))
            return Conflict("SEAT_IN_USE", "A held or sold seat cannot be disabled.");

        bool activeChanged = seat.IsActive != request.IsActive;
        int capacity = seat.TicketType.Capacity + (request.IsActive ? 1 : -1);
        if (activeChanged && capacity <= 0)
            return BadRequest("EMPTY_SEAT_MAP", "A reserved ticket type needs at least one active seat.");
        try
        {
            seat.Update(request.Section, request.RowLabel, request.SeatNumber,
                request.IsAccessible, request.IsActive);
            if (activeChanged)
            {
                seat.TicketType.SetCapacity(capacity);
                seat.TicketType.Inventory.SetTotalQuantity(capacity);
            }
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Ok(ToSeatResponse(seat));
        }
        catch (InvalidOperationException exception)
        {
            return Conflict("CAPACITY_BELOW_COMMITTED", exception.Message);
        }
        catch (ArgumentException exception)
        {
            return BadRequest("INVALID_SEAT", exception.Message);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            return Conflict("SEAT_CODE_CONFLICT", "Seat codes must be unique within a session.");
        }
    }

    public static async Task<IResult> DeleteSeatAsync(
        Guid seatId,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        Seat? seat = await ScopedSeats(dbContext.Seats
                .Include(item => item.EventSession).ThenInclude(session => session.Event)
                .Include(item => item.TicketType).ThenInclude(ticket => ticket.Inventory), context)
            .SingleOrDefaultAsync(item => item.Id == seatId, cancellationToken);
        if (seat is null) return NotFound("SEAT_NOT_FOUND", "Seat was not found.");
        if (seat.EventSession.Event.Status != EventStatus.Draft)
            return Conflict("INVALID_EVENT_STATE", "Seats can only be deleted while the event is a draft.");
        if (await dbContext.SeatAllocations.AnyAsync(item => item.SeatId == seatId, cancellationToken)
            || await dbContext.Tickets.AnyAsync(item => item.SeatId == seatId, cancellationToken))
            return Conflict("SEAT_IN_USE", "A seat with booking history cannot be deleted.");
        int capacity = seat.TicketType.Capacity - (seat.IsActive ? 1 : 0);
        if (capacity <= 0) return BadRequest("EMPTY_SEAT_MAP", "A reserved ticket type needs at least one active seat.");
        seat.TicketType.SetCapacity(capacity);
        seat.TicketType.Inventory.SetTotalQuantity(capacity);
        dbContext.Seats.Remove(seat);
        await dbContext.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }
}
