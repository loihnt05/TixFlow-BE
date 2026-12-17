using TixFlow.WaitingRoom.Core.Primitives;

namespace TixFlow.WaitingRoom.Core.Tokens;

/// <summary>
/// Cryptographically signed access pass issued on Leave once a ticket has been evicted
/// from the QPID queue (Koopmans 2024, Appendix A.1.2), bridging into TixFlow's Hold Gate.
/// </summary>
public sealed record WaitingRoomPass(
    TicketIdentifier Identifier,
    EventSessionKey EventSessionId,
    string Subject,
    NodeId NodeId,
    long QueueJoinTimeMs,
    long PassCreationTimeMs,
    long ExpiryTimeMs,
    long EvictionTimeMs)
{
    public bool IsExpired(long nowUnixMs) => nowUnixMs >= ExpiryTimeMs;

    public static WaitingRoomPass CreateFromEvictedTicket(
        WaitingRoomTicket ticket,
        NodeId issuingNodeId,
        long passCreationTimeMs,
        long expiryTimeMs)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (!ticket.EvictionTimeMs.HasValue)
        {
            throw new InvalidOperationException("Cannot issue a pass from a ticket that has not been evicted.");
        }

        if (passCreationTimeMs < ticket.EvictionTimeMs.Value)
        {
            throw new ArgumentOutOfRangeException(
                nameof(passCreationTimeMs),
                passCreationTimeMs,
                "Pass creation time cannot precede ticket eviction time.");
        }

        if (expiryTimeMs < passCreationTimeMs)
        {
            throw new ArgumentOutOfRangeException(
                nameof(expiryTimeMs),
                expiryTimeMs,
                "Pass expiry time cannot precede pass creation time.");
        }

        return new WaitingRoomPass(
            ticket.Identifier,
            ticket.EventSessionId,
            ticket.Subject,
            issuingNodeId,
            ticket.JoinTimeMs,
            passCreationTimeMs,
            expiryTimeMs,
            ticket.EvictionTimeMs.Value);
    }

    public WaitingRoomPass WithRefresh(long newExpiryTimeMs, NodeId nodeId)
    {
        if (newExpiryTimeMs < PassCreationTimeMs)
        {
            throw new ArgumentOutOfRangeException(
                nameof(newExpiryTimeMs),
                newExpiryTimeMs,
                "Refreshed pass expiry time cannot precede pass creation time.");
        }

        return this with
        {
            ExpiryTimeMs = newExpiryTimeMs,
            NodeId = nodeId,
        };
    }

    public bool HasValidStructure()
    {
        if (Identifier.IsEmpty || EventSessionId.IsEmpty || string.IsNullOrWhiteSpace(Subject))
        {
            return false;
        }

        if (QueueJoinTimeMs < 0
            || EvictionTimeMs < QueueJoinTimeMs
            || PassCreationTimeMs < EvictionTimeMs
            || ExpiryTimeMs < PassCreationTimeMs)
        {
            return false;
        }

        return true;
    }
}
