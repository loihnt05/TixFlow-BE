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

    /// <summary>
    /// Creates an immediate fast-path pass when low-traffic user slots are available and the
    /// waiting queue is empty (Koopmans 2024, Sec. 9.2 / DVWR-P7B).
    /// </summary>
    public static WaitingRoomPass CreateFastPath(
        TicketIdentifier identifier,
        EventSessionKey eventSessionId,
        string subject,
        NodeId issuingNodeId,
        long issuedAtUnixMs,
        long expiryTimeMs)
    {
        if (identifier.IsEmpty)
        {
            throw new ArgumentException("Fast-path pass identifier cannot be empty.", nameof(identifier));
        }

        if (eventSessionId.IsEmpty)
        {
            throw new ArgumentException("Fast-path pass event session cannot be empty.", nameof(eventSessionId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        if (issuedAtUnixMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(issuedAtUnixMs), issuedAtUnixMs, "Issued timestamp cannot be negative.");
        }

        if (expiryTimeMs < issuedAtUnixMs)
        {
            throw new ArgumentOutOfRangeException(nameof(expiryTimeMs), expiryTimeMs, "Pass expiry cannot precede issuance.");
        }

        return new WaitingRoomPass(
            identifier,
            eventSessionId,
            subject,
            issuingNodeId,
            QueueJoinTimeMs: issuedAtUnixMs,
            PassCreationTimeMs: issuedAtUnixMs,
            ExpiryTimeMs: expiryTimeMs,
            EvictionTimeMs: issuedAtUnixMs);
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
