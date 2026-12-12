using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;
using TixFlow.Api.Modules.WaitingRoom;
using TixFlow.Application.WaitingRoom;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Identity;
using TixFlow.Domain.WaitingRoom;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Booking.BookingHttpHelpers;
using static TixFlow.Api.Modules.Booking.BookingIdempotencySupport;

namespace TixFlow.Api.Modules.Booking;

internal static class BookingAdmissionGate
{
    public const string AdmissionQueueIdKey = "AdmissionQueueId";

    public static async Task<IResult?> CheckAdmissionAsync(
        Guid sessionId,
        User user,
        string createHoldScope,
        string idempotencyKey,
        string requestHash,
        HttpContext context,
        TixFlowDbContext db,
        AdmissionTokens tokens,
        IServiceProvider services,
        CancellationToken ct)
    {
        WaitingRoomPolicyState? state = await db.WaitingRoomPolicies.AsNoTracking()
            .Where(policy => policy.EventSessionId == sessionId)
            .Select(policy => (WaitingRoomPolicyState?)policy.State)
            .SingleOrDefaultAsync(ct);
        if (state is null or WaitingRoomPolicyState.Disabled) return null;

        // A committed result can be replayed even after a grant expires or Redis restarts.
        IdempotencyRecord? committed = await db.IdempotencyRecords.AsNoTracking()
            .SingleOrDefaultAsync(record => record.UserId == user.Id && record.Scope == createHoldScope
                && record.Key == idempotencyKey && record.IsCompleted, ct);
        if (committed is not null) return ReplayOrConflict(committed, requestHash, context);
        if (state == WaitingRoomPolicyState.Closed)
            return Problem(context, new BookingProblemException(409, "WAITING_ROOM_CLOSED", "This sale is closed."));

        string? tokenText = context.Request.Headers["X-Admission-Token"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(tokenText))
            return Problem(context, new BookingProblemException(409, "WAITING_ROOM_REQUIRED", "An admission token is required."));
        AdmissionClaim? claim = tokens.Read(tokenText);
        if (claim is null || claim.Subject != context.User.FindFirst("sub")?.Value
            || claim.EventSessionId != sessionId || claim.QueueId == Guid.Empty || claim.GrantId == Guid.Empty
            || claim.Nonce == Guid.Empty || claim.IssuedAtUtc > DateTimeOffset.UtcNow.AddSeconds(5))
            return Problem(context, new BookingProblemException(409, "ADMISSION_INVALID", "The admission token is invalid."));
        if (claim.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            return Problem(context, new BookingProblemException(409, "ADMISSION_EXPIRED", "The admission token has expired."));

        try
        {
            string keyHash = HoldRequestCanonicalizer.Sha256(idempotencyKey);
            string result = await services.GetRequiredService<IWaitingRoomStore>().BindIntentAsync(claim.QueueId,
                sessionId, claim.GrantId, claim.Subject, keyHash, requestHash, ct);
            if (result == "OK") context.Items[AdmissionQueueIdKey] = claim.QueueId;
            return result switch
            {
                "OK" => null,
                "EXPIRED" => Problem(context, new BookingProblemException(409, "ADMISSION_EXPIRED", "The grant has expired.")),
                "CONFLICT" => Problem(context, new BookingProblemException(409, "ADMISSION_INTENT_CONFLICT", "The grant is bound to another Hold intent.")),
                _ => Problem(context, new BookingProblemException(409, "ADMISSION_INVALID", "The grant is invalid."))
            };
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            context.Response.Headers.RetryAfter = "3";
            return Problem(context, new BookingProblemException(503, "WAITING_ROOM_UNAVAILABLE", "Admission is unavailable.", retryable: true));
        }
    }

    public static Guid? GetActiveQueueId(HttpContext context) =>
        context.Items.TryGetValue(AdmissionQueueIdKey, out object? queueValue) && queueValue is Guid queueId
            ? queueId
            : null;

    public static async Task TryActivateAdmissionAsync(
        HttpContext context,
        Guid eventSessionId,
        Guid holdId,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        if (GetActiveQueueId(context) is not Guid activeQueueId) return;

        var store = context.RequestServices.GetRequiredService<IWaitingRoomStore>();
        try
        {
            if (!await store.ActivateAsync(activeQueueId, eventSessionId, holdId, expiresAt, cancellationToken))
                await store.RestoreAsync(activeQueueId, eventSessionId, holdId, expiresAt, cancellationToken);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("TixFlow.WaitingRoom")
                .LogWarning("Active admission repair deferred for Hold {HoldId}", holdId);
        }
    }

    public static async Task TryReleaseAdmissionAsync(HttpContext context, Hold hold, CancellationToken ct)
    {
        if (hold.AdmissionQueueId is not Guid queueId) return;
        try
        {
            await context.RequestServices.GetRequiredService<IWaitingRoomStore>()
                .ReleaseAsync(queueId, hold.EventSessionId, hold.Id, ct);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("TixFlow.WaitingRoom")
                .LogWarning("Active admission release deferred for Hold {HoldId}", hold.Id);
        }
    }

    public static async Task RecordHoldOutcomeAsync(
        Guid eventSessionId,
        int status,
        long elapsedMilliseconds,
        IServiceProvider services,
        IAdmissionBudgetStore budgets,
        PredictiveAdmissionOptions predictiveOptions,
        PredictiveTrafficStore predictiveTraffic)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        try
        {
            await budgets.RecordOutcomeAsync(eventSessionId, status, elapsedMilliseconds, timeout.Token);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException or OperationCanceledException)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger("TixFlow.WaitingRoom")
                .LogWarning("Admission telemetry unavailable for session {SessionId}", eventSessionId);
        }

        if (predictiveOptions.ShadowEnabled)
        {
            using var sampleTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            await predictiveTraffic.RecordHoldAsync(eventSessionId, sampleTimeout.Token);
        }
    }
}
