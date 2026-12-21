using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Queue;
using TixFlow.WaitingRoom.Core.Runtime;
using TixFlow.WaitingRoom.Core.Tokens;

namespace TixFlow.WaitingRoom.Core.Qpid;

/// <summary>
/// Modified QPID distributed priority queue node engine (Koopmans 2024, Ch. 3 &amp; Sec. 4.3–4.4).
/// Maintains item locality in a per-node <see cref="LocalTicketQueue"/>, lazily propagates
/// branch minimums along the spanning tree using non-FIFO sequence counters, omits unnecessary
/// <c>deleteMin</c> return messages, and preserves the at-most-one-root invariant.
/// </summary>
public sealed class QpidNodeEngine
{
    private readonly ISimulationClock _clock;
    private readonly INodeTransport _transport;
    private readonly Dictionary<TicketIdentifier, WaitingRoomTicket> _evictedTickets = new();
    private readonly Queue<QpidDeleteMinMessage> _pendingDeleteMins = new();
    private readonly Dictionary<NodeId, ulong> _lastFindRootOutgoing = new();
    private readonly Dictionary<NodeId, ulong> _lastFindRootIncoming = new();
    private bool _isFlushingPendingDeleteMins;

    public QpidNodeEngine(NodeId selfId, ISimulationClock clock, INodeTransport transport)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(transport);

