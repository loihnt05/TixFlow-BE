using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Orders;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Events.CatalogManagementHelpers;

namespace TixFlow.Api.Modules.Events;

internal static class ManagementReportingHandlers
{
    public static async Task<IResult> GetManagedOrdersAsync(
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

    public static async Task<IResult> GetManagedAttendeesAsync(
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
}
