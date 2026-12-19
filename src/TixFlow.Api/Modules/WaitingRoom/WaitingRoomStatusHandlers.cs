using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using TixFlow.Api.Authentication;
using TixFlow.Application.WaitingRoom;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Identity;
using TixFlow.Domain.WaitingRoom;
using TixFlow.Infrastructure.Persistence;
using TixFlow.WaitingRoom.Core.Protocol;
using static TixFlow.Api.Modules.WaitingRoom.WaitingRoomHttpHelpers;

namespace TixFlow.Api.Modules.WaitingRoom;

internal static class WaitingRoomStatusHandlers
{
    public const string TicketHeaderName = "X-Waiting-Room-Ticket";

    public static async Task<IResult> StatusAsync(
        Guid? queueId,
        HttpContext context,
        IServiceProvider services,
        AdmissionTokens tokens,
        WaitingRoomSaleStateCache saleState,
        TixFlowDbContext db,
        IWaitingRoomAbuseStore abuse,
        IAdmissionBudgetStore budgets,
        IOptions<WaitingRoomAbuseOptions> abuseOptions,
        IOptions<PredictiveAdmissionOptions> predictiveOptions,
        IOptions<WaitingRoomEngineOptions> engineOptions,
        PredictiveTrafficStore trafficStore,
        CancellationToken ct)
    {
        string subject = context.User.FindFirst("sub")!.Value;
        if (abuseOptions.Value.Enabled && !await abuse.CheckStatusAsync(
                subject, abuseOptions.Value.StatusReadsPerMinute, ct))
        {
            context.Response.Headers.RetryAfter = "60";
            return Problem(429, "WAITING_ROOM_RATE_LIMITED", true);
        }

        if (engineOptions.Value.IsDistributed)
        {
            return await HandleDistributedStatusAsync(
                context, subject, services, saleState, db, predictiveOptions.Value, trafficStore, ct);
        }

        if (!queueId.HasValue || queueId.Value == Guid.Empty) return Problem(400, "QUEUE_ID_REQUIRED");
        var resolvedQueueId = queueId.Value;
        var store = services.GetRequiredService<IWaitingRoomStore>();

        bool measure = context.RequestServices.GetRequiredService<IConfiguration>()
            .GetValue<bool>("WaitingRoom:DiagnosticsEnabled");
        Stopwatch? timer = measure ? Stopwatch.StartNew() : null;
        QueueEntrySnapshot? entry = await store.GetAsync(resolvedQueueId, subject, ct);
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
                await store.RejectAsync(resolvedQueueId, subject, ct);
                entry = await store.GetAsync(resolvedQueueId, subject, ct);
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

    public static async Task<IResult> LeaveAsync(
        LeaveQueueRequest request,
        HttpContext context,
        IServiceProvider services,
        IOptions<WaitingRoomEngineOptions> engineOptions,
        CancellationToken ct)
    {
        if (!engineOptions.Value.IsDistributed)
        {
            return Problem(409, "DISTRIBUTED_ENGINE_NOT_ENABLED");
        }

        string? signedTicket = context.Request.Headers[TicketHeaderName].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(signedTicket))
        {
            signedTicket = request.Ticket;
        }

        if (request.EventSessionId == Guid.Empty || string.IsNullOrWhiteSpace(signedTicket))
        {
            return Problem(400, "TICKET_REQUIRED");
        }

        string subject = context.User.FindFirst("sub")!.Value;
        var router = services.GetRequiredService<IDistributedWaitingRoomRouter>();
        var (result, tokenError, notEvicted) = await router.LeaveAsync(signedTicket, request.EventSessionId, subject, ct);
        if (tokenError == TokenVerificationError.Expired)
        {
            return Problem(409, "TICKET_EXPIRED");
        }

        if (tokenError != TokenVerificationError.None)
        {
            return Problem(401, "TICKET_INVALID");
        }

        if (notEvicted || result is null)
        {
            return Problem(409, "TICKET_NOT_EVICTED");
        }

        return Results.Ok(new
        {
            data = new WaitingRoomLeaveData(
                result.TicketId,
                result.EventSessionId,
                result.NodeId,
                result.SignedPass,
                result.ExpiresAtUnixMs)
        });
    }

    public static async Task<IResult> AbandonAsync(
        Guid queueId,
        HttpContext context,
        IServiceProvider services,
        IOptions<WaitingRoomEngineOptions> engineOptions,
        CancellationToken ct)
    {
        if (queueId == Guid.Empty) return Problem(400, "QUEUE_ID_REQUIRED");
        string subject = context.User.FindFirst("sub")!.Value;

        if (engineOptions.Value.IsDistributed)
        {
            string? signedTicket = context.Request.Headers[TicketHeaderName].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(signedTicket))
            {
                return Results.NoContent();
            }

            var router = services.GetRequiredService<IDistributedWaitingRoomRouter>();
            await router.AbandonAsync(signedTicket, expectedEventSessionId: null, subject, ct);
            return Results.NoContent();
        }

