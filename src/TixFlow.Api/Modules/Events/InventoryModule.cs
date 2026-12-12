using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Events;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Events.InventoryHelpers;

namespace TixFlow.Api.Modules.Events;

public static class InventoryModule
{
    public static IEndpointRouteBuilder MapInventoryModule(this IEndpointRouteBuilder endpoints)
    {
        RouteGroupBuilder management = endpoints.MapGroup("/management")
            .WithTags("Inventory Management")
            .RequireAuthorization("OrganizerOrAdmin");

        management.MapGet("/event-sessions/{sessionId:guid}/ticket-types", TicketTypeManagementHandlers.GetManagedTicketTypesAsync);
        management.MapPost("/event-sessions/{sessionId:guid}/ticket-types", TicketTypeManagementHandlers.CreateTicketTypeAsync);
        management.MapGet("/ticket-types/{ticketTypeId:guid}", TicketTypeManagementHandlers.GetManagedTicketTypeAsync);
        management.MapPatch("/ticket-types/{ticketTypeId:guid}", TicketTypeManagementHandlers.UpdateTicketTypeAsync);
        management.MapDelete("/ticket-types/{ticketTypeId:guid}", TicketTypeManagementHandlers.DeleteTicketTypeAsync);
        management.MapPut("/ticket-types/{ticketTypeId:guid}/capacity", TicketTypeManagementHandlers.UpdateCapacityAsync);
        management.MapGet("/ticket-types/{ticketTypeId:guid}/seat-map", SeatManagementHandlers.GetSeatMapAsync);
        management.MapPut("/ticket-types/{ticketTypeId:guid}/seat-map", SeatManagementHandlers.ReplaceSeatMapAsync);
        management.MapPost("/ticket-types/{ticketTypeId:guid}/seats", SeatManagementHandlers.CreateSeatAsync);
        management.MapGet("/seats/{seatId:guid}", SeatManagementHandlers.GetSeatAsync);
        management.MapPut("/seats/{seatId:guid}", SeatManagementHandlers.UpdateSeatAsync);
        management.MapDelete("/seats/{seatId:guid}", SeatManagementHandlers.DeleteSeatAsync);

        RouteGroupBuilder publicApi = endpoints.MapGroup(string.Empty).WithTags("Availability");
        publicApi.MapGet("/event-sessions/{sessionId:guid}/ticket-types", GetPublicTicketTypesAsync);
        publicApi.MapGet("/event-sessions/{sessionId:guid}/availability", GetSessionAvailabilityAsync);
        publicApi.MapGet("/event-sessions/{sessionId:guid}/seats", GetPublicSeatsAsync);
        publicApi.MapGet("/ticket-types/{ticketTypeId:guid}/availability", GetTicketAvailabilityAsync);
        return endpoints;
    }

    private static async Task<IResult> GetPublicTicketTypesAsync(Guid sessionId,
        TixFlowDbContext dbContext, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        EventSession? session = await PublicSessions(dbContext)
            .SingleOrDefaultAsync(item => item.Id == sessionId, cancellationToken);
        return session is null ? NotFound("SESSION_NOT_FOUND", "Published session was not found.")
            : Results.Ok(session.TicketTypes.OrderBy(item => item.Price)
                .Select(item => ToAvailabilityResponse(item, timeProvider.GetUtcNow())).ToArray());
    }

    private static async Task<IResult> GetSessionAvailabilityAsync(Guid sessionId,
        TixFlowDbContext dbContext, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        EventSession? session = await PublicSessions(dbContext)
            .SingleOrDefaultAsync(item => item.Id == sessionId, cancellationToken);
        if (session is null) return NotFound("SESSION_NOT_FOUND", "Published session was not found.");
        DateTimeOffset snapshotAt = timeProvider.GetUtcNow();
        return Results.Ok(new SessionAvailabilityResponse(session.Id, session.Version, snapshotAt,
            session.TicketTypes.OrderBy(item => item.Price)
                .Select(item => ToAvailabilityResponse(item, snapshotAt)).ToArray()));
    }

    private static async Task<IResult> GetTicketAvailabilityAsync(Guid ticketTypeId,
        TixFlowDbContext dbContext, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        TicketType? item = await PublicTicketTypes(dbContext)
            .SingleOrDefaultAsync(ticket => ticket.Id == ticketTypeId, cancellationToken);
        return item is null ? NotFound("TICKET_TYPE_NOT_FOUND", "Published ticket type was not found.")
            : Results.Ok(ToAvailabilityResponse(item, timeProvider.GetUtcNow()));
    }

    private static async Task<IResult> GetPublicSeatsAsync(Guid sessionId, Guid? ticketTypeId,
        TixFlowDbContext dbContext, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        if (!await dbContext.EventSessions.AsNoTracking().AnyAsync(item => item.Id == sessionId
                && item.Event.Status == EventStatus.Published
                && item.Status != SessionStatus.Cancelled && item.Status != SessionStatus.Completed,
                cancellationToken))
            return NotFound("SESSION_NOT_FOUND", "Published session was not found.");
        Seat[] seats = await dbContext.Seats.AsNoTracking().Include(item => item.Allocations)
            .Where(item => item.EventSessionId == sessionId && item.IsActive
                && (!ticketTypeId.HasValue || item.TicketTypeId == ticketTypeId))
            .OrderBy(item => item.Section).ThenBy(item => item.RowLabel).ThenBy(item => item.SeatNumber)
            .ToArrayAsync(cancellationToken);
        DateTimeOffset snapshotAt = timeProvider.GetUtcNow();
        return Results.Ok(new SeatAvailabilityResponse(sessionId, ticketTypeId, snapshotAt,
            seats.Select(ToPublicSeatResponse).ToArray()));
    }
}
