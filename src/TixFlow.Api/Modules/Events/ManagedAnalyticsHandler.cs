using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Events;
using TixFlow.Domain.Orders;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Events.CatalogManagementHelpers;

namespace TixFlow.Api.Modules.Events;

internal static class ManagedAnalyticsHandler
{
    public static async Task<IResult> GetManagedAnalyticsAsync(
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

        DailySalesPoint[] dailySeries = BuildDailySeries(orders, paidOrders, startLocalDate, days);
        EventSalesSummary[] eventBreakdown = BuildEventBreakdown(events, orders, paidOrders, activePaidTickets);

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

    private static DailySalesPoint[] BuildDailySeries(
        Order[] orders,
        Order[] paidOrders,
        DateOnly startLocalDate,
        int days)
    {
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

        return dailySeries;
    }

    private static EventSalesSummary[] BuildEventBreakdown(
        Event[] events,
        Order[] orders,
        Order[] paidOrders,
        Ticket[] activePaidTickets) =>
        events.Select(ev =>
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
}
