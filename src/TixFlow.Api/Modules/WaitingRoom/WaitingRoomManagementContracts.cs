using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;
using TixFlow.Api.Authentication;
using TixFlow.Domain.Identity;
using TixFlow.Domain.WaitingRoom;
using TixFlow.Infrastructure.Persistence;

namespace TixFlow.Api.Modules.WaitingRoom;

internal static class WaitingRoomManagementHelpers
{
    public static async Task<bool> CanManageAsync(
        Guid sessionId,
        HttpContext context,
        TixFlowDbContext db,
        CancellationToken ct)
    {
        User actor = (User)context.Items[LocalUserMiddleware.UserKey]!;
        return await db.EventSessions.AsNoTracking().AnyAsync(item => item.Id == sessionId
            && (actor.Role == UserRole.Admin || item.Event.Organizer.OwnerUserId == actor.Id), ct);
    }

    public static async Task<long?> TryQueueDepthAsync(IConnectionMultiplexer redis, Guid sessionId)
    {
        try { return await redis.GetDatabase().SortedSetLengthAsync($"wr:queue:{sessionId:D}"); }
        catch (Exception exception) when (exception is RedisException or TimeoutException) { return null; }
    }

    public static WaitingRoomPolicyResponse ToResponse(Guid sessionId, WaitingRoomPolicy? policy, long? queueDepth) =>
        new(new WaitingRoomPolicyData(
            sessionId,
            policy?.State ?? WaitingRoomPolicyState.Disabled,
            policy?.MaxGrantsPerSecond ?? 5,
            policy?.Version ?? 0,
            queueDepth,
            policy?.MaxConcurrentAdmissions ?? 500,
            policy?.AdaptiveEnabled ?? false));

    public static IResult Problem(int status, string code) => Results.Problem(
        statusCode: status,
        title: code,
        detail: code,
        extensions: new Dictionary<string, object?> { ["code"] = code });
}

public sealed record WaitingRoomPolicyChange(
    WaitingRoomPolicyState State,
    int MaxGrantsPerSecond,
    int ExpectedVersion,
    string Reason,
    int? MaxConcurrentAdmissions = null,
    bool? AdaptiveEnabled = null);

public sealed record WaitingRoomPolicyResponse(WaitingRoomPolicyData Data);

public sealed record WaitingRoomPolicyData(
    Guid EventSessionId,
    WaitingRoomPolicyState State,
    int MaxGrantsPerSecond,
    int Version,
    long? QueueDepth,
    int MaxConcurrentAdmissions,
    bool AdaptiveEnabled);

public sealed record AdmissionDecisionData(
    DateTimeOffset DecidedAtUtc,
    int ConfiguredRate,
    int EffectiveRate,
    string Classification,
    string Reason,
    JsonElement Signals);
