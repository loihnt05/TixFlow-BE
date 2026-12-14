using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TixFlow.Application.WaitingRoom;
using TixFlow.Domain.Events;
using TixFlow.Domain.WaitingRoom;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.WaitingRoom.WaitingRoomHttpHelpers;

namespace TixFlow.Api.Modules.WaitingRoom;

internal static class WaitingRoomJoinHandler
{
    public static async Task<IResult> JoinAsync(
        JoinRequest request,
        HttpContext context,
        TixFlowDbContext db,
        IServiceProvider services,
        IWaitingRoomAbuseStore abuse,
        IAdmissionBudgetStore budgets,
        ITurnstileVerifier verifier,
        IOptions<WaitingRoomAbuseOptions> abuseOptions,
        IOptions<TurnstileOptions> turnstile,
        IOptions<PredictiveAdmissionOptions> predictiveOptions,
        PredictiveTrafficStore trafficStore,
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
        timer?.Restart();
        IResult? abuseError = await CheckJoinAbuseAsync(
            request.EventSessionId, subject, ip, context, abuse, budgets, verifier,
            abuseOptions.Value, turnstile.Value, ct);
        if (abuseError is not null) return abuseError;
        double abuseMs = timer?.Elapsed.TotalMilliseconds ?? 0;

        IWaitingRoomStore store = services.GetRequiredService<IWaitingRoomStore>();
        timer?.Restart();
        QueueEntrySnapshot entry = await store.JoinAsync(request.EventSessionId, subject, ct);
        if (predictiveOptions.Value.ShadowEnabled)
            await trafficStore.RecordJoinAsync(request.EventSessionId, ct);
        if (measure)
            context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("TixFlow.WaitingRoom.Diagnostics")
                .LogInformation(
                    "WaitingRoomTiming join SessionDbMs {SessionDbMs} PolicyDbMs {PolicyDbMs} AbuseMs {AbuseMs} RedisMs {RedisMs}",
                    sessionDbMs, policyDbMs, abuseMs, timer!.Elapsed.TotalMilliseconds);

        int effectiveRate = policy.State == WaitingRoomPolicyState.Active
            ? (policy.AdaptiveEnabled
                ? (await budgets.CurrentAsync(request.EventSessionId, ct))?.EffectiveRate ?? policy.MaxGrantsPerSecond
                : policy.MaxGrantsPerSecond)
            : 0;
        int? estimatedWaitSeconds = entry.Status == "Waiting"
            ? WaitingRoomEstimates.EstimateWaitSeconds(entry.PositionEstimate, effectiveRate)
            : null;

        return Results.Ok(new
        {
            data = new
            {
                mode = "Waiting",
                entry.QueueId,
                entry.Status,
                entry.PositionEstimate,
                pollAfterMs = PollAfterMs(entry.QueueId),
                estimatedWaitSeconds
            }
        });
    }

    private static async Task<IResult?> CheckJoinAbuseAsync(
        Guid eventSessionId,
        string subject,
        string ip,
        HttpContext context,
        IWaitingRoomAbuseStore abuse,
        IAdmissionBudgetStore budgets,
        ITurnstileVerifier verifier,
        WaitingRoomAbuseOptions limits,
        TurnstileOptions turnstile,
        CancellationToken ct)
    {
        if (!limits.Enabled) return null;

        WaitingRoomJoinAccess access = await abuse.CheckJoinAsync(
            eventSessionId, subject, ip,
            new(limits.SubjectJoinsPerMinute, limits.IpJoinsPerMinute,
                limits.DistinctSubjectsBeforeChallenge, limits.StatusReadsPerMinute),
            turnstile.Enabled, ct);
        if (access == WaitingRoomJoinAccess.RateLimited)
        {
            context.Response.Headers.RetryAfter = "60";
            await budgets.RecordOutcomeAsync(eventSessionId, 429, -1, ct);
            return Problem(429, "WAITING_ROOM_RATE_LIMITED", true);
        }

        if (access == WaitingRoomJoinAccess.ChallengeRequired)
        {
            string? token = context.Request.Headers["X-Turnstile-Token"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(token)) return ChallengeProblem(turnstile.SiteKey);
            bool valid;
            try { valid = await verifier.VerifyAsync(token, ip, ct); }
            catch (Exception exception) when (exception is HttpRequestException or TimeoutException or TaskCanceledException)
            { return Problem(503, "CHALLENGE_UNAVAILABLE", true); }
            if (!valid) return ChallengeProblem(turnstile.SiteKey);
            await abuse.MarkChallengePassedAsync(eventSessionId, subject, ip, ct);
        }

        return null;
    }
}
