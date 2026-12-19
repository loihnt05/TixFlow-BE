using System.Text.Json.Serialization;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Tokens;

namespace TixFlow.WaitingRoom.Core.Protocol;

/// <summary>
/// Traffic regime detected by the AI-controlled admission regulator (DVWR-P7)
/// to dynamically switch between fast-path low-traffic bypass and proactive surge queueing.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TrafficRegime
{
    Low = 0,
    Normal = 1,
    HighSurge = 2,
}

/// <summary>
/// Verification failure categories returned when validating signed Tickets and Passes
/// without relying on exceptions on hot request paths.
/// </summary>
public enum TokenVerificationError
{
    None = 0,
    Malformed = 1,
    UnknownKeyId = 2,
    InvalidSignature = 3,
    WrongTokenType = 4,
    InvalidStructure = 5,
    Expired = 6,
    EventSessionMismatch = 7,
    SubjectMismatch = 8,
}

public readonly record struct TokenVerificationResult<T>(
    bool IsValid,
    T? Value,
    TokenVerificationError Error)
    where T : class
{
    public static TokenVerificationResult<T> Success(T value)
        => new(true, value, TokenVerificationError.None);

    public static TokenVerificationResult<T> Failure(TokenVerificationError error)
        => new(false, null, error);
}

/// <summary>
/// Join interface operation (Koopmans 2024, Sec. 2.1 &amp; 4.2.1):
/// routed to a random cluster node, returning either a signed Ticket or an immediate
/// fast-path Pass when low-traffic user slots are enabled.
/// </summary>
public sealed record JoinRequest(
    EventSessionKey EventSessionId,
    string Subject);

public sealed record JoinResponse(
    bool FastPathGranted,
    string? SignedTicket,
    WaitingRoomTicket? Ticket,
    string? SignedPass,
    WaitingRoomPass? Pass,
    int? PositionEstimate,
    int? EstimatedWaitSeconds);

/// <summary>
/// CheckIn interface operation (Koopmans 2024, Sec. 2.1 &amp; 4.2.2):
/// sticky-routed to Ticket.NodeId, or transparently re-queued at a random healthy node
/// using the signed JoinTimeMs when the original node has failed.
/// </summary>
public sealed record CheckInRequest(
    string SignedTicket,
    EventSessionKey ExpectedEventSessionId,
    string ExpectedSubject);

public sealed record CheckInResponse(
    string SignedTicket,
    WaitingRoomTicket Ticket,
    int? PositionEstimate,
    int? EstimatedWaitSeconds,
    bool CanLeave,
    bool RequeuedOnFailover);

/// <summary>
/// Leave interface operation (Koopmans 2024, Sec. 2.1 &amp; 4.2.3):
/// exchanges an evicted Ticket for a cryptographically signed Pass that grants site/Hold access.
/// </summary>
public sealed record LeaveRequest(
    string SignedTicket,
    EventSessionKey ExpectedEventSessionId,
    string ExpectedSubject);

public sealed record LeaveResponse(
    string SignedPass,
    WaitingRoomPass Pass);
