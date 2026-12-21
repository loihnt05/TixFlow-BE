using System.Buffers.Binary;

namespace TixFlow.Api.Modules.WaitingRoom;

internal static class WaitingRoomHttpHelpers
{
    public static IResult Problem(int status, string code, bool retryable = false) =>
        Results.Problem(statusCode: status, title: code, detail: code,
            extensions: new Dictionary<string, object?> { ["code"] = code, ["retryable"] = retryable });

    public static IResult ChallengeProblem(string siteKey) =>
        Results.Problem(statusCode: 403, title: "WAITING_ROOM_CHALLENGE_REQUIRED",
            detail: "Complete the verification challenge to join the queue.",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "WAITING_ROOM_CHALLENGE_REQUIRED",
                ["retryable"] = false,
                ["siteKey"] = siteKey
            });

    // The same client keeps a stable interval while the flash crowd's first polls
    // are distributed across two seconds instead of landing at one deadline.
    public static int PollAfterMs(Guid queueId)
    {
        Span<byte> bytes = stackalloc byte[16];
        queueId.TryWriteBytes(bytes);
        return 3000 + (int)(BinaryPrimitives.ReadUInt32LittleEndian(bytes) % 2001);
    }
}

internal sealed record JoinRequest(Guid EventSessionId);

internal sealed record LeaveQueueRequest(Guid EventSessionId, string? Ticket = null);

public sealed record WaitingRoomResponse<T>(T Data);

public sealed record WaitingRoomJoinData(
    string Mode,
    Guid? QueueId,
    string? Status,
    long? PositionEstimate,
    int? PollAfterMs,
    int? EstimatedWaitSeconds = null,
    string? Ticket = null,
    uint? NodeId = null,
    string? Engine = null,
    string? AdmissionToken = null,
    long? ExpiresAtUnixMs = null,
    bool? FastPathGranted = null,
    string? TrafficRegime = null);

public sealed record WaitingRoomStatusData(
    Guid QueueId,
    Guid EventSessionId,
    string Status,
    long? PositionEstimate,
    long ExpiresAtUnixMs,
    Guid? GrantId,
    int PollAfterMs,
    string? AdmissionToken,
    int? EstimatedWaitSeconds = null,
    string? Ticket = null,
    uint? NodeId = null,
    bool? RequeuedOnFailover = null,
    string? Engine = null,
    string? TrafficRegime = null);

public sealed record WaitingRoomLeaveData(
    Guid TicketId,
    Guid EventSessionId,
    uint NodeId,
    string AdmissionToken,
    long ExpiresAtUnixMs);

public sealed record WaitingRoomProblem(
    string? Type,
    string? Title,
    int? Status,
    string? Detail,
    string? Code,
    bool? Retryable,
    string? TraceId);
