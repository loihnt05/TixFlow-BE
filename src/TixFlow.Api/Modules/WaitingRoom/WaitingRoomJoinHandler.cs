using System.Diagnostics;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using TixFlow.Application.WaitingRoom;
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
        WaitingRoomSaleStateCache saleState,
        IServiceProvider services,
        IWaitingRoomAbuseStore abuse,
        IAdmissionBudgetStore budgets,
        ITurnstileVerifier verifier,
        IOptions<WaitingRoomAbuseOptions> abuseOptions,
        IOptions<TurnstileOptions> turnstile,
        IOptions<PredictiveAdmissionOptions> predictiveOptions,
        IOptions<WaitingRoomEngineOptions> engineOptions,
        PredictiveTrafficStore trafficStore,
        CancellationToken ct)
    {
        if (request.EventSessionId == Guid.Empty)
            return Problem(400, "EVENT_SESSION_REQUIRED");

        bool measure = context.RequestServices.GetRequiredService<IConfiguration>()
            .GetValue<bool>("WaitingRoom:DiagnosticsEnabled");
        Stopwatch? timer = measure ? Stopwatch.StartNew() : null;

        // Collapse simultaneous joins for the same hot session into one DB query per 100 ms per replica;
        // Booking still verifies live session/policy state inside the Hold transaction.
        WaitingRoomSaleSnapshot sale = await saleState.GetSnapshotAsync(request.EventSessionId, db, ct);
        double salePolicyDbMs = timer?.Elapsed.TotalMilliseconds ?? 0;
        if (!sale.SessionExists) return Problem(404, "SESSION_NOT_FOUND");
        if (sale.SessionClosed) return Problem(409, "SALES_WINDOW_CLOSED");
        if (sale.PolicyState is null or WaitingRoomPolicyState.Disabled)
            return Results.Ok(new { data = new { mode = "Direct" } });
        if (sale.PolicyState == WaitingRoomPolicyState.Closed)
            return Problem(409, "WAITING_ROOM_CLOSED");

        string subject = context.User.FindFirst("sub")!.Value;
        string ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        timer?.Restart();
        IResult? abuseError = await CheckJoinAbuseAsync(
            request.EventSessionId, subject, ip, context, abuse, budgets, verifier,
            abuseOptions.Value, turnstile.Value, ct);
        if (abuseError is not null) return abuseError;
        double abuseMs = timer?.Elapsed.TotalMilliseconds ?? 0;

        if (engineOptions.Value.IsDistributed)
        {
            var router = services.GetRequiredService<IDistributedWaitingRoomRouter>();
            var joined = await router.JoinAsync(
                request.EventSessionId,
                subject,
                sale.MaxConcurrentAdmissions,
                ct);

            if (predictiveOptions.Value.ShadowEnabled)
            {
                try { await trafficStore.RecordJoinAsync(request.EventSessionId, ct); }
                catch (Exception ex) when (ex is RedisException or TimeoutException) { /* Best-effort telemetry; DVWR stays No-SPOF. */ }
            }

            int? distributedEta = joined.FastPathGranted
                ? 0
                : joined.Status == "Waiting" && sale.PolicyState == WaitingRoomPolicyState.Active
                    ? joined.EstimatedWaitSeconds ?? WaitingRoomEstimates.EstimateWaitSeconds(joined.PositionEstimate, sale.MaxGrantsPerSecond)
                    : null;

            return Results.Ok(new
            {
                data = new
                {
                    mode = joined.FastPathGranted ? "Direct" : "Waiting",
                    queueId = joined.QueueId,
                    status = joined.Status,
                    positionEstimate = joined.PositionEstimate,
                    pollAfterMs = Math.Clamp((int)(joined.NextRefreshTimeMs - joined.JoinTimeMs), 500, 8000),
                    estimatedWaitSeconds = distributedEta,
                    expiresAtUnixMs = joined.ExpiresAtUnixMs,
                    ticket = joined.SignedTicket,
                    admissionToken = joined.SignedPass,
                    fastPathGranted = joined.FastPathGranted,
                    trafficRegime = joined.TrafficRegime.ToString(),
                    nodeId = joined.NodeId,
                    engine = nameof(WaitingRoomEngineMode.DistributedQpid)
                }
            });
        }

        IWaitingRoomStore store = services.GetRequiredService<IWaitingRoomStore>();
        timer?.Restart();
        QueueEntrySnapshot entry = await store.JoinAsync(request.EventSessionId, subject, ct);
        if (predictiveOptions.Value.ShadowEnabled)
            await trafficStore.RecordJoinAsync(request.EventSessionId, ct);
        if (measure)
            context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("TixFlow.WaitingRoom.Diagnostics")
                .LogInformation(
                    "WaitingRoomTiming join SalePolicyMs {SalePolicyMs} AbuseMs {AbuseMs} RedisMs {RedisMs}",
                    salePolicyDbMs, abuseMs, timer!.Elapsed.TotalMilliseconds);

        int effectiveRate = sale.PolicyState == WaitingRoomPolicyState.Active
            ? (sale.AdaptiveEnabled
                ? (await budgets.CurrentAsync(request.EventSessionId, ct))?.EffectiveRate ?? sale.MaxGrantsPerSecond
                : sale.MaxGrantsPerSecond)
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
