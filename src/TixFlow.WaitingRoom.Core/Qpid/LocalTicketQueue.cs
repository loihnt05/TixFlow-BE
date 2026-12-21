using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Queue;
using TixFlow.WaitingRoom.Core.Tokens;

namespace TixFlow.WaitingRoom.Core.Qpid;

/// <summary>
/// Per-node local priority queue implementing QPID item locality (Koopmans 2024, Sec. 3.3):
/// tickets remain on the node where they joined and are ordered strictly by <see cref="QueueWeight"/>.
/// Supports O(log n) insert/deleteMin/remove and O(1) lookup by <see cref="TicketIdentifier"/>.
/// </summary>
public sealed class LocalTicketQueue
{
    private readonly SortedSet<Entry> _ordered = new();
    private readonly Dictionary<TicketIdentifier, Entry> _byTicketId = new();

    public int Count => _byTicketId.Count;

    public bool IsEmpty => _byTicketId.Count == 0;

    public bool Contains(TicketIdentifier ticketId) => _byTicketId.ContainsKey(ticketId);

    public QueueWeight? PeekMinWeight() => _ordered.Count == 0 ? null : _ordered.Min!.Weight;

    public bool TryPeekMin(out WaitingRoomTicket? ticket)
    {
        if (_ordered.Count == 0)
        {
            ticket = null;
            return false;
        }

        ticket = _ordered.Min!.Ticket;
        return true;
    }

    public bool TryGet(TicketIdentifier ticketId, out WaitingRoomTicket? ticket)
    {
        if (_byTicketId.TryGetValue(ticketId, out var entry))
        {
            ticket = entry.Ticket;
            return true;
        }

        ticket = null;
        return false;
    }

    /// <summary>
    /// Inserts a ticket into the local queue. Returns <c>true</c> if inserted, or <c>false</c>
    /// if the ticket identifier is already present on this node.
    /// </summary>
    public bool TryInsert(WaitingRoomTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);

        if (_byTicketId.ContainsKey(ticket.Identifier))
        {
            return false;
        }

        var entry = new Entry(ticket.ToWeight(), ticket);
        if (!_ordered.Add(entry))
        {
            return false;
        }

        _byTicketId[ticket.Identifier] = entry;
        return true;
    }

    /// <summary>
    /// Updates metadata (e.g., refreshed expiry / next refresh time) for an existing queued ticket
    /// without altering its <see cref="QueueWeight"/>.
    /// </summary>
    public bool TryRefreshTicket(WaitingRoomTicket updatedTicket)
    {
        ArgumentNullException.ThrowIfNull(updatedTicket);

        if (!_byTicketId.TryGetValue(updatedTicket.Identifier, out var existing))
        {
            return false;
        }

        if (existing.Weight != updatedTicket.ToWeight())
        {
            throw new InvalidOperationException(
                "Refreshing a local ticket cannot change its QPID QueueWeight.");
        }

        existing.Ticket = updatedTicket;
        return true;
    }

    /// <summary>
    /// Removes and returns the ticket with the smallest (highest-priority) <see cref="QueueWeight"/>.
    /// </summary>
    public bool TryDequeueMin(out WaitingRoomTicket? ticket)
    {
        if (_ordered.Count == 0)
        {
            ticket = null;
            return false;
        }

        var min = _ordered.Min!;
        _ordered.Remove(min);
        _byTicketId.Remove(min.Ticket.Identifier);
        ticket = min.Ticket;
        return true;
    }

    /// <summary>
    /// Removes a specific ticket by identifier (used for user abandonment or expiry cleanup).
    /// </summary>
    public bool TryRemove(TicketIdentifier ticketId, out WaitingRoomTicket? removedTicket)
    {
        if (!_byTicketId.TryGetValue(ticketId, out var entry))
        {
            removedTicket = null;
            return false;
        }

        _byTicketId.Remove(ticketId);
        _ordered.Remove(entry);
        removedTicket = entry.Ticket;
        return true;
    }

    /// <summary>
    /// Removes all waiting tickets whose <see cref="WaitingRoomTicket.ExpiryTimeMs"/> has elapsed.
    /// Returns the number of expired tickets removed.
    /// </summary>
    public int RemoveExpired(long nowUnixMs)
    {
        if (_byTicketId.Count == 0)
        {
            return 0;
        }

        List<Entry>? expired = null;
        foreach (var entry in _byTicketId.Values)
        {
            if (entry.Ticket.IsExpired(nowUnixMs))
            {
                expired ??= [];
                expired.Add(entry);
            }
        }

        if (expired is null)
        {
            return 0;
        }

        foreach (var entry in expired)
        {
            _byTicketId.Remove(entry.Ticket.Identifier);
            _ordered.Remove(entry);
        }

        return expired.Count;
    }

    /// <summary>
    /// Returns the 1-based position of a ticket within this node's local queue,
    /// or <c>null</c> if the ticket is not currently queued here.
    /// </summary>
    public int? GetLocalPosition(TicketIdentifier ticketId)
    {
        if (!_byTicketId.TryGetValue(ticketId, out var target))
        {
            return null;
        }

        var position = 1;
        foreach (var entry in _ordered)
        {
            if (entry.Ticket.Identifier == target.Ticket.Identifier)
            {
                return position;
            }

            position++;
        }

        return null;
    }

    /// <summary>
    /// Captures all waiting tickets' join timestamps in ascending order for TAG histogram
    /// construction (DVWR-P7 / Koopmans Sec. 9.1). Since <see cref="_ordered"/> is sorted
    /// by <see cref="QueueWeight"/> whose primary key is <c>JoinTimeMs</c>, traversal is already sorted.
    /// </summary>
    public long[] SnapshotSortedJoinTimesMs()
    {
        if (_ordered.Count == 0)
        {
            return Array.Empty<long>();
        }

        var result = new long[_ordered.Count];
        var index = 0;
        foreach (var entry in _ordered)
        {
            result[index++] = entry.Weight.JoinTimeMs;
        }

        return result;
    }

    private sealed class Entry : IComparable<Entry>
    {
        public Entry(QueueWeight weight, WaitingRoomTicket ticket)
        {
            Weight = weight;
            Ticket = ticket;
        }

        public QueueWeight Weight { get; }

        public WaitingRoomTicket Ticket { get; set; }

        public int CompareTo(Entry? other)
        {
            if (other is null)
            {
                return 1;
            }

            return Weight.CompareTo(other.Weight);
        }
    }
}