        var store = services.GetRequiredService<IWaitingRoomStore>();
        bool found = await store.AbandonAsync(queueId, subject, ct);
        return found ? Results.NoContent() : Problem(404, "QUEUE_ENTRY_NOT_FOUND");
    }

    public static async Task<IResult> HeartbeatAsync(
        Guid holdId,
        HttpContext context,
        TixFlowDbContext db,
        IServiceProvider services,
        IOptions<WaitingRoomEngineOptions> engineOptions,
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

        if (!engineOptions.Value.IsDistributed)
        {
            var store = services.GetRequiredService<IWaitingRoomStore>();
            if (!await store.ActivateAsync(hold.AdmissionQueueId.Value, hold.EventSessionId,
                    hold.Id, hold.ExpiresAtUtc, ct))
                await store.RestoreAsync(hold.AdmissionQueueId.Value, hold.EventSessionId,
                    hold.Id, hold.ExpiresAtUtc, ct);
        }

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

    private static async Task<IResult> HandleDistributedStatusAsync(
        HttpContext context,
        string subject,
        IServiceProvider services,
        WaitingRoomSaleStateCache saleState,
        TixFlowDbContext db,
        PredictiveAdmissionOptions predictiveOptions,
        PredictiveTrafficStore trafficStore,
        CancellationToken ct)
    {
        string? signedTicket = context.Request.Headers[TicketHeaderName].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(signedTicket))
        {
            signedTicket = context.Request.Query["ticket"].FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(signedTicket))
        {
            return Problem(400, "TICKET_REQUIRED");
        }

        var router = services.GetRequiredService<IDistributedWaitingRoomRouter>();
        var (result, tokenError) = await router.CheckInAsync(
            signedTicket,
            expectedEventSessionId: null,
            subject,
            autoExchangeForPass: true,
            ct);

        if (tokenError == TokenVerificationError.Expired)
        {
            return Problem(404, "QUEUE_ENTRY_NOT_FOUND");
        }

        if (tokenError != TokenVerificationError.None || result is null)
        {
            return Problem(401, "TICKET_INVALID");
        }

        if (predictiveOptions.ShadowEnabled)
        {
            try { await trafficStore.RecordStatusAsync(result.EventSessionId, ct); }
            catch (Exception ex) when (ex is RedisException or TimeoutException) { /* Best-effort telemetry; DVWR stays No-SPOF. */ }
        }

        WaitingRoomSaleSnapshot saleSnapshot = await saleState.GetSnapshotAsync(result.EventSessionId, db, ct);
        if (saleSnapshot.IsClosed != false)
        {
            await router.AbandonAsync(result.SignedTicket, result.EventSessionId, subject, ct);
            return Results.Ok(new
            {
                data = new
                {
                    result.QueueId,
                    result.EventSessionId,
                    status = "Rejected",
                    positionEstimate = (int?)null,
                    result.ExpiresAtUnixMs,
                    grantId = (Guid?)null,
                    pollAfterMs = 3000,
                    admissionToken = (string?)null,
                    estimatedWaitSeconds = (int?)null,
                    ticket = result.SignedTicket,
                    nodeId = result.NodeId,
                    requeuedOnFailover = result.RequeuedOnFailover,
                    trafficRegime = result.TrafficRegime.ToString(),
                    engine = nameof(WaitingRoomEngineMode.DistributedQpid)
                }
            });
        }

        int? estimatedWaitSeconds = result.Status == "Waiting" && saleSnapshot.PolicyState == WaitingRoomPolicyState.Active
            ? result.EstimatedWaitSeconds ?? WaitingRoomEstimates.EstimateWaitSeconds(result.PositionEstimate, saleSnapshot.MaxGrantsPerSecond)
            : null;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var pollAfterMs = Math.Clamp((int)(result.NextRefreshTimeMs - nowMs), 500, 8000);

        return Results.Ok(new
        {
            data = new
            {
                result.QueueId,
                result.EventSessionId,
                result.Status,
                result.PositionEstimate,
                result.ExpiresAtUnixMs,
                grantId = result.AdmissionPass is not null ? result.QueueId : (Guid?)null,
                pollAfterMs,
                admissionToken = result.AdmissionPass,
                estimatedWaitSeconds,
                ticket = result.SignedTicket,
                nodeId = result.NodeId,
                requeuedOnFailover = result.RequeuedOnFailover,
                trafficRegime = result.TrafficRegime.ToString(),
                engine = nameof(WaitingRoomEngineMode.DistributedQpid)
            }
        });
    }
}
