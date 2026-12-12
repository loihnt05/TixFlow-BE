using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Events;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Events.CatalogManagementHelpers;

namespace TixFlow.Api.Modules.Events;

internal static class EventManagementHandlers
{
    public static async Task<IResult> GetManagedEventsAsync(
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        Event[] items = await Scope(ManagedEvents(dbContext), context)
            .OrderByDescending(item => item.CreatedAtUtc)
            .ToArrayAsync(cancellationToken);
        return Results.Ok(items.Select(ToResponse).ToArray());
    }

    public static async Task<IResult> GetManagedEventAsync(
        Guid eventId,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        Event? item = await Scope(ManagedEvents(dbContext), context)
            .SingleOrDefaultAsync(candidate => candidate.Id == eventId, cancellationToken);
        return item is null ? NotFound("EVENT_NOT_FOUND", "Event was not found.") : Results.Ok(ToResponse(item));
    }

    public static async Task<IResult> CreateEventAsync(
        EventRequest request,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        Guid? organizerId = await ResolveOrganizerIdAsync(request.OrganizerId, context, dbContext, cancellationToken);
        if (!organizerId.HasValue) return BadRequest("ORGANIZER_REQUIRED", "Create an organizer profile first.");
        if (request.VenueId.HasValue && !await dbContext.Venues.AnyAsync(
                item => item.Id == request.VenueId && item.OrganizerId == organizerId, cancellationToken))
            return BadRequest("INVALID_VENUE", "Venue must belong to the event organizer.");

        string slug = Slug(request.Slug, request.Name);
        try
        {
            var item = new Event(organizerId.Value, request.Name, slug, request.Category);
            item.Update(request.Name, slug, request.Description ?? string.Empty, request.Category,
                request.VenueId, request.ImageUrl, request.SaleStartsAtUtc, request.SaleEndsAtUtc);
            dbContext.Events.Add(item);
            await dbContext.SaveChangesAsync(cancellationToken);
            Event created = await ManagedEvents(dbContext).SingleAsync(candidate => candidate.Id == item.Id, cancellationToken);
            return Results.Created($"/api/v1/management/events/{item.Id}", ToResponse(created));
        }
        catch (ArgumentException exception)
        {
            return BadRequest("INVALID_EVENT", exception.Message);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            return Conflict("EVENT_SLUG_CONFLICT", "This organizer already uses the event slug.");
        }
    }

    public static async Task<IResult> UpdateEventAsync(
        Guid eventId,
        EventRequest request,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        Event? item = await Scope(dbContext.Events.Include(candidate => candidate.Sessions), context)
            .SingleOrDefaultAsync(candidate => candidate.Id == eventId, cancellationToken);
        if (item is null) return NotFound("EVENT_NOT_FOUND", "Event was not found.");
        if (item.Version != request.Version) return VersionConflict(item.Version);
        if (request.VenueId.HasValue && !await dbContext.Venues.AnyAsync(
                venue => venue.Id == request.VenueId && venue.OrganizerId == item.OrganizerId, cancellationToken))
            return BadRequest("INVALID_VENUE", "Venue must belong to the event organizer.");
        try
        {
            item.Update(request.Name, Slug(request.Slug, request.Name), request.Description ?? string.Empty,
                request.Category, request.VenueId, request.ImageUrl, request.SaleStartsAtUtc, request.SaleEndsAtUtc);
            await dbContext.SaveChangesAsync(cancellationToken);
            Event updated = await ManagedEvents(dbContext).SingleAsync(candidate => candidate.Id == item.Id, cancellationToken);
            return Results.Ok(ToResponse(updated));
        }
        catch (InvalidOperationException exception)
        {
            return Conflict("INVALID_EVENT_STATE", exception.Message);
        }
        catch (ArgumentException exception)
        {
            return BadRequest("INVALID_EVENT", exception.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict("VERSION_CONFLICT", "The event was changed by another request.");
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            return Conflict("EVENT_SLUG_CONFLICT", "This organizer already uses the event slug.");
        }
    }

    public static async Task<IResult> DeleteEventAsync(
        Guid eventId,
        long version,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        Event? item = await Scope(dbContext.Events
                .Include(candidate => candidate.Sessions).ThenInclude(session => session.Seats), context)
            .SingleOrDefaultAsync(candidate => candidate.Id == eventId, cancellationToken);
        if (item is null) return NotFound("EVENT_NOT_FOUND", "Event was not found.");
        if (item.Status != EventStatus.Draft)
            return Conflict("INVALID_EVENT_STATE", "Only draft events can be deleted.");
        if (item.Version != version) return VersionConflict(item.Version);
        Guid[] seatIds = item.Sessions.SelectMany(session => session.Seats).Select(seat => seat.Id).ToArray();
        if (seatIds.Length > 0 && (await dbContext.SeatAllocations.AnyAsync(
                allocation => seatIds.Contains(allocation.SeatId), cancellationToken)
            || await dbContext.Tickets.AnyAsync(ticket => ticket.SeatId.HasValue
                && seatIds.Contains(ticket.SeatId.Value), cancellationToken)))
            return Conflict("EVENT_IN_USE", "An event with seat booking history cannot be deleted.");
        dbContext.Seats.RemoveRange(item.Sessions.SelectMany(session => session.Seats));
        dbContext.Events.Remove(item);
        await dbContext.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }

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
