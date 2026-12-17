using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TixFlow.Api.Authentication;
using TixFlow.Application.WaitingRoom;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Identity;
using TixFlow.Domain.WaitingRoom;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.WaitingRoom.WaitingRoomHttpHelpers;

namespace TixFlow.Api.Modules.WaitingRoom;

internal static class WaitingRoomStatusHandlers
{
    public static async Task<IResult> StatusAsync(
        Guid queueId,
        HttpContext context,
        IWaitingRoomStore store,
        AdmissionTokens tokens,
        WaitingRoomSaleStateCache saleState,
        TixFlowDbContext db,
        IWaitingRoomAbuseStore abuse,
        IAdmissionBudgetStore budgets,
        IOptions<WaitingRoomAbuseOptions> abuseOptions,
        IOptions<PredictiveAdmissionOptions> predictiveOptions,
        PredictiveTrafficStore trafficStore,
        CancellationToken ct)
    {
        if (queueId == Guid.Empty) return Problem(400, "QUEUE_ID_REQUIRED");
        string subject = context.User.FindFirst("sub")!.Value;
        if (abuseOptions.Value.Enabled && !await abuse.CheckStatusAsync(
                subject, abuseOptions.Value.StatusReadsPerMinute, ct))
        {
            context.Response.Headers.RetryAfter = "60";
            return Problem(429, "WAITING_ROOM_RATE_LIMITED", true);
        }

        bool measure = context.RequestServices.GetRequiredService<IConfiguration>()
            .GetValue<bool>("WaitingRoom:DiagnosticsEnabled");
        Stopwatch? timer = measure ? Stopwatch.StartNew() : null;
        QueueEntrySnapshot? entry = await store.GetAsync(queueId, subject, ct);
        double redisMs = timer?.Elapsed.TotalMilliseconds ?? 0;
        if (entry is null) return Problem(404, "QUEUE_ENTRY_NOT_FOUND");
        if (predictiveOptions.Value.ShadowEnabled)
            await trafficStore.RecordStatusAsync(entry.EventSessionId, ct);

        timer?.Restart();
        WaitingRoomSaleSnapshot? saleSnapshot = null;
        if (entry.Status is "Waiting" or "Admitted")
        {
            saleSnapshot = await saleState.GetSnapshotAsync(entry.EventSessionId, db, ct);
            if (saleSnapshot.IsClosed != false)
            {
                await store.RejectAsync(queueId, subject, ct);
                entry = await store.GetAsync(queueId, subject, ct);
            }
        }
        double saleDbMs = timer?.Elapsed.TotalMilliseconds ?? 0;
        if (entry is null) return Problem(404, "QUEUE_ENTRY_NOT_FOUND");

        int? estimatedWaitSeconds = null;
        if (entry.Status == "Waiting" && saleSnapshot is { PolicyState: WaitingRoomPolicyState.Active })
        {
            int effectiveRate = saleSnapshot.AdaptiveEnabled
                ? (await budgets.CurrentAsync(entry.EventSessionId, ct))?.EffectiveRate ?? saleSnapshot.MaxGrantsPerSecond
                : saleSnapshot.MaxGrantsPerSecond;
            estimatedWaitSeconds = WaitingRoomEstimates.EstimateWaitSeconds(entry.PositionEstimate, effectiveRate);
        }

        string? admissionToken = entry.Status == "Admitted"
            ? tokens.Issue(entry, subject)
            : null;
        if (measure)
            context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("TixFlow.WaitingRoom.Diagnostics")
                .LogInformation("WaitingRoomTiming status RedisMs {RedisMs} SaleDbMs {SaleDbMs}",
                    redisMs, saleDbMs);

        return Results.Ok(new
        {
            data = new
            {
                entry.QueueId,
                entry.EventSessionId,
                entry.Status,
                entry.PositionEstimate,
                entry.ExpiresAtUnixMs,
                entry.GrantId,
                pollAfterMs = PollAfterMs(entry.QueueId),
                admissionToken,
                estimatedWaitSeconds
            }
        });
    }

    public static async Task<IResult> AbandonAsync(
        Guid queueId,
        HttpContext context,
        IWaitingRoomStore store,
        CancellationToken ct)
    {
        if (queueId == Guid.Empty) return Problem(400, "QUEUE_ID_REQUIRED");
        bool found = await store.AbandonAsync(queueId, context.User.FindFirst("sub")!.Value, ct);
        return found ? Results.NoContent() : Problem(404, "QUEUE_ENTRY_NOT_FOUND");
    }

    public static async Task<IResult> HeartbeatAsync(
        Guid holdId,
        HttpContext context,
        TixFlowDbContext db,
        IWaitingRoomStore store,
        CancellationToken ct)
    {
        if (context.Items[LocalUserMiddleware.UserKey] is not User user)
            throw new InvalidOperationException("The authorized local user is unavailable.");

        var hold = await db.Holds.AsNoTracking()
            .Where(item => item.Id == holdId && item.UserId == user.Id)
            .Select(item => new
            {
                item.Id,
                item.EventSessionId,
                item.AdmissionQueueId,
                item.Status,
                item.ExpiresAtUtc
            })
            .SingleOrDefaultAsync(ct);
        if (hold is null || hold.AdmissionQueueId is null) return Problem(404, "ACTIVE_SLOT_NOT_FOUND");
        if (hold.Status != HoldStatus.Active || hold.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            return Problem(409, "ACTIVE_SLOT_EXPIRED");

        if (!await store.ActivateAsync(hold.AdmissionQueueId.Value, hold.EventSessionId,
                hold.Id, hold.ExpiresAtUtc, ct))
            await store.RestoreAsync(hold.AdmissionQueueId.Value, hold.EventSessionId,
                hold.Id, hold.ExpiresAtUtc, ct);

        return Results.Ok(new
        {
            data = new
            {
                holdId = hold.Id,
                queueId = hold.AdmissionQueueId,
                status = "Active",
                expiresAtUtc = hold.ExpiresAtUtc
            }
        });
    }
}
