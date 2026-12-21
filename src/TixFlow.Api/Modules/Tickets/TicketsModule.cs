namespace TixFlow.Api.Modules.Tickets;

public static partial class TicketsModule
{
    public static IEndpointRouteBuilder MapTicketsModule(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/tickets", TicketQueryHandlers.ListAsync).RequireAuthorization("CustomerOrAdmin");
        endpoints.MapGet("/tickets/{ticketId:guid}", TicketQueryHandlers.GetAsync).RequireAuthorization("CustomerOrAdmin");
        endpoints.MapGet("/tickets/{ticketId:guid}/qr", TicketQueryHandlers.GetQrAsync).RequireAuthorization("CustomerOrAdmin");
        endpoints.MapPost("/tickets/check-ins", TicketCheckInHandler.CheckInAsync).RequireAuthorization("OrganizerOrAdmin");
        endpoints.MapPost("/check-ins", TicketCheckInHandler.CheckInAsync).RequireAuthorization("OrganizerOrAdmin");
        return endpoints;
    }

    public sealed record CheckInRequest(
        Guid EventSessionId,
        string? QrToken = null,
        string? TicketCode = null,
        string? Reason = null,
        bool BypassWindow = false);

    public sealed record TicketView(
        Guid Id,
        string TicketCode,
        Guid OrderId,
        Guid OwnerId,
        string EventSlug,
        string EventTitle,
        DateTimeOffset EventDate,
        DateTimeOffset EventEndsAtUtc,
        string Venue,
        string TicketType,
        string Status,
        DateTimeOffset? CheckedInAtUtc,
        string? SeatLabel);
}
