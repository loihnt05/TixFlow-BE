using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Events;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Events.CatalogManagementHelpers;
using static TixFlow.Api.Modules.Events.CatalogResponseMapper;

namespace TixFlow.Api.Modules.Events;

internal static class SessionManagementHandlers
{
    public static async Task<IResult> GetSessionsAsync(
        Guid eventId,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        if (!await Scope(dbContext.Events, context).AnyAsync(item => item.Id == eventId, cancellationToken))
            return NotFound("EVENT_NOT_FOUND", "Event was not found.");
        EventSession[] items = await dbContext.EventSessions.AsNoTracking()
            .Include(item => item.TicketTypes).ThenInclude(ticket => ticket.Inventory)
            .Where(item => item.EventId == eventId).OrderBy(item => item.StartsAtUtc)
            .ToArrayAsync(cancellationToken);
        return Results.Ok(items.Select(ToResponse).ToArray());
    }

    public static async Task<IResult> CreateSessionAsync(
        Guid eventId,
        SessionRequest request,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        Event? item = await Scope(dbContext.Events, context)
            .SingleOrDefaultAsync(candidate => candidate.Id == eventId, cancellationToken);
        if (item is null) return NotFound("EVENT_NOT_FOUND", "Event was not found.");
        if (item.Status != EventStatus.Draft)
            return Conflict("INVALID_EVENT_STATE", "Sessions can only be added to draft events.");
        try
        {
            var session = new EventSession(eventId, request.Name, request.StartsAtUtc, request.EndsAtUtc);
            dbContext.EventSessions.Add(session);
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Created($"/api/v1/management/event-sessions/{session.Id}", ToResponse(session));
        }
        catch (ArgumentException exception)
        {
            return BadRequest("INVALID_SESSION", exception.Message);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            return Conflict("SESSION_TIME_CONFLICT", "This event already has a session at the selected start time.");
        }
    }

    public static async Task<IResult> GetSessionAsync(
        Guid sessionId,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        EventSession? session = await ScopeSessions(dbContext.EventSessions.AsNoTracking()
                .Include(item => item.TicketTypes).ThenInclude(ticket => ticket.Inventory), context)
            .SingleOrDefaultAsync(item => item.Id == sessionId, cancellationToken);
        return session is null ? NotFound("SESSION_NOT_FOUND", "Session was not found.") : Results.Ok(ToResponse(session));
    }

    public static async Task<IResult> UpdateSessionAsync(
        Guid sessionId,
        SessionRequest request,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        EventSession? session = await ScopeSessions(dbContext.EventSessions.Include(item => item.Event), context)
            .SingleOrDefaultAsync(item => item.Id == sessionId, cancellationToken);
        if (session is null) return NotFound("SESSION_NOT_FOUND", "Session was not found.");
        if (session.Version != request.Version) return VersionConflict(session.Version);
        if (session.Event.Status != EventStatus.Draft)
            return Conflict("INVALID_EVENT_STATE", "Sessions can only be edited while the event is a draft.");
        try
        {
            session.Update(request.Name, request.StartsAtUtc, request.EndsAtUtc);
            if (request.Status.HasValue && request.Status != session.Status)
                session.SetStatus(request.Status.Value, DateTimeOffset.UtcNow);
            await dbContext.SaveChangesAsync(cancellationToken);
            return Results.Ok(ToResponse(session));
        }
        catch (InvalidOperationException exception)
        {
            return Conflict("INVALID_SESSION_STATE", exception.Message);
        }
        catch (ArgumentException exception)
        {
            return BadRequest("INVALID_SESSION", exception.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict("VERSION_CONFLICT", "The session was changed by another request.");
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            return Conflict("SESSION_TIME_CONFLICT", "This event already has a session at the selected start time.");
        }
    }

    public static async Task<IResult> DeleteSessionAsync(
        Guid sessionId,
        long version,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        EventSession? session = await ScopeSessions(dbContext.EventSessions.Include(item => item.Event)
                .Include(item => item.Seats), context)
            .SingleOrDefaultAsync(item => item.Id == sessionId, cancellationToken);
        if (session is null) return NotFound("SESSION_NOT_FOUND", "Session was not found.");
        if (session.Version != version) return VersionConflict(session.Version);
        if (session.Event.Status != EventStatus.Draft)
            return Conflict("INVALID_EVENT_STATE", "Sessions can only be deleted while the event is a draft.");
        Guid[] seatIds = session.Seats.Select(seat => seat.Id).ToArray();
        if (seatIds.Length > 0 && (await dbContext.SeatAllocations.AnyAsync(
                allocation => seatIds.Contains(allocation.SeatId), cancellationToken)
            || await dbContext.Tickets.AnyAsync(ticket => ticket.SeatId.HasValue
                && seatIds.Contains(ticket.SeatId.Value), cancellationToken)))
            return Conflict("SESSION_IN_USE", "A session with seat booking history cannot be deleted.");
        dbContext.Seats.RemoveRange(session.Seats);
        dbContext.EventSessions.Remove(session);
        await dbContext.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }
}
