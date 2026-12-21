using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Events;
using TixFlow.Infrastructure.Persistence;

namespace TixFlow.Api.Modules.Events;

internal static class PublicEventMapper
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    public static IQueryable<Event> WithPublicGraph(IQueryable<Event> query) => query
        .Include(item => item.Organizer)
        .Include(item => item.Venue)
        .Include(item => item.Sessions)
            .ThenInclude(session => session.TicketTypes);

    public static IQueryable<Event> WithPublicSeats(IQueryable<Event> query) => query
        .Include(item => item.Sessions)
            .ThenInclude(session => session.Seats);

    public static bool IsPublicSession(EventSession session) =>
        session.Status is SessionStatus.Scheduled or SessionStatus.OnSale or SessionStatus.SoldOut;

    public static DateTimeOffset UtcStart(DateOnly date) =>
        new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), VietnamOffset).ToUniversalTime();

    public static async Task<object?> RefreshInventoryAsync(object? result, TixFlowDbContext db, CancellationToken ct)
    {
        object? value = (result as IValueHttpResult)?.Value;
        EventsModule.PublicEventResponse[] events = value switch
        {
            EventsModule.PublicEventPage page => page.Events,
            EventsModule.PublicEventResponse item => [item],
            _ => []
        };
        if (events.Length == 0) return result;

        Guid[] types = events.SelectMany(e => e.Sessions).SelectMany(s => s.TicketTypes).Select(t => t.Id).ToArray();
        var inventory = await db.TicketInventories.AsNoTracking().Where(i => types.Contains(i.TicketTypeId))
            .ToDictionaryAsync(i => i.TicketTypeId, ct);
        Guid[] seatIds = events.SelectMany(e => e.Sessions).SelectMany(s => s.TicketTypes).SelectMany(t => t.Seats).Select(s => s.Id).ToArray();
        var allocations = seatIds.Length == 0
            ? new Dictionary<Guid, SeatAllocationStatus>()
            : await db.SeatAllocations.AsNoTracking()
                .Where(a => seatIds.Contains(a.SeatId) && (a.Status == SeatAllocationStatus.Held || a.Status == SeatAllocationStatus.Sold))
                .ToDictionaryAsync(a => a.SeatId, a => a.Status, ct);

        EventsModule.PublicEventResponse[] refreshed = events.Select(e => e with
        {
            Sessions = e.Sessions.Select(s => s with
            {
                TicketTypes = s.TicketTypes.Select(t =>
                {
                    TicketInventory? current = inventory.GetValueOrDefault(t.Id);
                    return t with
                    {
                        TotalQuantity = current?.TotalQuantity ?? t.TotalQuantity,
                        HeldQuantity = current?.HeldQuantity ?? 0,
                        SoldQuantity = current?.SoldQuantity ?? 0,
                        AvailableQuantity = current?.AvailableQuantity ?? t.TotalQuantity,
                        Version = current?.Version ?? 0,
                        UpdatedAtUtc = current?.UpdatedAtUtc ?? t.UpdatedAtUtc,
                        Seats = t.Seats.Select(seat => seat with
                        {
                            Status = allocations.TryGetValue(seat.Id, out SeatAllocationStatus state)
                                ? state.ToString()
                                : "Available"
                        }).ToArray()
                    };
                }).ToArray()
            }).ToArray()
        }).ToArray();

        return value is EventsModule.PublicEventPage paged
            ? Results.Ok(paged with { Events = refreshed })
            : Results.Ok(refreshed[0]);
    }

    public static EventsModule.PublicEventResponse ToResponse(Event item)
    {
        EventsModule.PublicSessionResponse[] sessions = item.Sessions
            .Where(IsPublicSession)
            .OrderBy(session => session.StartsAtUtc)
            .ThenBy(session => session.Id)
            .Select(MapSession)
            .ToArray();

        return new EventsModule.PublicEventResponse(
            item.Id,
            item.Name,
            item.Slug,
            item.Description,
            item.Category,
            item.ImageUrl,
            item.Status.ToString(),
            item.SaleStartsAtUtc,
            item.SaleEndsAtUtc,
            item.PublishedAtUtc,
            item.CreatedAtUtc,
            item.UpdatedAtUtc,
            new EventsModule.PublicOrganizerResponse(
                item.Organizer.Id, item.Organizer.Name, item.Organizer.Slug,
                item.Organizer.Description, Math.Max(item.Organizer.EventCount, 1),
                item.Organizer.AvatarUrl, item.Organizer.WebsiteUrl,
                item.Organizer.IsVerified, item.Organizer.FollowerCount),
            item.Venue is null ? null : new EventsModule.PublicVenueResponse(
                item.Venue.Id, item.Venue.Name, item.Venue.AddressLine, item.Venue.Ward,
                item.Venue.District, item.Venue.City, item.Venue.CountryCode, item.Venue.TimeZone),
            sessions);
    }

    private static EventsModule.PublicSessionResponse MapSession(EventSession session) =>
        new(
            session.Id,
            session.Name,
            session.StartsAtUtc,
            session.EndsAtUtc,
            session.Status.ToString(),
            session.TicketTypes.OrderBy(ticket => ticket.Price).ThenBy(ticket => ticket.Id)
                .Select(ticket => MapTicketType(session, ticket))
                .ToArray());

    private static EventsModule.PublicTicketTypeResponse MapTicketType(EventSession session, TicketType ticket) =>
        new(
            ticket.Id,
            ticket.Name,
            ticket.Description ?? string.Empty,
            ticket.Price,
            ticket.Currency,
            ticket.InventoryMode.ToString(),
            ticket.Inventory is null ? ticket.Capacity : ticket.Inventory.TotalQuantity,
            ticket.Inventory is null ? 0 : ticket.Inventory.HeldQuantity,
            ticket.Inventory is null ? 0 : ticket.Inventory.SoldQuantity,
            ticket.Inventory is null ? ticket.Capacity : ticket.Inventory.AvailableQuantity,
            ticket.Inventory is null ? 0 : ticket.Inventory.Version,
            ticket.Inventory is null ? ticket.UpdatedAtUtc : ticket.Inventory.UpdatedAtUtc,
            ticket.MaxPerOrder,
            ticket.SaleStartsAtUtc,
            ticket.SaleEndsAtUtc,
            session.Seats.Where(seat => seat.TicketTypeId == ticket.Id && seat.IsActive)
                .OrderBy(seat => seat.Section).ThenBy(seat => seat.RowLabel)
                .ThenBy(seat => seat.SeatNumber)
                .Select(seat => new EventsModule.PublicSeatResponse(
                    seat.Id, seat.Section, seat.RowLabel, seat.SeatNumber, seat.IsAccessible,
                    seat.Allocations.Any(allocation => allocation.Status == SeatAllocationStatus.Sold)
                        ? "Sold"
                        : seat.Allocations.Any(allocation => allocation.Status == SeatAllocationStatus.Held)
                            ? "Held" : "Available"))
                .ToArray());
}
