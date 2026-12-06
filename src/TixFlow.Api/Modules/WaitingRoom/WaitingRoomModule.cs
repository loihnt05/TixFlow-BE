using System.Buffers.Binary;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using TixFlow.Application.WaitingRoom;
using TixFlow.Api.Authentication;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Events;
using TixFlow.Domain.WaitingRoom;
using TixFlow.Infrastructure.Persistence;

namespace TixFlow.Api.Modules.WaitingRoom;

public static class WaitingRoomModule
{
    public static IEndpointRouteBuilder MapWaitingRoomModule(this IEndpointRouteBuilder endpoints)
    {
        RouteGroupBuilder group = endpoints.MapGroup("/waiting-room")
            .WithTags("Waiting Room")
            .RequireAuthorization("Customer");
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (Exception exception) when (exception is RedisException or TimeoutException)
            {
                context.HttpContext.Response.Headers.RetryAfter = "3";
                return Problem(503, "WAITING_ROOM_UNAVAILABLE", true);
            }
        });
        group.MapPost("/join", JoinAsync)
            .WithSummary("Join or resume the queue for an event session")
            .Produces<WaitingRoomResponse<WaitingRoomJoinData>>(200)
            .Produces<WaitingRoomProblem>(400, "application/problem+json")
            .Produces<WaitingRoomProblem>(404, "application/problem+json")
            .Produces<WaitingRoomProblem>(409, "application/problem+json")
            .Produces<WaitingRoomProblem>(403, "application/problem+json")
            .Produces<WaitingRoomProblem>(429, "application/problem+json")
            .Produces<WaitingRoomProblem>(503, "application/problem+json");
        group.MapGet("/status", StatusAsync)
            .WithSummary("Read the current queue state and admission token")
            .Produces<WaitingRoomResponse<WaitingRoomStatusData>>(200)
            .Produces<WaitingRoomProblem>(400, "application/problem+json")
            .Produces<WaitingRoomProblem>(404, "application/problem+json")
            .Produces<WaitingRoomProblem>(429, "application/problem+json")
            .Produces<WaitingRoomProblem>(503, "application/problem+json");
        group.MapDelete("/{queueId:guid}", AbandonAsync)
            .WithSummary("Leave the queue")
            .Produces(204)
            .Produces<WaitingRoomProblem>(400, "application/problem+json")
            .Produces<WaitingRoomProblem>(404, "application/problem+json")
            .Produces<WaitingRoomProblem>(503, "application/problem+json");
        group.MapPost("/active/{holdId:guid}/heartbeat", HeartbeatAsync)
            .WithSummary("Check an active booking slot without extending its Hold deadline")
            .Produces(200)
            .Produces<WaitingRoomProblem>(404, "application/problem+json")
            .Produces<WaitingRoomProblem>(409, "application/problem+json")
            .Produces<WaitingRoomProblem>(503, "application/problem+json");
        return endpoints;
    }

    private static async Task<IResult> JoinAsync(JoinRequest request, HttpContext context,
        TixFlowDbContext db, IServiceProvider services, IWaitingRoomAbuseStore abuse,
        IAdmissionBudgetStore budgets, ITurnstileVerifier verifier,
        IOptions<WaitingRoomAbuseOptions> abuseOptions, IOptions<TurnstileOptions> turnstile,
        IOptions<PredictiveAdmissionOptions> predictiveOptions, PredictiveTrafficStore trafficStore,
        CancellationToken ct)
    {
        if (request.EventSessionId == Guid.Empty)
            return Problem(400, "EVENT_SESSION_REQUIRED");
        bool measure = context.RequestServices.GetRequiredService<IConfiguration>()
            .GetValue<bool>("WaitingRoom:DiagnosticsEnabled");
        Stopwatch? timer = measure ? Stopwatch.StartNew() : null;
        var session = await db.EventSessions.AsNoTracking()
            .Where(item => item.Id == request.EventSessionId)
            .Select(item => new { item.Status, EventStatus = item.Event.Status })
            .SingleOrDefaultAsync(ct);
        double sessionDbMs = timer?.Elapsed.TotalMilliseconds ?? 0;
        if (session is null) return Problem(404, "SESSION_NOT_FOUND");
        if (session.EventStatus != EventStatus.Published
            || session.Status is SessionStatus.SoldOut or SessionStatus.Cancelled or SessionStatus.Completed)
            return Problem(409, "SALES_WINDOW_CLOSED");

        timer?.Restart();
        WaitingRoomPolicy? policy = await db.WaitingRoomPolicies.AsNoTracking()
            .SingleOrDefaultAsync(item => item.EventSessionId == request.EventSessionId, ct);
        double policyDbMs = timer?.Elapsed.TotalMilliseconds ?? 0;
        if (policy is null || policy.State == WaitingRoomPolicyState.Disabled)
            return Results.Ok(new { data = new { mode = "Direct" } });
        if (policy.State == WaitingRoomPolicyState.Closed)
            return Problem(409, "WAITING_ROOM_CLOSED");

        string subject = context.User.FindFirst("sub")!.Value;
        string ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        WaitingRoomAbuseOptions limits = abuseOptions.Value;
        timer?.Restart();
        if (limits.Enabled)
        {
            WaitingRoomJoinAccess access = await abuse.CheckJoinAsync(request.EventSessionId, subject, ip,
                new(limits.SubjectJoinsPerMinute, limits.IpJoinsPerMinute,
                    limits.DistinctSubjectsBeforeChallenge, limits.StatusReadsPerMinute),
                turnstile.Value.Enabled, ct);
            if (access == WaitingRoomJoinAccess.RateLimited)
            {
                context.Response.Headers.RetryAfter = "60";
                await budgets.RecordOutcomeAsync(request.EventSessionId, 429, -1, ct);
                return Problem(429, "WAITING_ROOM_RATE_LIMITED", true);
            }
            if (access == WaitingRoomJoinAccess.ChallengeRequired)
            {
                string? token = context.Request.Headers["X-Turnstile-Token"].FirstOrDefault();
                if (string.IsNullOrWhiteSpace(token)) return ChallengeProblem(turnstile.Value.SiteKey);
                bool valid;
                try { valid = await verifier.VerifyAsync(token, ip, ct); }
                catch (Exception exception) when (exception is HttpRequestException or TimeoutException
                    or TaskCanceledException)
                { return Problem(503, "CHALLENGE_UNAVAILABLE", true); }
                if (!valid) return ChallengeProblem(turnstile.Value.SiteKey);
                await abuse.MarkChallengePassedAsync(request.EventSessionId, subject, ip, ct);
            }
        }
        double abuseMs = timer?.Elapsed.TotalMilliseconds ?? 0;
        IWaitingRoomStore store = services.GetRequiredService<IWaitingRoomStore>();
        timer?.Restart();
        QueueEntrySnapshot entry = await store.JoinAsync(request.EventSessionId, subject, ct);
        if (predictiveOptions.Value.ShadowEnabled)
            await trafficStore.RecordJoinAsync(request.EventSessionId, ct);
        if (measure)
            context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("TixFlow.WaitingRoom.Diagnostics")
                .LogInformation("WaitingRoomTiming join SessionDbMs {SessionDbMs} PolicyDbMs {PolicyDbMs} AbuseMs {AbuseMs} RedisMs {RedisMs}",
                    sessionDbMs, policyDbMs, abuseMs, timer!.Elapsed.TotalMilliseconds);
        return Results.Ok(new { data = new { mode = "Waiting", entry.QueueId, entry.Status,
            entry.PositionEstimate, pollAfterMs = PollAfterMs(entry.QueueId) } });
    }

    private static async Task<IResult> StatusAsync(Guid queueId, HttpContext context,
        IWaitingRoomStore store, AdmissionTokens tokens, WaitingRoomSaleStateCache saleState,
        TixFlowDbContext db, IWaitingRoomAbuseStore abuse,
        IOptions<WaitingRoomAbuseOptions> abuseOptions,
        IOptions<PredictiveAdmissionOptions> predictiveOptions, PredictiveTrafficStore trafficStore,
        CancellationToken ct)
    {
        if (queueId == Guid.Empty) return Problem(400, "QUEUE_ID_REQUIRED");
        if (abuseOptions.Value.Enabled && !await abuse.CheckStatusAsync(
                context.User.FindFirst("sub")!.Value, abuseOptions.Value.StatusReadsPerMinute, ct))
        {
            context.Response.Headers.RetryAfter = "60";
            return Problem(429, "WAITING_ROOM_RATE_LIMITED", true);
        }
        bool measure = context.RequestServices.GetRequiredService<IConfiguration>()
            .GetValue<bool>("WaitingRoom:DiagnosticsEnabled");
        Stopwatch? timer = measure ? Stopwatch.StartNew() : null;
        QueueEntrySnapshot? entry = await store.GetAsync(queueId, context.User.FindFirst("sub")!.Value, ct);
        double redisMs = timer?.Elapsed.TotalMilliseconds ?? 0;
        if (entry is null) return Problem(404, "QUEUE_ENTRY_NOT_FOUND");
        if (predictiveOptions.Value.ShadowEnabled)
            await trafficStore.RecordStatusAsync(entry.EventSessionId, ct);
        timer?.Restart();
        if (entry.Status is "Waiting" or "Admitted")
        {
            bool? saleClosed = await saleState.IsClosedAsync(entry.EventSessionId, db, ct);
            if (saleClosed != false)
            {
                await store.RejectAsync(queueId, context.User.FindFirst("sub")!.Value, ct);
                entry = await store.GetAsync(queueId, context.User.FindFirst("sub")!.Value, ct);
            }
        }
        double saleDbMs = timer?.Elapsed.TotalMilliseconds ?? 0;
        if (entry is null) return Problem(404, "QUEUE_ENTRY_NOT_FOUND");
        string? admissionToken = entry.Status == "Admitted"
            ? tokens.Issue(entry, context.User.FindFirst("sub")!.Value) : null;
        if (measure)
            context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("TixFlow.WaitingRoom.Diagnostics")
                .LogInformation("WaitingRoomTiming status RedisMs {RedisMs} SaleDbMs {SaleDbMs}",
                    redisMs, saleDbMs);
        return Results.Ok(new { data = new { entry.QueueId, entry.EventSessionId, entry.Status,
            entry.PositionEstimate, entry.ExpiresAtUnixMs, entry.GrantId, pollAfterMs = PollAfterMs(entry.QueueId),
            admissionToken } });
    }

    private static async Task<IResult> AbandonAsync(Guid queueId, HttpContext context,
        IWaitingRoomStore store, CancellationToken ct)
    {
        if (queueId == Guid.Empty) return Problem(400, "QUEUE_ID_REQUIRED");
        bool found = await store.AbandonAsync(queueId, context.User.FindFirst("sub")!.Value, ct);
        return found ? Results.NoContent() : Problem(404, "QUEUE_ENTRY_NOT_FOUND");
    }

    private static async Task<IResult> HeartbeatAsync(Guid holdId, HttpContext context,
        TixFlowDbContext db, IWaitingRoomStore store, CancellationToken ct)
    {
        if (context.Items[LocalUserMiddleware.UserKey] is not TixFlow.Domain.Identity.User user)
            throw new InvalidOperationException("The authorized local user is unavailable.");
        var hold = await db.Holds.AsNoTracking()
            .Where(item => item.Id == holdId && item.UserId == user.Id)
            .Select(item => new { item.Id, item.EventSessionId, item.AdmissionQueueId,
                item.Status, item.ExpiresAtUtc })
            .SingleOrDefaultAsync(ct);
        if (hold is null || hold.AdmissionQueueId is null) return Problem(404, "ACTIVE_SLOT_NOT_FOUND");
        if (hold.Status != HoldStatus.Active || hold.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            return Problem(409, "ACTIVE_SLOT_EXPIRED");
        if (!await store.ActivateAsync(hold.AdmissionQueueId.Value, hold.EventSessionId,
                hold.Id, hold.ExpiresAtUtc, ct))
            await store.RestoreAsync(hold.AdmissionQueueId.Value, hold.EventSessionId,
                hold.Id, hold.ExpiresAtUtc, ct);
        return Results.Ok(new { data = new { holdId = hold.Id, queueId = hold.AdmissionQueueId,
            status = "Active", expiresAtUtc = hold.ExpiresAtUtc } });
    }

    private static IResult Problem(int status, string code, bool retryable = false) =>
        Results.Problem(statusCode: status, title: code, detail: code,
            extensions: new Dictionary<string, object?> { ["code"] = code, ["retryable"] = retryable });

    private static IResult ChallengeProblem(string siteKey) =>
        Results.Problem(statusCode: 403, title: "WAITING_ROOM_CHALLENGE_REQUIRED",
            detail: "Complete the verification challenge to join the queue.",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "WAITING_ROOM_CHALLENGE_REQUIRED", ["retryable"] = false,
                ["siteKey"] = siteKey
            });

    // The same client keeps a stable interval while the flash crowd's first polls
    // are distributed across two seconds instead of landing at one deadline.
    private static int PollAfterMs(Guid queueId)
    {
        Span<byte> bytes = stackalloc byte[16];
        queueId.TryWriteBytes(bytes);
        return 3000 + (int)(BinaryPrimitives.ReadUInt32LittleEndian(bytes) % 2001);
    }

    private sealed record JoinRequest(Guid EventSessionId);
}

public sealed record WaitingRoomResponse<T>(T Data);
public sealed record WaitingRoomJoinData(string Mode, Guid? QueueId, string? Status,
    long? PositionEstimate, int? PollAfterMs);
public sealed record WaitingRoomStatusData(Guid QueueId, Guid EventSessionId, string Status,
    long? PositionEstimate, long ExpiresAtUnixMs, Guid? GrantId, int PollAfterMs,
    string? AdmissionToken);
public sealed record WaitingRoomProblem(string? Type, string? Title, int? Status,
    string? Detail, string? Code, bool? Retryable, string? TraceId);