        SelfId = selfId;
        _clock = clock;
        _transport = transport;
        LocalQueue = new LocalTicketQueue();
        WeightTable = new QpidWeightTable(selfId);
        SequenceTracker = new PeerSequenceTracker();
    }

    public NodeId SelfId { get; }

    public NodeId? Parent { get; private set; }

    public bool IsRoot => Parent.HasValue && Parent.Value == SelfId;

    public LocalTicketQueue LocalQueue { get; }

    public QpidWeightTable WeightTable { get; }

    public PeerSequenceTracker SequenceTracker { get; }

    public IReadOnlyDictionary<TicketIdentifier, WaitingRoomTicket> EvictedTickets => _evictedTickets;

    public int PendingDeleteMinCount => _pendingDeleteMins.Count;

    /// <summary>
    /// Monotonic count of QPID <c>deleteMin</c> operations completed on this node since the last
    /// membership tree epoch reset (either evicted a waiting ticket or terminated as an empty-queue no-op).
    /// Paired with TAG's per-node dispatched count to measure exact cluster-wide in-flight <c>deleteMin</c>s.
    /// </summary>
    public long CompletedDeleteMins { get; private set; }

    internal void ResetCompletedDeleteMinCounter() => CompletedDeleteMins = 0L;

    /// <summary>
    /// Raised after a neighbor's weight is updated via <see cref="HandleUpdate"/> or
    /// <see cref="HandleFindRoot"/> so dynamic membership (DVWR-P4) can immediately elect
    /// a discarded QPID parent once all neighbor weights are available.
    /// </summary>
    internal event Action<NodeId>? NeighborWeightUpdated;

    /// <summary>
    /// Initialises a standalone bootstrap node as the sole QPID root (Koopmans 2024, Sec. 4.4).
    /// </summary>
    public void InitializeAsSingleRoot()
    {
        Parent = SelfId;
        WeightTable.SetSelfWeight(LocalQueue.PeekMinWeight());
    }

    /// <summary>
    /// Initialises this node inside a pre-built static spanning tree with a known root direction
    /// (used for hand-made multi-node QPID verification prior to dynamic membership in DVWR-P4).
    /// </summary>
    public void InitializeInStaticTree(IReadOnlyCollection<NodeId> neighbors, NodeId parentTowardRoot)
    {
        ArgumentNullException.ThrowIfNull(neighbors);

        foreach (var neighbor in neighbors)
        {
            WeightTable.AddNeighbor(neighbor, markReceived: true);
        }

        if (parentTowardRoot != SelfId && !WeightTable.HasNeighbor(parentTowardRoot))
        {
            throw new ArgumentException(
                $"Parent {parentTowardRoot} must be either self ({SelfId}) or a spanning-tree neighbor.",
                nameof(parentTowardRoot));
        }

        Parent = parentTowardRoot;
        WeightTable.SetSelfWeight(LocalQueue.PeekMinWeight());
    }

    /// <summary>
    /// Enqueues a user's ticket locally (item locality) and lazily propagates QPID updates
    /// if the local queue minimum changed.
    /// </summary>
    public bool Insert(WaitingRoomTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);

        if (!LocalQueue.TryInsert(ticket))
        {
            return false;
        }

        if (WeightTable.SetSelfWeight(LocalQueue.PeekMinWeight()))
        {
            PropagateUpdates();
        }

        return true;
    }

    /// <summary>
    /// Removes a specific ticket from this node's local queue (abandonment or expiry cleanup),
    /// realigning the QPID root if this node was the root and no longer holds the global minimum.
    /// </summary>
    public bool RemoveLocal(TicketIdentifier ticketId, out WaitingRoomTicket? removedTicket)
    {
        if (!LocalQueue.TryRemove(ticketId, out removedTicket))
        {
            return false;
        }

        OnLocalMinPotentiallyIncreased();
        return true;
    }

    /// <summary>
    /// Removes expired waiting tickets from this node's local queue and realigns QPID if needed.
    /// </summary>
    public int CleanupExpiredWaitingTickets(long nowUnixMs)
    {
        var removed = LocalQueue.RemoveExpired(nowUnixMs);
        if (removed > 0)
        {
            OnLocalMinPotentiallyIncreased();
        }

        return removed;
    }

    /// <summary>
    /// Claims and removes an evicted ticket when the user executes <c>Leave</c> (Koopmans Sec. 4.2.3).
    /// </summary>
    public bool TryClaimEvictedTicket(TicketIdentifier ticketId, out WaitingRoomTicket? evictedTicket)
    {
        if (_evictedTickets.TryGetValue(ticketId, out var found))
        {
            _evictedTickets.Remove(ticketId);
            evictedTicket = found;
            return true;
        }

        evictedTicket = null;
        return false;
    }

    /// <summary>
    /// Removes unclaimed evicted tickets whose expiry has elapsed.
    /// </summary>
    public int CleanupExpiredEvictedTickets(long nowUnixMs)
    {
        if (_evictedTickets.Count == 0)
        {
            return 0;
        }

        List<TicketIdentifier>? expired = null;
        foreach (var (id, ticket) in _evictedTickets)
        {
            if (ticket.IsExpired(nowUnixMs))
            {
                expired ??= [];
                expired.Add(id);
            }
        }

        if (expired is null)
        {
            return 0;
        }

        foreach (var id in expired)
        {
            _evictedTickets.Remove(id);
        }

        return expired.Count;
    }

    /// <summary>
    /// Triggers a QPID <c>deleteMin</c> operation starting from this node (Koopmans Sec. 3.3.1 &amp; 4.3.1).
    /// </summary>
    public void RequestDeleteMin()
    {
        HandleDeleteMin(new QpidDeleteMinMessage(SelfId));
    }

    /// <summary>
    /// Dispatches any QPID protocol message delivered by <see cref="INodeTransport"/>.
    /// </summary>
    public void HandleMessage(INodeMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        switch (message)
        {
            case QpidUpdateMessage update:
                HandleUpdate(update);
                break;
            case QpidFindRootMessage findRoot:
                HandleFindRoot(findRoot);
                break;
            case QpidDeleteMinMessage deleteMin:
                HandleDeleteMin(deleteMin);
                break;
            default:
                throw new NotSupportedException($"Unsupported QPID message type '{message.GetType().Name}'.");
        }
    }

    public void HandleUpdate(QpidUpdateMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        // Recovery check (Koopmans Sec. 4.3.3): ignore updates from non-neighbors.
        if (!WeightTable.HasNeighbor(message.Sender))
        {
            return;
        }

        // Non-FIFO channel workaround (Koopmans Sec. 4.3.2): discard stale out-of-order updates.
        if (!SequenceTracker.TryAcceptIncoming(message.Sender, message.SequenceNumber))
        {
            return;
        }

        WeightTable.SetNeighborWeight(message.Sender, message.MinWeight);
        NeighborWeightUpdated?.Invoke(message.Sender);

        if (IsRoot)
        {
            var (bestHolder, bestWeight) = WeightTable.GetGlobalMinEntry();
            if (bestWeight is not null && bestHolder != SelfId)
            {
                TransferRootTo(bestHolder);
                return;
            }
        }

        PropagateUpdates();
    }

    public void HandleFindRoot(QpidFindRootMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!WeightTable.HasNeighbor(message.Sender))
        {
            return;
        }

        if (!_lastFindRootIncoming.TryGetValue(message.Sender, out var lastFindRoot)
            || message.SequenceNumber > lastFindRoot)
        {
            _lastFindRootIncoming[message.Sender] = message.SequenceNumber;
        }

        // Only update the sender's branch weight if this sequence number is strictly newer
        // (prevents an out-of-order FindRoot from overwriting a newer Update), while ALWAYS
        // honoring the root ownership transfer so the single root token is never lost.
        if (SequenceTracker.TryAcceptIncoming(message.Sender, message.SequenceNumber))
        {
            WeightTable.SetNeighborWeight(message.Sender, message.SenderBranchWeight);
            NeighborWeightUpdated?.Invoke(message.Sender);
        }

        var (bestHolder, bestWeight) = WeightTable.GetGlobalMinEntry();
        if (bestWeight is not null && bestHolder != SelfId)
        {
            TransferRootTo(bestHolder);
            return;
        }

        // This node now holds the global minimum (or the entire network is empty): claim root.
        Parent = SelfId;
        PropagateUpdates();
        FlushPendingDeleteMins();
    }

    public void HandleDeleteMin(QpidDeleteMinMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!Parent.HasValue)
        {
            _pendingDeleteMins.Enqueue(message);
            return;
        }

        if (Parent.Value != SelfId)
        {
            // Non-FIFO overtake protection: if this DeleteMin requires a FindRoot sequence from
            // message.Sender that has not yet been received, buffer it until that FindRoot arrives.
            var seenFindRoot = _lastFindRootIncoming.TryGetValue(message.Sender, out var seen) ? seen : 0UL;
            if (message.Sender != SelfId && message.RequiredSequence > seenFindRoot)
            {
                _pendingDeleteMins.Enqueue(message);
                return;
            }

            // Koopmans Sec. 4.3.1: forward toward root without returning any reply message.
            var requiredSeq = _lastFindRootOutgoing.TryGetValue(Parent.Value, out var outgoing) ? outgoing : 0UL;
            _transport.Send(SelfId, Parent.Value, new QpidDeleteMinMessage(SelfId, requiredSeq));
            return;
        }

        // We are currently the QPID root.
        if (LocalQueue.TryDequeueMin(out var dequeued) && dequeued is not null)
        {
            CompletedDeleteMins++;
            var evicted = dequeued with
            {
                EvictionTimeMs = _clock.NowUnixMs,
                PreviousPositionEstimate = 0,
            };
            _evictedTickets[evicted.Identifier] = evicted;
            OnLocalMinPotentiallyIncreased();
            return;
        }

        // Local queue at root was empty; check whether a neighbor holds a non-empty weight.
        var (bestHolder, bestWeight) = WeightTable.GetGlobalMinEntry();
        if (bestWeight is not null && bestHolder != SelfId)
        {
            _pendingDeleteMins.Enqueue(message);
            TransferRootTo(bestHolder);
        }
        else
        {
            CompletedDeleteMins++;
        }
    }

    /// <summary>
    /// Allows membership-change logic (DVWR-P4) to reset <see cref="Parent"/> when spanning-tree
    /// edges are removed, or set a newly elected parent once neighbor updates arrive.
    /// </summary>
    internal void SetParentForMembership(NodeId? newParent)
    {
        Parent = newParent;
        if (newParent.HasValue)
        {
            FlushPendingDeleteMins();
        }
    }

    /// <summary>
    /// Cleans up per-peer weight, sequence, and FindRoot tracking when a spanning-tree edge is removed.
    /// </summary>
    internal void RemoveNeighborForMembership(NodeId removedNeighbor)
    {
        WeightTable.RemoveNeighbor(removedNeighbor);
        SequenceTracker.RemovePeer(removedNeighbor);
        _lastFindRootOutgoing.Remove(removedNeighbor);
        _lastFindRootIncoming.Remove(removedNeighbor);
    }

    /// <summary>
    /// Triggers the Koopmans Sec. 4.7.2–4.7.3 post-membership <c>findRoot</c> step once a node
    /// whose edges were removed has elected its new parent: if the new parent is a neighbor, sends
    /// <c>findRoot</c> along that parent pointer so a crashed root's token is cleanly recovered;
    /// if self is root, transfers rootship if a neighbor holds a strictly smaller weight.
    /// </summary>
    internal void TriggerFindRootAfterMembership()
    {
        if (!Parent.HasValue)
        {
            return;
        }

        if (IsRoot)
        {
            var (bestHolder, bestWeight) = WeightTable.GetGlobalMinEntry();
            if (bestWeight is not null && bestHolder != SelfId)
            {
                TransferRootTo(bestHolder);
            }
            else
            {
                PropagateUpdates(forceInitialEmpty: true);
            }

            return;
        }

        TransferRootTo(Parent.Value);
    }

    /// <summary>
    /// Forces propagation of current branch minimums to all neighbors whose last-sent weight
    /// differs from the current excluded minimum (used after membership transitions).
    /// </summary>
    public void PropagateUpdates(bool forceInitialEmpty = false)
    {
        foreach (var neighbor in WeightTable.GetOrderedNeighbors())
        {
            var branchWeight = WeightTable.GetMinWeightExcluding(neighbor);
            if (!WeightTable.NeedsSendUpdate(neighbor, branchWeight, forceInitialEmpty))
            {
                continue;
            }

            WeightTable.RecordSentWeight(neighbor, branchWeight);
            var seq = SequenceTracker.NextOutgoing(neighbor);
            _transport.Send(SelfId, neighbor, new QpidUpdateMessage(SelfId, branchWeight, seq));
        }
    }

    private void OnLocalMinPotentiallyIncreased()
    {
        WeightTable.SetSelfWeight(LocalQueue.PeekMinWeight());

        if (IsRoot)
        {
            var (bestHolder, bestWeight) = WeightTable.GetGlobalMinEntry();
            if (bestWeight is not null && bestHolder != SelfId)
            {
                TransferRootTo(bestHolder);
                return;
            }
        }

        PropagateUpdates();
    }

    private void TransferRootTo(NodeId targetNeighbor)
    {
        var branchWeightForTarget = WeightTable.GetMinWeightExcluding(targetNeighbor);
        Parent = targetNeighbor;
        WeightTable.RecordSentWeight(targetNeighbor, branchWeightForTarget);

        var seq = SequenceTracker.NextOutgoing(targetNeighbor);
        _lastFindRootOutgoing[targetNeighbor] = seq;
        _transport.Send(
            SelfId,
            targetNeighbor,
            new QpidFindRootMessage(SelfId, branchWeightForTarget, seq, _clock.NowUnixMs));

        PropagateUpdates();
        FlushPendingDeleteMins();
    }

    private void FlushPendingDeleteMins()
    {
        if (_isFlushingPendingDeleteMins || !Parent.HasValue || _pendingDeleteMins.Count == 0)
        {
            return;
        }

        _isFlushingPendingDeleteMins = true;
        try
        {
            while (Parent.HasValue && _pendingDeleteMins.Count > 0)
            {
                _ = _pendingDeleteMins.Dequeue();
                HandleDeleteMin(new QpidDeleteMinMessage(SelfId));
            }
        }
        finally
        {
            _isFlushingPendingDeleteMins = false;
        }
    }
}
