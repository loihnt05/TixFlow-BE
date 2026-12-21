using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Events;
using TixFlow.Domain.Identity;
using TixFlow.Domain.Orders;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Orders.OrdersSupport;

namespace TixFlow.Api.Modules.Orders;

internal static class CheckoutHandlers
{
    public static Task<IResult> CheckoutAsync(
        Guid holdId,
        HttpContext context,
        TixFlowDbContext db,
        CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(() =>
        {
            db.ChangeTracker.Clear();
            return CheckoutCoreAsync(holdId, context, db, ct);
        });

    public static async Task<IResult> ListOrdersAsync(HttpContext context, TixFlowDbContext db, CancellationToken ct)
    {
        User user = CurrentUser(context);
        context.Response.Headers.CacheControl = "no-store";
        bool admin = user.Role == UserRole.Admin;
        Guid[] ids = await db.Orders.AsNoTracking().Where(x => admin || x.UserId == user.Id)
            .OrderByDescending(x => x.CreatedAtUtc).Take(100).Select(x => x.Id).ToArrayAsync(ct);
        var data = new List<object>(ids.Length);
        foreach (Guid id in ids) data.Add(await OrderDto(db, id, ct));
        context.Response.Headers.CacheControl = "no-store";
        return Json(context, new { data, page = new { limit = 100, nextCursor = (string?)null } }, 200);
    }

    public static async Task<IResult> GetOrderAsync(
        Guid orderId,
        HttpContext context,
        TixFlowDbContext db,
        CancellationToken ct)
    {
        User user = CurrentUser(context);
        bool exists = await db.Orders.AsNoTracking()
            .AnyAsync(x => x.Id == orderId && (user.Role == UserRole.Admin || x.UserId == user.Id), ct);
        if (!exists) return NotFound(context);
        context.Response.Headers.CacheControl = "no-store";
        return Json(context, new { data = await OrderDto(db, orderId, ct) }, 200);
    }

    private static async Task<IResult> CheckoutCoreAsync(
        Guid holdId,
        HttpContext context,
        TixFlowDbContext db,
        CancellationToken ct)
    {
        User user = CurrentUser(context);
        context.Response.Headers.CacheControl = "no-store";
        if (!TryKey(context, out string key))
            return Problem(context, 400, "IDEMPOTENCY_KEY_REQUIRED", "A valid Idempotency-Key is required.");
        bool admin = user.Role == UserRole.Admin;
        var reference = await db.Holds.AsNoTracking().Where(x => x.Id == holdId && (admin || x.UserId == user.Id))
            .Select(x => new { x.Id, x.EventSessionId, x.UserId }).SingleOrDefaultAsync(ct);
        if (reference is null) return NotFound(context);

        string scope = $"checkout:{holdId:N}";
        IdempotencyRecord? replayRecord = await db.IdempotencyRecords.AsNoTracking()
            .SingleOrDefaultAsync(x => x.UserId == user.Id && x.Scope == scope && x.Key == key, ct);
        long expected = 0;
        string requestHash = string.Empty;
        if (replayRecord is not null)
        {
            if (!TryVersion(context, out expected))
                return Problem(context, 400, "EXPECTED_VERSION_REQUIRED", "A valid X-Expected-Version is required.");
            requestHash = Sha256($"{holdId:N}:{expected}");
            IResult? replay = ReplayOrConflict(replayRecord, requestHash, context);
            if (replay is not null) return replay;
        }

        Order? existing = await db.Orders.Include(x => x.Items).AsNoTracking()
            .SingleOrDefaultAsync(x => x.HoldId == holdId, ct);
        if (existing is not null) return Json(context, new { data = await OrderDto(db, existing.Id, ct) }, 200);
        if (!TryVersion(context, out expected))
            return Problem(context, 400, "EXPECTED_VERSION_REQUIRED", "A valid X-Expected-Version is required.");
        requestHash = Sha256($"{holdId:N}:{expected}");

        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(ct);
        var sessionRef = await db.EventSessions.AsNoTracking().Where(x => x.Id == reference.EventSessionId)
            .Select(x => new { x.Id, x.EventId }).SingleAsync(ct);
        // Checkout only reads catalog state. Shared locks still exclude lifecycle
        // writers, while independent holds can create orders concurrently.
        Event? eventItem = await db.Events.FromSqlInterpolated($"SELECT * FROM events WHERE id = {sessionRef.EventId} FOR SHARE").SingleOrDefaultAsync(ct);
        EventSession? session = await db.EventSessions.FromSqlInterpolated($"SELECT * FROM event_sessions WHERE id = {sessionRef.Id} FOR SHARE").SingleOrDefaultAsync(ct);
        Hold? hold = await db.Holds.FromSqlInterpolated($"SELECT * FROM holds WHERE id = {holdId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (hold is null || (hold.UserId != user.Id && !admin)) return NotFound(context);
        replayRecord = await db.IdempotencyRecords.SingleOrDefaultAsync(
            x => x.UserId == user.Id && x.Scope == scope && x.Key == key, ct);
        if (replayRecord is not null)
        {
            IResult? replay = ReplayOrConflict(replayRecord, requestHash, context);
            if (replay is not null) return replay;
        }
        existing = await db.Orders.AsNoTracking().SingleOrDefaultAsync(x => x.HoldId == holdId, ct);
        if (existing is not null)
        {
            await tx.CommitAsync(ct);
            return Json(context, new { data = await OrderDto(db, existing.Id, ct) }, 200);
        }
        if (hold.Version != expected) return Problem(context, 409, "VERSION_CONFLICT", "The Hold version has changed.");
        DateTimeOffset now = await DbNow(db, ct);
        if (hold.Status != HoldStatus.Active || now >= hold.ExpiresAtUtc)
            return Problem(context, 409, "HOLD_EXPIRED", "Only an active Hold before its deadline can be checked out.");
        if (eventItem?.Status != EventStatus.Published || session is null || session.Status is SessionStatus.Cancelled or SessionStatus.Completed)
            return Problem(context, 409, "EVENT_CANCELLED", "The event or session is no longer available.");

        List<HoldItem> items = await db.HoldItems.Where(x => x.HoldId == holdId).OrderBy(x => x.Id).ToListAsync(ct);
        if (items.Count == 0) return Problem(context, 409, "INVALID_STATE", "The Hold has no items.");
        string orderNumber = $"TF-{now:yyyyMMdd}-{Guid.NewGuid():N}"[..22].ToUpperInvariant();
        var order = new Order(user.Id, hold.EventSessionId, hold.Id, orderNumber, hold.TotalAmount);
        var ledger = new IdempotencyRecord(user.Id, scope, key, requestHash, now.AddHours(24));
        db.IdempotencyRecords.Add(ledger);
        db.Orders.Add(order);
        var itemLinks = new Dictionary<Guid, OrderItem>();
        foreach (HoldItem item in items)
        {
            var orderItem = new OrderItem(order.Id, item.TicketTypeId, item.Quantity, item.UnitPrice,
                item.TicketTypeNameSnapshot, item.ServiceFee);
            db.OrderItems.Add(orderItem);
            itemLinks[item.Id] = orderItem;
        }
        await db.SaveChangesAsync(ct);
        foreach (var pair in itemLinks)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE seat_allocations SET order_item_id = {pair.Value.Id}, updated_at_utc = {now}
                WHERE hold_item_id = {pair.Key} AND status = 'Held'
                """, ct);
        string responseBody = JsonSerializer.Serialize(new { data = await OrderDto(db, order.Id, ct) }, JsonOptions);
        ledger.Complete(201, responseBody, now);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        context.Response.Headers.Location = $"/api/v1/orders/{order.Id}";
        return JsonText(responseBody, 201);
    }
}
