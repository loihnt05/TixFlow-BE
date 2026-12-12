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
        publicApi.MapGet("/event-sessions/{sessionId:guid}/ticket-types", PublicAvailabilityHandlers.GetPublicTicketTypesAsync);
        publicApi.MapGet("/event-sessions/{sessionId:guid}/availability", PublicAvailabilityHandlers.GetSessionAvailabilityAsync);
        publicApi.MapGet("/event-sessions/{sessionId:guid}/seats", PublicAvailabilityHandlers.GetPublicSeatsAsync);
        publicApi.MapGet("/ticket-types/{ticketTypeId:guid}/availability", PublicAvailabilityHandlers.GetTicketAvailabilityAsync);
        return endpoints;
    }
}
