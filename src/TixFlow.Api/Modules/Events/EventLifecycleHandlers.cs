using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Events;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Events.CatalogManagementHelpers;
using static TixFlow.Api.Modules.Events.CatalogResponseMapper;

namespace TixFlow.Api.Modules.Events;

internal static class EventLifecycleHandlers
{
    public static async Task<IResult> PublishEventAsync(
        Guid eventId,
        VersionRequest request,
        HttpContext context,
        TixFlowDbContext dbContext,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        IQueryable<Event> query = dbContext.Events
            .Include(item => item.Organizer)
            .Include(item => item.Sessions).ThenInclude(session => session.TicketTypes)
                .ThenInclude(ticket => ticket.Inventory)
            .Include(item => item.Sessions).ThenInclude(session => session.TicketTypes)
                .ThenInclude(ticket => ticket.Seats);
        Event? item = await Scope(query, context)
            .AsSplitQuery().SingleOrDefaultAsync(candidate => candidate.Id == eventId, cancellationToken);
        if (item is null) return NotFound("EVENT_NOT_FOUND", "Event was not found.");
        if (item.Version != request.Version) return VersionConflict(item.Version);
        try
        {
            item.Publish(timeProvider.GetUtcNow());
            await dbContext.SaveChangesAsync(cancellationToken);
            Event updated = await ManagedEvents(dbContext)
                .SingleAsync(candidate => candidate.Id == item.Id, cancellationToken);
            return Results.Ok(ToResponse(updated));
        }
        catch (InvalidOperationException exception)
        {
            return Conflict("INVALID_EVENT_STATE", exception.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict("VERSION_CONFLICT", "The event was changed by another request.");
        }
    }

    public static Task<IResult> CancelEventAsync(
        Guid eventId,
        CancellationRequest request,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Reason))
            return Task.FromResult(BadRequest("CANCELLATION_REASON_REQUIRED", "Cancellation reason is required."));
        return TransitionEventAsync(eventId, request.Version, context, dbContext, cancellationToken,
            item => item.Cancel());
    }

    public static Task<IResult> CompleteEventAsync(
        Guid eventId,
        VersionRequest request,
        HttpContext context,
        TixFlowDbContext dbContext,
        TimeProvider timeProvider,
        CancellationToken cancellationToken) =>
        TransitionEventAsync(eventId, request.Version, context, dbContext, cancellationToken,
            item => item.Complete(timeProvider.GetUtcNow()));

    private static async Task<IResult> TransitionEventAsync(
        Guid eventId,
        long version,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken,
        Action<Event> transition)
    {
        Event? item = await Scope(dbContext.Events.Include(candidate => candidate.Sessions), context)
            .SingleOrDefaultAsync(candidate => candidate.Id == eventId, cancellationToken);
        if (item is null) return NotFound("EVENT_NOT_FOUND", "Event was not found.");
        if (item.Version != version) return VersionConflict(item.Version);
        try
        {
            transition(item);
            await dbContext.SaveChangesAsync(cancellationToken);
            Event updated = await ManagedEvents(dbContext).SingleAsync(candidate => candidate.Id == item.Id, cancellationToken);
            return Results.Ok(ToResponse(updated));
        }
        catch (InvalidOperationException exception)
        {
            return Conflict("INVALID_EVENT_STATE", exception.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict("VERSION_CONFLICT", "The event was changed by another request.");
        }
    }
}
