using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TixFlow.Api.Authentication;
using TixFlow.Domain.Common;
using TixFlow.Domain.Events;
using TixFlow.Domain.Identity;
using TixFlow.Domain.Orders;
using TixFlow.Infrastructure.Persistence;
using TixFlow.Infrastructure.Processing;

namespace TixFlow.Api.Modules.Tickets;

internal static class TicketQueryHandlers
{
    public static async Task<IResult> ListAsync(
        HttpContext context,
        TixFlowDbContext db,
        Guid? orderId,
        CancellationToken ct)
    {
        IQueryable<Ticket> query = Owned(db, context);
        if (orderId.HasValue) query = query.Where(x => x.OrderItem.OrderId == orderId);
        TicketsModule.TicketView[] rows = await Details(
            query.OrderByDescending(x => x.IssuedAtUtc).ThenBy(x => x.Id).Take(500)).ToArrayAsync(ct);
        return Results.Ok(new { data = rows });
    }

    public static async Task<IResult> GetAsync(
        Guid ticketId,
        HttpContext context,
        TixFlowDbContext db,
        CancellationToken ct)
    {
        TicketsModule.TicketView? ticket = await Details(Owned(db, context).Where(x => x.Id == ticketId))
            .SingleOrDefaultAsync(ct);
        return ticket is null ? Error(404, "RESOURCE_NOT_FOUND") : Results.Ok(new { data = ticket });
    }

    public static async Task<IResult> GetQrAsync(
        Guid ticketId,
        string? supportReason,
        HttpContext context,
        TixFlowDbContext db,
        IConfiguration configuration,
        CancellationToken ct)
    {
        var user = (User)context.Items[LocalUserMiddleware.UserKey]!;
        context.Response.Headers.CacheControl = "no-store";
        bool admin = user.Role == UserRole.Admin;
        if (admin && (string.IsNullOrWhiteSpace(supportReason) || supportReason.Length > 1000))
            return Error(400, "SUPPORT_REASON_REQUIRED");

        var ticket = await db.Tickets.AsNoTracking()
            .Where(x => x.Id == ticketId && (x.UserId == user.Id || admin))
            .Select(x => new
            {
                x.Id, x.QrNonce, x.QrKeyId, x.QrTokenHash, x.QrImage, x.Status,
                OrderStatus = x.OrderItem.Order.Status,
                EventStatus = x.EventSession.Event.Status,
                SessionStatus = x.EventSession.Status
            })
            .SingleOrDefaultAsync(ct);
        if (ticket is null) return Error(404, "RESOURCE_NOT_FOUND");
        if (ticket.Status is TicketStatus.Cancelled or TicketStatus.Refunded
            || ticket.OrderStatus != OrderStatus.Paid
            || ticket.EventStatus != EventStatus.Published
            || ticket.SessionStatus is SessionStatus.Cancelled or SessionStatus.Completed)
            return Error(409, "TICKET_INVALID");
        if (ticket.QrNonce is null || ticket.QrKeyId is null || ticket.QrImage is null)
            return Error(409, "QR_NOT_AVAILABLE");

        var signer = new QrTokens(configuration);
        string token = signer.Create(ticket.Id, ticket.QrNonce, ticket.QrKeyId);
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(ticket.QrTokenHash),
                Convert.FromHexString(TicketDelivery.HashToken(token))))
            return Error(503, "QR_KEY_UNAVAILABLE");

        if (admin)
        {
            db.AuditLogs.Add(new AuditLog(user.Id, "TicketQrViewed", "Ticket", ticket.Id.ToString(),
                JsonSerializer.Serialize(new { reason = supportReason }),
                context.Connection.RemoteIpAddress?.ToString()));
            await db.SaveChangesAsync(ct);
        }

        return Results.Ok(new
        {
            data = new
            {
                qrToken = token,
                qrImageDataUrl = "data:image/png;base64," +
                    Convert.ToBase64String(signer.ReadImage(ticket.Id, ticket.QrImage, ticket.QrKeyId))
            }
        });
    }

    internal static IResult Error(int status, string code) => Results.Problem(
        statusCode: status,
        title: code,
        extensions: new Dictionary<string, object?> { ["code"] = code });

    private static IQueryable<Ticket> Owned(TixFlowDbContext db, HttpContext context)
    {
        var user = (User)context.Items[LocalUserMiddleware.UserKey]!;
        context.Response.Headers.CacheControl = "no-store";
        // Tickets are personal, including when an Admin buys tickets.
        return db.Tickets.AsNoTracking().Where(x => x.UserId == user.Id);
    }

    private static IQueryable<TicketsModule.TicketView> Details(IQueryable<Ticket> query) => query.Select(x => new TicketsModule.TicketView(
        x.Id, x.TicketCode, x.OrderItem.OrderId, x.UserId, x.EventSession.Event.Slug, x.EventSession.Event.Name,
        x.EventSession.StartsAtUtc, x.EventSession.EndsAtUtc,
        x.EventSession.Event.Venue == null ? "" : x.EventSession.Event.Venue.Name,
        x.OrderItem.TicketTypeNameSnapshot, x.Status.ToString(), x.CheckedInAtUtc,
        x.Seat == null ? null : x.Seat.Section + " / " + x.Seat.RowLabel + " / " + x.Seat.SeatNumber));
}
