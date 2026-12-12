using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Identity;
using TixFlow.Domain.Messaging;
using TixFlow.Domain.Orders;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Orders.OrdersSupport;

namespace TixFlow.Api.Modules.Orders;

internal static class MockPaymentHandlers
{
    public static Task<IResult> CreateMockPaymentAsync(
        Guid orderId,
        OrdersModule.MockPaymentRequest request,
        HttpContext context,
        TixFlowDbContext db,
        CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(() =>
        {
            db.ChangeTracker.Clear();
            return CreateMockPaymentCoreAsync(orderId, request, context, db, ct);
        });

    public static async Task<IResult> GetPaymentAsync(
        Guid paymentId,
        HttpContext context,
        TixFlowDbContext db,
        CancellationToken ct)
    {
        User user = CurrentUser(context);
        bool authorized = await db.Payments.AsNoTracking().AnyAsync(x => x.Id == paymentId &&
            (user.Role == UserRole.Admin || x.Order.UserId == user.Id), ct);
        if (!authorized) return NotFound(context);
        context.Response.Headers.CacheControl = "no-store";
        return Json(context, new { data = await PaymentDto(db, paymentId, ct) }, 200);
    }

    public static async Task<IResult> ReceiveMockWebhookAsync(
        OrdersModule.MockPaymentCallback callback,
        HttpContext context,
        TixFlowDbContext db,
        CancellationToken ct)
    {
        OrdersModule.SettlementReceipt result = await PaymentSettlement.ProcessAsync(db, callback, ct);
        return Json(context, new { data = result }, 200);
    }

    private static async Task<IResult> CreateMockPaymentCoreAsync(
        Guid orderId,
        OrdersModule.MockPaymentRequest request,
        HttpContext context,
        TixFlowDbContext db,
        CancellationToken ct)
    {
        User user = CurrentUser(context);
        context.Response.Headers.CacheControl = "no-store";
        if (!TryKey(context, out string key))
            return Problem(context, 400, "IDEMPOTENCY_KEY_REQUIRED", "A valid Idempotency-Key is required.");
        if (!Enum.TryParse(request.Outcome, true, out OrdersModule.MockOutcome outcome) || !Enum.IsDefined(outcome))
            return Problem(context, 422, "VALIDATION_ERROR", "Outcome must be Succeeded, Failed, or Timeout.");
        Order? order = await db.Orders.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == orderId && x.UserId == user.Id, ct);
        if (order is null) return NotFound(context);
        string digest = Sha256($"{user.Id:N}:createMockPayment:{orderId:N}:{key}");
        string scope = $"createMockPayment:{orderId:N}";
        IdempotencyRecord? previous = await db.IdempotencyRecords.AsNoTracking()
            .SingleOrDefaultAsync(x => x.UserId == user.Id && x.Scope == scope && x.Key == key, ct);
        long expected = 0;
        string requestHash = string.Empty;
        if (previous is not null)
        {
            if (!TryVersion(context, out expected))
                return Problem(context, 400, "EXPECTED_VERSION_REQUIRED", "A valid X-Expected-Version is required.");
            requestHash = Sha256($"{orderId:N}:{outcome}:{expected}");
            IResult? replay = ReplayOrConflict(previous, requestHash, context);
            if (replay is not null) return replay;
        }
        if (!TryVersion(context, out expected))
            return Problem(context, 400, "EXPECTED_VERSION_REQUIRED", "A valid X-Expected-Version is required.");
        requestHash = Sha256($"{orderId:N}:{outcome}:{expected}");
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(ct);
        order = await db.Orders.FromSqlInterpolated($"SELECT * FROM orders WHERE id = {orderId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (order is null || order.UserId != user.Id) return NotFound(context);
        previous = await db.IdempotencyRecords.SingleOrDefaultAsync(
            x => x.UserId == user.Id && x.Scope == scope && x.Key == key, ct);
        if (previous is not null)
        {
            IResult? replay = ReplayOrConflict(previous, requestHash, context);
            if (replay is not null) return replay;
        }
        if (order.Version != expected) return Problem(context, 409, "VERSION_CONFLICT", "The Order version has changed.");
        if (order.Status != OrderStatus.PendingPayment) return Problem(context, 409, "PAYMENT_ALREADY_SUCCEEDED", "This order is no longer payable.");
        if (await db.Payments.AnyAsync(x => x.OrderId == orderId && x.Status == PaymentStatus.Pending, ct))
            return Problem(context, 409, "PAYMENT_IN_PROGRESS", "A payment attempt is already pending.");
        DateTimeOffset now = await DbNow(db, ct);
        Guid paymentId = Guid.NewGuid();
        var ledger = new IdempotencyRecord(user.Id, scope, key, requestHash, now.AddHours(24));
        db.IdempotencyRecords.Add(ledger);
        // Keep the request outcome with the attempt and enqueue only after all database work commits.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO payments (id, order_id, idempotency_key, method, status, amount, currency, mock_outcome, created_at_utc, updated_at_utc)
            VALUES ({paymentId}, {orderId}, {digest}, 'Mock', 'Pending', {order.TotalAmount}, {order.Currency}, {outcome.ToString()}, {now}, {now})
            """, ct);
        string payload = JsonSerializer.Serialize(new OrdersModule.MockPaymentJob(paymentId, outcome.ToString()), JsonOptions);
        db.OutboxMessages.Add(new OutboxMessage("MockPaymentRequested", payload, now));
        await db.SaveChangesAsync(ct);
        string responseBody = JsonSerializer.Serialize(new { data = await PaymentDto(db, paymentId, ct) }, JsonOptions);
        ledger.Complete(201, responseBody, now);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        context.Response.Headers.Location = $"/api/v1/payments/{paymentId}";
        return JsonText(responseBody, 201);
    }
}
