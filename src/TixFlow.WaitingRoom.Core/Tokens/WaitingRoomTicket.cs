using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Queue;

namespace TixFlow.WaitingRoom.Core.Tokens;

/// <summary>
/// Waiting room ticket carried by a queued user between Join, CheckIn, and Leave
/// (Koopmans 2024, Appendix A.1.1), scoped to a TixFlow event session and authenticated subject.
/// </summary>
public sealed record WaitingRoomTicket(
    TicketIdentifier Identifier,
    EventSessionKey EventSessionId,
    string Subject,
    long JoinTimeMs,
    long NextRefreshTimeMs,
    long ExpiryTimeMs,
    NodeId NodeId,
    int? PreviousPositionEstimate,
    long? EvictionTimeMs)
{
    public bool IsEvicted => EvictionTimeMs.HasValue;

    public bool IsExpired(long nowUnixMs) => nowUnixMs >= ExpiryTimeMs;

    public QueueWeight ToWeight() => new(JoinTimeMs, Identifier, NodeId);

    /// <summary>
    /// Computes the displayed position estimate while preserving monotonic non-increasing UX
    /// (Koopmans 2024, Appendix A.1.1: never show a user's position going backwards).
    /// </summary>
    public static int? ClampMonotonicPosition(int? previousEstimate, int? currentEstimate)
    {
        if (currentEstimate is null)
        {
            return previousEstimate;
        }

        var normalizedCurrent = Math.Max(1, currentEstimate.Value);
        if (previousEstimate is null)
        {
            return normalizedCurrent;
        }

        return Math.Min(Math.Max(1, previousEstimate.Value), normalizedCurrent);
    }

    public WaitingRoomTicket WithRefresh(
        long nextRefreshTimeMs,
        long expiryTimeMs,
        NodeId nodeId,
        int? currentPositionEstimate,
        long? evictionTimeMs)
    {
        var displayedPosition = evictionTimeMs.HasValue
            ? 0
            : ClampMonotonicPosition(PreviousPositionEstimate, currentPositionEstimate);

        return this with
        {
            NextRefreshTimeMs = nextRefreshTimeMs,
            ExpiryTimeMs = expiryTimeMs,
            NodeId = nodeId,
            PreviousPositionEstimate = displayedPosition,
            EvictionTimeMs = evictionTimeMs ?? EvictionTimeMs,
        };
    }

    public bool HasValidStructure()
    {
        if (Identifier.IsEmpty || EventSessionId.IsEmpty || string.IsNullOrWhiteSpace(Subject))
        {
            return false;
        }

        if (JoinTimeMs < 0 || NextRefreshTimeMs < JoinTimeMs || ExpiryTimeMs < JoinTimeMs)
        {
            return false;
        }

        if (PreviousPositionEstimate.HasValue && PreviousPositionEstimate.Value < 0)
        {
            return false;
        }

        if (EvictionTimeMs.HasValue && EvictionTimeMs.Value < JoinTimeMs)
        {
            return false;
        }

        return true;
    }
}
