using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Events;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Events.InventoryHelpers;
using static TixFlow.Api.Modules.Events.InventoryResponseMapper;

namespace TixFlow.Api.Modules.Events;

internal static class TicketTypeManagementHandlers
{
    public static async Task<IResult> GetManagedTicketTypesAsync(
        Guid sessionId,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        if (!await ScopedSessions(dbContext.EventSessions, context)
                .AnyAsync(item => item.Id == sessionId, cancellationToken))
            return NotFound("SESSION_NOT_FOUND", "Session was not found.");

        TicketType[] items = await ManagedTicketTypes(dbContext)
            .Where(item => item.EventSessionId == sessionId)
            .OrderBy(item => item.Price).ThenBy(item => item.Code)
            .ToArrayAsync(cancellationToken);
        return Results.Ok(items.Select(ToManagedResponse).ToArray());
    }

    public static async Task<IResult> GetManagedTicketTypeAsync(
        Guid ticketTypeId,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        TicketType? item = await ScopedTicketTypes(ManagedTicketTypes(dbContext), context)
            .SingleOrDefaultAsync(candidate => candidate.Id == ticketTypeId, cancellationToken);
        return item is null ? NotFound("TICKET_TYPE_NOT_FOUND", "Ticket type was not found.")
            : Results.Ok(ToManagedResponse(item));
    }

    public static async Task<IResult> CreateTicketTypeAsync(
        Guid sessionId,
        TicketTypeRequest request,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        EventSession? session = await ScopedSessions(dbContext.EventSessions.Include(item => item.Event), context)
            .SingleOrDefaultAsync(item => item.Id == sessionId, cancellationToken);
        if (session is null) return NotFound("SESSION_NOT_FOUND", "Session was not found.");
        if (session.Event.Status != EventStatus.Draft)
            return Conflict("INVALID_EVENT_STATE", "Inventory can only be configured while the event is a draft.");

        SeatRequest[] seats = request.Seats ?? [];
        IResult? validation = ValidateTicketTypeRequest(request, seats);
        if (validation is not null) return validation;

        try
        {
            var ticketType = new TicketType(sessionId, request.Name, request.Code, request.Price,
                request.InventoryMode, request.Capacity);
            ticketType.Update(request.Name, request.Code, request.Description, request.Price,
                request.MaxPerOrder, request.SaleStartsAtUtc, request.SaleEndsAtUtc);
            dbContext.TicketTypes.Add(ticketType);
            dbContext.TicketInventories.Add(new TicketInventory(ticketType.Id, request.Capacity));
            foreach (SeatRequest seat in seats)
                dbContext.Seats.Add(new Seat(sessionId, ticketType.Id, seat.Section, seat.RowLabel,
                    seat.SeatNumber, seat.IsAccessible));
            await dbContext.SaveChangesAsync(cancellationToken);
            TicketType created = await ManagedTicketTypes(dbContext)
                .SingleAsync(item => item.Id == ticketType.Id, cancellationToken);
            return Results.Created($"/api/v1/management/ticket-types/{ticketType.Id}", ToManagedResponse(created));
        }
        catch (ArgumentException exception)
        {
            return BadRequest("INVALID_TICKET_TYPE", exception.Message);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            return Conflict("TICKET_TYPE_CONFLICT", "Ticket code or seat code is already used in this session.");
        }
    }

    public static async Task<IResult> UpdateTicketTypeAsync(
        Guid ticketTypeId,
        TicketTypeUpdateRequest request,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        TicketType? item = await ScopedTicketTypes(dbContext.TicketTypes
                .Include(ticket => ticket.EventSession).ThenInclude(session => session.Event)
                .Include(ticket => ticket.Inventory).Include(ticket => ticket.Seats), context)
            .SingleOrDefaultAsync(ticket => ticket.Id == ticketTypeId, cancellationToken);
        if (item is null) return NotFound("TICKET_TYPE_NOT_FOUND", "Ticket type was not found.");
        if (item.EventSession.Event.Status != EventStatus.Draft)
            return Conflict("INVALID_EVENT_STATE", "Ticket types can only be edited while the event is a draft.");
        if (item.Version != request.Version) return VersionConflict(item.Version);

        try
        {
            item.Update(request.Name, request.Code, request.Description, request.Price, request.MaxPerOrder,
                request.SaleStartsAtUtc, request.SaleEndsAtUtc);
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Ok(ToManagedResponse(item));
        }
        catch (ArgumentException exception)
        {
            return BadRequest("INVALID_TICKET_TYPE", exception.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict("VERSION_CONFLICT", "The ticket type was changed by another request.");
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            return Conflict("TICKET_TYPE_CODE_CONFLICT", "This session already uses the ticket code.");
        }
    }

    public static async Task<IResult> UpdateCapacityAsync(
        Guid ticketTypeId,
        CapacityRequest request,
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
            return Conflict("INVALID_EVENT_STATE", "Capacity can only be edited while the event is a draft.");
        if (item.Version != request.Version) return VersionConflict(item.Version);
        if (item.InventoryMode == InventoryMode.ReservedSeating)
            return Conflict("SEAT_MAP_REQUIRED", "Reserved seating capacity is changed through the seat map.");

        try
        {
            item.SetCapacity(request.Capacity);
            item.Inventory.SetTotalQuantity(request.Capacity);
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Ok(ToManagedResponse(item));
        }
        catch (InvalidOperationException exception)
        {
            return Conflict("CAPACITY_BELOW_COMMITTED", exception.Message);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            return BadRequest("INVALID_CAPACITY", exception.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict("VERSION_CONFLICT", "The inventory was changed by another request.");
        }
    }

    public static async Task<IResult> DeleteTicketTypeAsync(
        Guid ticketTypeId,
        long version,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        TicketType? item = await ScopedTicketTypes(dbContext.TicketTypes
                .Include(ticket => ticket.EventSession).ThenInclude(session => session.Event), context)
            .SingleOrDefaultAsync(ticket => ticket.Id == ticketTypeId, cancellationToken);
        if (item is null) return NotFound("TICKET_TYPE_NOT_FOUND", "Ticket type was not found.");
        if (item.EventSession.Event.Status != EventStatus.Draft)
            return Conflict("INVALID_EVENT_STATE", "Ticket types can only be deleted while the event is a draft.");
        if (item.Version != version) return VersionConflict(item.Version);
        bool hasTransactions = await dbContext.HoldItems.AnyAsync(row => row.TicketTypeId == ticketTypeId, cancellationToken)
            || await dbContext.OrderItems.AnyAsync(row => row.TicketTypeId == ticketTypeId, cancellationToken);
        if (hasTransactions)
            return Conflict("TICKET_TYPE_IN_USE", "A ticket type with booking transactions cannot be deleted.");
        dbContext.TicketTypes.Remove(item);
        await dbContext.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }
}
