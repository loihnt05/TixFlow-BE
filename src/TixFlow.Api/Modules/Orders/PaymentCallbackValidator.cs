using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TixFlow.Infrastructure.Persistence;

namespace TixFlow.Api.Modules.Orders;

internal static class PaymentCallbackValidator
{
    public static void Validate(OrdersModule.MockPaymentCallback callback)
    {
        if (callback.Outcome is not ("Succeeded" or "Failed")
            || string.IsNullOrWhiteSpace(callback.ProviderEventId)
            || callback.ProviderEventId.Length > 200
            || string.IsNullOrWhiteSpace(callback.ProviderTransactionId)
            || callback.ProviderTransactionId.Length > 200
            || callback.Amount < 0
            || string.IsNullOrWhiteSpace(callback.Currency)
            || callback.Currency.Length != 3
            || callback.FailureReason?.Length > 80)
        {
            throw new ArgumentException("Malformed payment callback.");
        }
    }

    public static async Task<OrdersModule.SettlementReceipt?> TryClaimWebhookEventAsync(
        TixFlowDbContext db,
        OrdersModule.MockPaymentCallback callback,
        JsonSerializerOptions jsonOptions,
        CancellationToken ct)
    {
        string payload = JsonSerializer.Serialize(callback, jsonOptions);
        int inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO payment_webhook_events (id, provider, provider_event_id, payload, received_at_utc)
            VALUES ({Guid.NewGuid()}, 'mock', {callback.ProviderEventId}, CAST({payload} AS jsonb), clock_timestamp())
            ON CONFLICT (provider, provider_event_id) DO NOTHING
            """, ct);
        if (inserted != 0) return null;

        string? old = await db.PaymentWebhookEvents.AsNoTracking()
            .Where(x => x.Provider == "mock" && x.ProviderEventId == callback.ProviderEventId)
            .Select(x => x.Payload)
            .SingleAsync(ct);
        OrdersModule.MockPaymentCallback? previous = old is null
            ? null
            : JsonSerializer.Deserialize<OrdersModule.MockPaymentCallback>(old, jsonOptions);
        return previous != callback
            ? new OrdersModule.SettlementReceipt("Ignored", "WEBHOOK_EVENT_CONFLICT")
            : new OrdersModule.SettlementReceipt("Duplicate", null);
    }
}
