using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Events;
using TixFlow.Domain.Identity;
using TixFlow.Domain.Orders;
using TixFlow.Domain.Organizers;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Events.CatalogManagementHelpers;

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

        management.MapGet("/orders", GetManagedOrdersAsync);
        management.MapGet("/attendees", GetManagedAttendeesAsync);
        management.MapGet("/analytics", GetManagedAnalyticsAsync);

        return endpoints;
    }

    private static async Task<IResult> GetManagedOrdersAsync(
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken,
        Guid? eventId = null,
        string? eventSlug = null,
        string? status = null)
    {
        Guid? resolvedEventId = await ResolveScopedEventFilterAsync(eventId, eventSlug, context, dbContext, cancellationToken);
        if ((eventId.HasValue || !string.IsNullOrWhiteSpace(eventSlug)) && !resolvedEventId.HasValue)
            return NotFound("EVENT_NOT_FOUND", "Event was not found.");

        IQueryable<Order> query = ScopeOrders(
            dbContext.Orders.AsNoTracking()
                .Include(item => item.User)
                .Include(item => item.Items)
                .Include(item => item.EventSession)
                    .ThenInclude(session => session.Event)
                        .ThenInclude(ev => ev.Organizer),
            context);

        if (resolvedEventId.HasValue)
            query = query.Where(item => item.EventSession.EventId == resolvedEventId.Value);

        if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<OrderStatus>(status.Trim(), true, out OrderStatus parsedStatus))
            query = query.Where(item => item.Status == parsedStatus);

        Order[] orders = await query
            .OrderByDescending(item => item.CreatedAtUtc)
            .ThenByDescending(item => item.Id)
            .Take(500)
            .AsSplitQuery()
            .ToArrayAsync(cancellationToken);

        ManagedOrderResponse[] response = orders.Select(order => new ManagedOrderResponse(
            order.Id,
            order.OrderNumber,
            order.EventSession.EventId,
            order.EventSession.Event.Slug,
            order.EventSession.Event.Name,
            order.EventSessionId,
            order.EventSession.Name,
            order.EventSession.StartsAtUtc,
            order.UserId,
            order.User.DisplayName,
            order.User.Email,
            order.User.PhoneNumber,
            order.Items.Sum(i => i.Quantity),
            string.Join(", ", order.Items.Select(i => $"{i.Quantity}x {i.TicketTypeNameSnapshot}")),
            order.TotalAmount,
            order.Currency.Trim(),
            order.Status.ToString(),
            order.CreatedAtUtc,
            order.UpdatedAtUtc)).ToArray();

        return Results.Ok(response);
    }

    private static async Task<IResult> GetManagedAttendeesAsync(
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken,
        Guid? eventId = null,
        string? eventSlug = null,
        Guid? eventSessionId = null)
    {
        Guid? resolvedEventId = await ResolveScopedEventFilterAsync(eventId, eventSlug, context, dbContext, cancellationToken);
        if ((eventId.HasValue || !string.IsNullOrWhiteSpace(eventSlug)) && !resolvedEventId.HasValue)
            return NotFound("EVENT_NOT_FOUND", "Event was not found.");

        IQueryable<Ticket> query = ScopeTickets(
            dbContext.Tickets.AsNoTracking()
                .Include(item => item.User)
                .Include(item => item.Seat)
                .Include(item => item.OrderItem)
                    .ThenInclude(orderItem => orderItem.Order)
                .Include(item => item.EventSession)
                    .ThenInclude(session => session.Event)
                        .ThenInclude(ev => ev.Organizer),
            context);

        if (resolvedEventId.HasValue)
            query = query.Where(item => item.EventSession.EventId == resolvedEventId.Value);

        if (eventSessionId.HasValue)
            query = query.Where(item => item.EventSessionId == eventSessionId.Value);

        Ticket[] tickets = await query
            .OrderByDescending(item => item.IssuedAtUtc)
            .ThenBy(item => item.TicketCode)
            .Take(500)
            .AsSplitQuery()
            .ToArrayAsync(cancellationToken);

        ManagedAttendeeResponse[] response = tickets.Select(ticket => new ManagedAttendeeResponse(
            ticket.Id,
            ticket.TicketCode,
            ticket.OrderItem.OrderId,
            ticket.OrderItem.Order.OrderNumber,
            ticket.OrderItem.Order.Status.ToString(),
            ticket.EventSession.EventId,
            ticket.EventSession.Event.Slug,
            ticket.EventSession.Event.Name,
            ticket.EventSessionId,
            ticket.EventSession.Name,
            ticket.EventSession.StartsAtUtc,
            ticket.EventSession.EndsAtUtc,
            ticket.UserId,
            ticket.User.DisplayName,
            ticket.User.Email,
            ticket.User.PhoneNumber,
            ticket.OrderItem.TicketTypeNameSnapshot,
            ticket.OrderItem.UnitPrice,
            ticket.OrderItem.Order.Currency.Trim(),
            ticket.Seat is null ? null : $"{ticket.Seat.Section}-{ticket.Seat.RowLabel}-{ticket.Seat.SeatNumber}",
            ticket.Status.ToString(),
            ticket.IssuedAtUtc,
            ticket.CheckedInAtUtc)).ToArray();

        return Results.Ok(response);
    }

    private static async Task<IResult> GetManagedAnalyticsAsync(
        HttpContext context,
        TixFlowDbContext dbContext,
        TimeProvider timeProvider,
        CancellationToken cancellationToken,
        int days = 14,
        Guid? eventId = null,
        string? eventSlug = null)
    {
        days = Math.Clamp(days <= 0 ? 14 : days, 1, 365);
        Guid? resolvedEventId = await ResolveScopedEventFilterAsync(eventId, eventSlug, context, dbContext, cancellationToken);
        if ((eventId.HasValue || !string.IsNullOrWhiteSpace(eventSlug)) && !resolvedEventId.HasValue)
            return NotFound("EVENT_NOT_FOUND", "Event was not found.");

        IQueryable<Event> eventsQuery = Scope(ManagedEvents(dbContext), context);
        IQueryable<Order> ordersQuery = ScopeOrders(
            dbContext.Orders.AsNoTracking()
                .Include(item => item.Items)
                .Include(item => item.EventSession),
            context);
        IQueryable<Ticket> ticketsQuery = ScopeTickets(
            dbContext.Tickets.AsNoTracking()
                .Include(item => item.OrderItem)
                    .ThenInclude(orderItem => orderItem.Order)
                .Include(item => item.EventSession),
            context);

        if (resolvedEventId.HasValue)
        {
            eventsQuery = eventsQuery.Where(item => item.Id == resolvedEventId.Value);
            ordersQuery = ordersQuery.Where(item => item.EventSession.EventId == resolvedEventId.Value);
            ticketsQuery = ticketsQuery.Where(item => item.EventSession.EventId == resolvedEventId.Value);
        }

        Event[] events = await eventsQuery.OrderByDescending(item => item.CreatedAtUtc).ToArrayAsync(cancellationToken);
        Order[] orders = await ordersQuery.AsSplitQuery().ToArrayAsync(cancellationToken);
        Ticket[] tickets = await ticketsQuery.AsSplitQuery().ToArrayAsync(cancellationToken);

        Order[] paidOrders = orders.Where(item => item.Status == OrderStatus.Paid).ToArray();
        Ticket[] activePaidTickets = tickets
            .Where(item => item.OrderItem.Order.Status == OrderStatus.Paid
                && (item.Status == TicketStatus.Issued || item.Status == TicketStatus.Used))
            .ToArray();

        DateTimeOffset nowVn = timeProvider.GetUtcNow().ToOffset(VietnamOffset);
        DateOnly endLocalDate = DateOnly.FromDateTime(nowVn.DateTime);
        DateOnly startLocalDate = endLocalDate.AddDays(-(days - 1));

        var dailySeries = new DailySalesPoint[days];
        for (int index = 0; index < days; index++)
        {
            DateOnly localDate = startLocalDate.AddDays(index);
            Order[] dayPaidOrders = paidOrders
                .Where(item => DateOnly.FromDateTime(item.CreatedAtUtc.ToOffset(VietnamOffset).DateTime) == localDate)
                .ToArray();
            int dayCancelledCount = orders.Count(item =>
                (item.Status is OrderStatus.Cancelled or OrderStatus.Expired or OrderStatus.Refunded)
                && DateOnly.FromDateTime(item.CreatedAtUtc.ToOffset(VietnamOffset).DateTime) == localDate);

            dailySeries[index] = new DailySalesPoint(
                localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                localDate.ToString("dd/MM", CultureInfo.InvariantCulture),
                dayPaidOrders.Sum(item => item.TotalAmount),
                dayPaidOrders.Sum(item => item.Items.Sum(line => line.Quantity)),
                dayPaidOrders.Length,
                dayCancelledCount);
        }

        EventSalesSummary[] eventBreakdown = events.Select(ev =>
        {
            Order[] evPaidOrders = paidOrders.Where(item => item.EventSession.EventId == ev.Id).ToArray();
            int evCancelledOrders = orders.Count(item =>
                item.EventSession.EventId == ev.Id
                && (item.Status is OrderStatus.Cancelled or OrderStatus.Expired or OrderStatus.Refunded));
            Ticket[] evPaidTickets = activePaidTickets.Where(item => item.EventSession.EventId == ev.Id).ToArray();
            int totalCapacity = ev.Sessions
                .SelectMany(session => session.TicketTypes)
                .Sum(ticket => ticket.Inventory is null ? ticket.Capacity : ticket.Inventory.TotalQuantity);

            return new EventSalesSummary(
                ev.Id,
                ev.Slug,
                ev.Name,
                ev.Status.ToString(),
                evPaidOrders.Sum(item => item.Items.Sum(line => line.Quantity)),
                totalCapacity,
                evPaidOrders.Sum(item => item.TotalAmount),
                evPaidOrders.Length,
                evCancelledOrders,
                evPaidTickets.Length,
                evPaidTickets.Count(item => item.Status == TicketStatus.Used));
        }).ToArray();

        var response = new ManagedAnalyticsResponse(
            TimeZone: VietnamTimeZoneId,
            Currency: "VND",
            Days: days,
            WindowStartLocalDate: startLocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            WindowEndLocalDate: endLocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            PolicyNote: "Doanh thu và số vé bán chỉ tính từ đơn hàng có trạng thái Paid. Các đơn PendingPayment, Cancelled, Expired và Refunded được tách riêng và không cộng vào doanh thu.",
            TotalPaidRevenue: paidOrders.Sum(item => item.TotalAmount),
            TotalTicketsSold: paidOrders.Sum(item => item.Items.Sum(line => line.Quantity)),
            TotalPaidOrdersCount: paidOrders.Length,
            TotalIssuedTicketsCount: activePaidTickets.Length,
            TotalCheckedInCount: activePaidTickets.Count(item => item.Status == TicketStatus.Used),
            PendingOrdersCount: orders.Count(item => item.Status == OrderStatus.PendingPayment),
            CancelledOrdersCount: orders.Count(item => item.Status == OrderStatus.Cancelled),
            ExpiredOrdersCount: orders.Count(item => item.Status == OrderStatus.Expired),
            RefundedOrdersCount: orders.Count(item => item.Status == OrderStatus.Refunded),
            ExcludedOrdersAmount: orders
                .Where(item => item.Status is OrderStatus.Cancelled or OrderStatus.Expired or OrderStatus.Refunded)
                .Sum(item => item.TotalAmount),
            WindowPaidRevenue: dailySeries.Sum(point => point.PaidRevenue),
            WindowTicketsSold: dailySeries.Sum(point => point.TicketsSold),
            WindowPaidOrdersCount: dailySeries.Sum(point => point.PaidOrdersCount),
            DailySeries: dailySeries,
            EventBreakdown: eventBreakdown);

        return Results.Ok(response);
    }
}
