namespace TixFlow.Api.Modules.Events;

public static class CatalogManagementModule
{
    public static IEndpointRouteBuilder MapCatalogManagementModule(this IEndpointRouteBuilder endpoints)
    {
        RouteGroupBuilder management = endpoints.MapGroup("/management")
            .WithTags("Catalog Management")
            .RequireAuthorization("OrganizerOrAdmin");

        management.MapGet("/organizers/me", OrganizerManagementHandlers.GetMyOrganizerAsync).RequireAuthorization("Organizer");
        management.MapPost("/organizers/me", OrganizerManagementHandlers.CreateMyOrganizerAsync).RequireAuthorization("Organizer");
        management.MapPut("/organizers/me", OrganizerManagementHandlers.UpdateMyOrganizerAsync).RequireAuthorization("Organizer");

        management.MapGet("/organizers", OrganizerManagementHandlers.GetOrganizersAsync).RequireAuthorization("Admin");
        management.MapPost("/organizers", OrganizerManagementHandlers.CreateOrganizerAsync).RequireAuthorization("Admin");
        management.MapGet("/organizers/{organizerId:guid}", OrganizerManagementHandlers.GetOrganizerAsync).RequireAuthorization("Admin");
        management.MapPut("/organizers/{organizerId:guid}", OrganizerManagementHandlers.UpdateOrganizerAsync).RequireAuthorization("Admin");
        management.MapDelete("/organizers/{organizerId:guid}", OrganizerManagementHandlers.DeleteOrganizerAsync).RequireAuthorization("Admin");
        management.MapGet("/users", OrganizerManagementHandlers.GetUsersAsync).RequireAuthorization("Admin");

        management.MapGet("/venues", VenueManagementHandlers.GetVenuesAsync);
        management.MapPost("/venues", VenueManagementHandlers.CreateVenueAsync);
        management.MapGet("/venues/{venueId:guid}", VenueManagementHandlers.GetVenueAsync);
        management.MapPut("/venues/{venueId:guid}", VenueManagementHandlers.UpdateVenueAsync);
        management.MapDelete("/venues/{venueId:guid}", VenueManagementHandlers.DeleteVenueAsync);

        management.MapGet("/events", EventManagementHandlers.GetManagedEventsAsync);
        management.MapPost("/events", EventManagementHandlers.CreateEventAsync);
        management.MapGet("/events/{eventId:guid}", EventManagementHandlers.GetManagedEventAsync);
        management.MapPatch("/events/{eventId:guid}", EventManagementHandlers.UpdateEventAsync);
        management.MapDelete("/events/{eventId:guid}", EventManagementHandlers.DeleteEventAsync);
        management.MapPost("/events/{eventId:guid}/publish", EventManagementHandlers.PublishEventAsync);
        management.MapPost("/events/{eventId:guid}/cancellations", EventManagementHandlers.CancelEventAsync);
        management.MapPost("/events/{eventId:guid}/complete", EventManagementHandlers.CompleteEventAsync);

        management.MapGet("/events/{eventId:guid}/sessions", SessionManagementHandlers.GetSessionsAsync);
        management.MapPost("/events/{eventId:guid}/sessions", SessionManagementHandlers.CreateSessionAsync);
        management.MapGet("/event-sessions/{sessionId:guid}", SessionManagementHandlers.GetSessionAsync);
        management.MapPut("/event-sessions/{sessionId:guid}", SessionManagementHandlers.UpdateSessionAsync);
        management.MapDelete("/event-sessions/{sessionId:guid}", SessionManagementHandlers.DeleteSessionAsync);

        management.MapGet("/orders", ManagementReportingHandlers.GetManagedOrdersAsync);
        management.MapGet("/attendees", ManagementReportingHandlers.GetManagedAttendeesAsync);
        management.MapGet("/analytics", ManagementReportingHandlers.GetManagedAnalyticsAsync);

        return endpoints;
    }
}
