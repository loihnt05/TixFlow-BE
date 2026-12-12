using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using TixFlow.Api.Authentication;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Identity;
using TixFlow.Infrastructure.Persistence;

namespace TixFlow.Api.Modules.Orders;

internal static class OrdersSupport
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<object> OrderDto(TixFlowDbContext db, Guid id, CancellationToken ct)
    {
        var order = await db.Orders.AsNoTracking().Where(x => x.Id == id).Select(x => new
        {
            x.Id, x.OrderNumber, x.Status, x.TotalAmount, x.Currency, x.CreatedAtUtc, x.Version,
            x.Hold.ExpiresAtUtc, x.EventSession.Name, EventName = x.EventSession.Event.Name,
            LatestPaymentId = x.Payments.OrderByDescending(p => p.CreatedAtUtc).Select(p => (Guid?)p.Id).FirstOrDefault()
        }).SingleAsync(ct);
        var items = await db.OrderItems.AsNoTracking().Where(x => x.OrderId == id).Select(x => new
        {
            x.Id, x.TicketTypeId, x.TicketTypeNameSnapshot, x.Quantity, x.UnitPrice, x.ServiceFee,
            LineTotal = x.UnitPrice * x.Quantity + x.ServiceFee
        }).ToArrayAsync(ct);
        return new
        {
            order.Id, order.OrderNumber, order.Status, order.TotalAmount, order.Currency, order.CreatedAtUtc,
            order.Version, order.ExpiresAtUtc, EventSessionName = order.Name, order.EventName,
            order.LatestPaymentId, Items = items
        };
    }

    public static async Task<object> PaymentDto(TixFlowDbContext db, Guid id, CancellationToken ct) =>
        await db.Payments.AsNoTracking().Where(x => x.Id == id).Select(x => new
        {
            x.Id, x.OrderId, x.Status, x.Amount, x.Currency, x.ProviderTransactionId,
            x.FailureReason, x.CreatedAtUtc, x.PaidAtUtc
        }).SingleAsync(ct);

    public static User CurrentUser(HttpContext context) => context.Items[LocalUserMiddleware.UserKey] as User
        ?? throw new InvalidOperationException("The authorized local user is unavailable.");

    public static bool TryKey(HttpContext context, out string key)
    {
        key = context.Request.Headers["Idempotency-Key"].FirstOrDefault()?.Trim() ?? string.Empty;
        return key.Length is >= 1 and <= 120 && key.All(c => c is >= '!' and <= '~');
    }

    public static IResult? ReplayOrConflict(IdempotencyRecord record, string requestHash, HttpContext context)
    {
        if (!string.Equals(record.RequestHash, requestHash, StringComparison.Ordinal))
            return Problem(context, 409, "IDEMPOTENCY_KEY_REUSED", "This key was used for a different request.");
        if (!record.IsCompleted || record.ResponseStatusCode is null || record.ResponseBody is null)
            return Problem(context, 409, "REQUEST_IN_PROGRESS", "A request with this key is still in progress.");
        context.Response.Headers["Idempotency-Replayed"] = "true";
        context.Response.Headers.CacheControl = "no-store";
        return JsonText(record.ResponseBody, record.ResponseStatusCode.Value);
    }

    public static bool TryVersion(HttpContext context, out long version) =>
        long.TryParse(context.Request.Headers["X-Expected-Version"].FirstOrDefault(), NumberStyles.None,
            CultureInfo.InvariantCulture, out version) && version >= 0;

    public static async Task<DateTimeOffset> DbNow(TixFlowDbContext db, CancellationToken ct) =>
        await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);

    public static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static IResult Json(HttpContext context, object value, int status) =>
        Results.Text(JsonSerializer.Serialize(value, JsonOptions), "application/json", Encoding.UTF8, status);

    public static IResult JsonText(string body, int status) =>
        Results.Text(body, "application/json", Encoding.UTF8, status);

    public static IResult Problem(HttpContext context, int status, string code, string detail) =>
        (TixFlow.Api.Contracts.ApiErrorResponse.Create(context, status, code, detail) with
        {
            Type = $"/problems/{code.ToLowerInvariant().Replace('_', '-')}"
        }).ToResult();

    public static IResult NotFound(HttpContext context) =>
        Problem(context, 404, "RESOURCE_NOT_FOUND", "The requested resource was not found.");
}
