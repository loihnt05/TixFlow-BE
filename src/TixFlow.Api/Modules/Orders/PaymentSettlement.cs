using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Events;
using TixFlow.Domain.Orders;
using TixFlow.Infrastructure.Persistence;

namespace TixFlow.Api.Modules.Orders;

public static class PaymentSettlement
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public static Task<OrdersModule.SettlementReceipt> ProcessAsync(
        TixFlowDbContext db,
        OrdersModule.MockPaymentCallback callback,
        CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(() =>
        {
            db.ChangeTracker.Clear();
            return ProcessCoreAsync(db, callback, ct);
        });

    private static async Task<OrdersModule.SettlementReceipt> ProcessCoreAsync(
        TixFlowDbContext db,
        OrdersModule.MockPaymentCallback callback,
        CancellationToken ct)
    {
        if (callback.Outcome is not ("Succeeded" or "Failed") || string.IsNullOrWhiteSpace(callback.ProviderEventId)
            || callback.ProviderEventId.Length > 200 || string.IsNullOrWhiteSpace(callback.ProviderTransactionId)
            || callback.ProviderTransactionId.Length > 200 || callback.Amount < 0
            || string.IsNullOrWhiteSpace(callback.Currency) || callback.Currency.Length != 3
            || callback.FailureReason?.Length > 80)
            throw new ArgumentException("Malformed payment callback.");

        string payload = JsonSerializer.Serialize(callback, JsonOptions);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(ct);
        int inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO payment_webhook_events (id, provider, provider_event_id, payload, received_at_utc)
            VALUES ({Guid.NewGuid()}, 'mock', {callback.ProviderEventId}, CAST({payload} AS jsonb), clock_timestamp())
            ON CONFLICT (provider, provider_event_id) DO NOTHING
            """, ct);
        if (inserted == 0)
        {
            string? old = await db.PaymentWebhookEvents.AsNoTracking()
                .Where(x => x.Provider == "mock" && x.ProviderEventId == callback.ProviderEventId)
                .Select(x => x.Payload).SingleAsync(ct);
            OrdersModule.MockPaymentCallback? previous = old is null
                ? null : JsonSerializer.Deserialize<OrdersModule.MockPaymentCallback>(old, JsonOptions);
            if (previous != callback)
                return new("Ignored", "WEBHOOK_EVENT_CONFLICT");
            return new("Duplicate", null);
        }

        var reference = await db.Payments.AsNoTracking().Where(x => x.Id == callback.PaymentId)
            .Select(x => new { x.OrderId, x.Order.HoldId, x.Order.EventSessionId }).SingleOrDefaultAsync(ct);
        if (reference is null) return await Finish(db, tx, callback.ProviderEventId, "Ignored", "PAYMENT_NOT_FOUND", ct);

        var sessionRef = await db.EventSessions.AsNoTracking().Where(x => x.Id == reference.EventSessionId)
            .Select(x => new { x.EventId }).SingleAsync(ct);
        // Settlement only reads the catalog parents. Shared locks still exclude catalog
        // changes while allowing independent orders for this sale to settle together.
        Event? eventItem = await db.Events.FromSqlInterpolated($"SELECT * FROM events WHERE id = {sessionRef.EventId} FOR SHARE").SingleAsync(ct);
        EventSession? session = await db.EventSessions.FromSqlInterpolated($"SELECT * FROM event_sessions WHERE id = {reference.EventSessionId} FOR SHARE").SingleAsync(ct);
        Hold? hold = await db.Holds.FromSqlInterpolated($"SELECT * FROM holds WHERE id = {reference.HoldId} FOR UPDATE").SingleAsync(ct);
        Order? order = await db.Orders.FromSqlInterpolated($"SELECT * FROM orders WHERE id = {reference.OrderId} FOR UPDATE").SingleAsync(ct);
        Payment? payment = await db.Payments.FromSqlInterpolated($"SELECT * FROM payments WHERE id = {callback.PaymentId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (payment is null) return await Finish(db, tx, callback.ProviderEventId, "Ignored", "PAYMENT_NOT_FOUND", ct);
        if (payment.Status != PaymentStatus.Pending || order.Status != OrderStatus.PendingPayment)
            return await Finish(db, tx, callback.ProviderEventId, "Ignored", "PAYMENT_NOT_PENDING", ct);
        if (payment.Amount != callback.Amount || !string.Equals(payment.Currency, callback.Currency, StringComparison.Ordinal))
            return await Finish(db, tx, callback.ProviderEventId, "Ignored", "PAYMENT_AMOUNT_MISMATCH", ct);

        DateTimeOffset now = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
        bool expired = now >= hold.ExpiresAtUtc || hold.Status != HoldStatus.Active;
        bool cancelled = eventItem.Status != EventStatus.Published || session.Status is SessionStatus.Cancelled or SessionStatus.Completed;
        if (expired || cancelled)
        {
            string reason = expired ? "ORDER_EXPIRED" : "EVENT_CANCELLED";
            await ReleaseHold(db, hold, order, payment, now, reason, ct);
            return await Finish(db, tx, callback.ProviderEventId, "Ignored", reason, ct);
        }

        if (callback.Outcome == "Failed")
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE payments SET status = 'Failed', failure_reason = {callback.FailureReason ?? "MOCK_DECLINED"},
                    provider_transaction_id = {callback.ProviderTransactionId}, updated_at_utc = {now}
                WHERE id = {payment.Id} AND status = 'Pending'
                """, ct);
            return await Finish(db, tx, callback.ProviderEventId, "Processed", null, ct);
        }

        await CommitPaidOrderAsync(db, hold, order, payment, callback, now, ct);
        return await Finish(db, tx, callback.ProviderEventId, "Processed", null, ct);
    }

    private static async Task CommitPaidOrderAsync(
        TixFlowDbContext db,
        Hold hold,
        Order order,
        Payment payment,
        OrdersModule.MockPaymentCallback callback,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var held = await db.HoldItems.AsNoTracking().Where(x => x.HoldId == hold.Id)
            .Select(x => new { x.TicketTypeId, x.Quantity }).ToArrayAsync(ct);
        foreach (var item in held.OrderBy(x => x.TicketTypeId))
        {
            int changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE ticket_inventories SET held_quantity = held_quantity - {item.Quantity},
                    sold_quantity = sold_quantity + {item.Quantity}, version = version + 1, updated_at_utc = {now}
                WHERE ticket_type_id = {item.TicketTypeId} AND held_quantity >= {item.Quantity}
                """, ct);
            if (changed != 1) throw new InvalidOperationException("Held inventory invariant was violated during payment settlement.");
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE seat_allocations SET status = 'Sold', hold_item_id = NULL, expires_at_utc = NULL, updated_at_utc = {now}
            WHERE hold_item_id IN (SELECT id FROM hold_items WHERE hold_id = {hold.Id}) AND status = 'Held'
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE holds SET status = 'Confirmed', version = version + 1, updated_at_utc = {now}
            WHERE id = {hold.Id} AND status = 'Active'
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE orders SET status = 'Paid', version = version + 1, updated_at_utc = {now}
            WHERE id = {order.Id} AND status = 'PendingPayment'
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE payments SET status = 'Succeeded', provider_transaction_id = {callback.ProviderTransactionId},
                paid_at_utc = {now}, updated_at_utc = {now}
            WHERE id = {payment.Id} AND status = 'Pending'
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH requested AS (
                INSERT INTO ticket_issuance_requests(order_id) VALUES ({order.Id})
                ON CONFLICT DO NOTHING RETURNING order_id
            )
            INSERT INTO outbox_messages(id, type, payload, occurred_at_utc, correlation_id)
            SELECT {Guid.NewGuid()}, 'OrderPaid', jsonb_build_object('orderId', order_id), {now}, order_id::text
            FROM requested
            """, ct);
    }

    private static async Task ReleaseHold(
        TixFlowDbContext db,
        Hold hold,
        Order order,
        Payment payment,
        DateTimeOffset now,
        string reason,
        CancellationToken ct)
    {
        var held = await db.HoldItems.AsNoTracking().Where(x => x.HoldId == hold.Id && hold.Status == HoldStatus.Active)
            .Select(x => new { x.TicketTypeId, x.Quantity }).ToArrayAsync(ct);
        foreach (var item in held.OrderBy(x => x.TicketTypeId))
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE ticket_inventories SET held_quantity = held_quantity - {item.Quantity},
                    version = version + 1, updated_at_utc = {now} WHERE ticket_type_id = {item.TicketTypeId}
                """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE seat_allocations SET status = 'Released',
                expires_at_utc = NULL, updated_at_utc = {now}
            WHERE hold_item_id IN (SELECT id FROM hold_items WHERE hold_id = {hold.Id}) AND status = 'Held'
            """, ct);
        string holdStatus = reason == "ORDER_EXPIRED" ? "Expired" : "Cancelled";
        string orderStatus = reason == "ORDER_EXPIRED" ? "Expired" : "Cancelled";
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE holds SET status = {holdStatus}, version = version + 1, updated_at_utc = {now} WHERE id = {hold.Id} AND status = 'Active'", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE orders SET status = {orderStatus}, version = version + 1, updated_at_utc = {now} WHERE id = {order.Id} AND status = 'PendingPayment'", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE payments SET status = 'Failed', failure_reason = {reason}, updated_at_utc = {now} WHERE id = {payment.Id} AND status = 'Pending'", ct);
    }

    private static async Task<OrdersModule.SettlementReceipt> Finish(
        TixFlowDbContext db,
        IDbContextTransaction tx,
        string eventId,
        string disposition,
        string? reason,
        CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE payment_webhook_events SET processed_at_utc = clock_timestamp(), disposition = {disposition}, reason = {reason}
            WHERE provider = 'mock' AND provider_event_id = {eventId}
            """, ct);
        await tx.CommitAsync(ct);
        return new(disposition, reason);
    }
}

public sealed class MockPaymentSimulator(IServiceScopeFactory scopeFactory, ILogger<MockPaymentSimulator> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
                TixFlowDbContext db = scope.ServiceProvider.GetRequiredService<TixFlowDbContext>();
                var job = await db.OutboxMessages.AsNoTracking()
                    .Where(x => x.Type == "MockPaymentRequested" && x.ProcessedAtUtc == null)
                    .OrderBy(x => x.OccurredAtUtc).Select(x => new { x.Id, x.Payload }).FirstOrDefaultAsync(stoppingToken);
                if (job is null)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(300), stoppingToken);
                    continue;
                }
                OrdersModule.MockPaymentJob? parsed = JsonSerializer.Deserialize<OrdersModule.MockPaymentJob>(job.Payload,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (parsed is null) throw new InvalidOperationException("Malformed mock payment job.");
                await Task.Delay(TimeSpan.FromMilliseconds(400), stoppingToken);
                OrdersModule.MockOutcome outcome = Enum.Parse<OrdersModule.MockOutcome>(parsed.Outcome, true);
                Payment? payment = await db.Payments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == parsed.PaymentId, stoppingToken);
                if (payment is not null)
                {
                    var callback = new OrdersModule.MockPaymentCallback($"mock-event-{parsed.PaymentId:N}", parsed.PaymentId,
                        $"mock-txn-{parsed.PaymentId:N}", outcome == OrdersModule.MockOutcome.Succeeded ? "Succeeded" : "Failed",
                        payment.Amount, payment.Currency, DateTimeOffset.UtcNow,
                        outcome == OrdersModule.MockOutcome.Timeout ? "MOCK_TIMEOUT" : "MOCK_DECLINED");
                    await PaymentSettlement.ProcessAsync(db, callback, stoppingToken);
                }
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE outbox_messages SET processed_at_utc = clock_timestamp(), attempt_count = attempt_count + 1 WHERE id = {job.Id}", stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                logger.LogWarning("Mock payment simulator will retry ({FailureType}).", exception.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
    }
}
