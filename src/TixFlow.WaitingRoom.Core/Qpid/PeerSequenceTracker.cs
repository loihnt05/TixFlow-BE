using TixFlow.WaitingRoom.Core.Primitives;

namespace TixFlow.WaitingRoom.Core.Qpid;

/// <summary>
/// Per-peer monotonic sequence counter table enabling QPID <c>update</c> and <c>findRoot</c>
/// messages to operate correctly over non-FIFO network channels (Koopmans 2024, Sec. 4.3.2).
/// </summary>
public sealed class PeerSequenceTracker
{
    private readonly Dictionary<NodeId, ulong> _outgoing = new();
    private readonly Dictionary<NodeId, ulong> _highestIncoming = new();

    /// <summary>
    /// Increments and returns the next strictly increasing outgoing sequence number for <paramref name="peer"/>.
    /// </summary>
    public ulong NextOutgoing(NodeId peer)
    {
        var next = _outgoing.TryGetValue(peer, out var current) ? checked(current + 1UL) : 1UL;
        _outgoing[peer] = next;
        return next;
    }

    /// <summary>
    /// Returns <c>true</c> and advances the watermark if <paramref name="sequenceNumber"/> is strictly
    /// newer than the highest sequence number previously received from <paramref name="peer"/>;
    /// otherwise returns <c>false</c> so stale/reordered weight updates are safely ignored.
    /// </summary>
    public bool TryAcceptIncoming(NodeId peer, ulong sequenceNumber)
    {
        if (sequenceNumber == 0)
        {
            return false;
        }

        if (_highestIncoming.TryGetValue(peer, out var highest) && sequenceNumber <= highest)
        {
            return false;
        }

        _highestIncoming[peer] = sequenceNumber;
        return true;
    }

    public ulong GetLastOutgoing(NodeId peer)
        => _outgoing.TryGetValue(peer, out var value) ? value : 0UL;

    public ulong GetHighestIncoming(NodeId peer)
        => _highestIncoming.TryGetValue(peer, out var value) ? value : 0UL;

    /// <summary>
    /// Removes tracking entries for a node that has left the cluster (used during membership cleanup).
    /// </summary>
    public void RemovePeer(NodeId peer)
    {
        _outgoing.Remove(peer);
        _highestIncoming.Remove(peer);
    }
}
