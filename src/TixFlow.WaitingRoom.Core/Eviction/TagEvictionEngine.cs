using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Qpid;
using TixFlow.WaitingRoom.Core.Runtime;

namespace TixFlow.WaitingRoom.Core.Eviction;

/// <summary>
/// Distributed user eviction engine using TAG (Tiny AGgregation) over the QPID spanning tree
/// (Koopmans 2024, Sec. 4.5 &amp; 5.2). Triggered simultaneously on all nodes at the eviction interval,
/// only the unique QPID root starts an aggregation; newer iterations cleanly supersede stalled or
/// overlapping older rounds, and the root executes <c>min(queue, desired - active)</c> QPID
/// <c>deleteMin</c> operations upon completion.
/// </summary>
public sealed class TagEvictionEngine
{
    private readonly QpidNodeEngine _qpid;
    private readonly ActivePassRegistry _passRegistry;
    private readonly ISimulationClock _clock;
    private readonly INodeTransport _transport;
    private readonly HashSet<NodeId> _pendingChildren = [];

    private long _currentIteration;
    private bool _hasActiveAggregation;
    private bool _isInitiator;
    private NodeId? _tagParent;
    private TagAggregateCounts _accumulated;

    public TagEvictionEngine(
        QpidNodeEngine qpid,
        ActivePassRegistry passRegistry,
        ISimulationClock clock,
        INodeTransport transport,
        int desiredUserCount,
        bool includeUnclaimedEvictedInActiveCount = false)
    {
        ArgumentNullException.ThrowIfNull(qpid);
        ArgumentNullException.ThrowIfNull(passRegistry);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentOutOfRangeException.ThrowIfNegative(desiredUserCount);

        _qpid = qpid;
        _passRegistry = passRegistry;
        _clock = clock;
        _transport = transport;
        DesiredUserCount = desiredUserCount;
        IncludeUnclaimedEvictedInActiveCount = includeUnclaimedEvictedInActiveCount;
    }

    public NodeId SelfId => _qpid.SelfId;

    public int DesiredUserCount { get; private set; }

    public bool IncludeUnclaimedEvictedInActiveCount { get; }

    public long CurrentIteration => _currentIteration;

    public bool HasActiveAggregation => _hasActiveAggregation;

    public TagEvictionSummary? LastEvictionSummary { get; private set; }

    /// <summary>
    /// Dynamically updates <see cref="DesiredUserCount"/> (used by DVWR-P7 Adaptive &amp; AI
    /// High/Low Traffic Control instead of Koopmans' static startup constant).
    /// </summary>
    public void UpdateDesiredUserCount(int newDesiredUserCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(newDesiredUserCount);
        DesiredUserCount = newDesiredUserCount;
    }

    /// <summary>
    /// Synchronized eviction interval trigger (Koopmans Sec. 4.5.1).
    /// Only acts if this node is currently the unique QPID root; safely skips otherwise.
    /// </summary>
    public bool TriggerEviction()
    {
        if (!_qpid.IsRoot)
        {
            return false;
        }

        var now = _clock.NowUnixMs;
        var iteration = now > _currentIteration ? now : checked(_currentIteration + 1);
        var localCounts = CaptureLocalCounts(now);

        _currentIteration = iteration;
        _pendingChildren.Clear();
        _tagParent = null;
        _isInitiator = true;
        _accumulated = localCounts;

        var neighbors = _qpid.WeightTable.GetOrderedNeighbors();
        if (neighbors.Count == 0)
        {
            _hasActiveAggregation = false;
            ExecuteEviction(iteration, localCounts);
            return true;
        }

        _hasActiveAggregation = true;
        foreach (var neighbor in neighbors)
        {
            _pendingChildren.Add(neighbor);
            _transport.Send(SelfId, neighbor, new TagAggregateRequestMessage(SelfId, iteration, SelfId));
        }

        return true;
    }

    /// <summary>
    /// Dispatches TAG aggregation protocol messages.
    /// </summary>
    public void HandleMessage(INodeMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        switch (message)
        {
            case TagAggregateRequestMessage request:
                HandleAggregateRequest(request);
                break;
            case TagAggregateResponseMessage response:
                HandleAggregateResponse(response);
                break;
            default:
                throw new NotSupportedException($"Unsupported TAG message type '{message.GetType().Name}'.");
        }
    }

    public void HandleAggregateRequest(TagAggregateRequestMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!_qpid.WeightTable.HasNeighbor(message.Sender))
        {
            return;
        }

        // Koopmans Sec. 5.2: discard requests with lower or duplicate iteration.
        if (message.Iteration <= _currentIteration)
        {
            return;
        }

        // Higher iteration supersedes any incomplete earlier aggregation at this node.
        var localCounts = CaptureLocalCounts(_clock.NowUnixMs);
        _currentIteration = message.Iteration;
        _pendingChildren.Clear();
        _isInitiator = false;
        _tagParent = message.Sender;
        _accumulated = localCounts;

        var neighbors = _qpid.WeightTable.GetOrderedNeighbors();
        var children = new List<NodeId>(neighbors.Count);
        foreach (var neighbor in neighbors)
        {
            if (neighbor != message.Sender)
            {
                children.Add(neighbor);
            }
        }

        if (children.Count == 0)
        {
            _hasActiveAggregation = false;
            _transport.Send(SelfId, message.Sender, new TagAggregateResponseMessage(SelfId, message.Iteration, _accumulated));
            return;
        }

        _hasActiveAggregation = true;
        foreach (var child in children)
        {
            _pendingChildren.Add(child);
            _transport.Send(SelfId, child, new TagAggregateRequestMessage(SelfId, message.Iteration, message.InitiatorRoot));
        }
    }

    public void HandleAggregateResponse(TagAggregateResponseMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        // Koopmans Sec. 5.2: ignore responses for all but the current active aggregation.
        if (!_hasActiveAggregation || message.Iteration != _currentIteration)
        {
            return;
        }

        if (!_pendingChildren.Remove(message.Sender))
        {
            return;
        }

        _accumulated += message.Counts;

        if (_pendingChildren.Count > 0)
        {
            return;
        }

        _hasActiveAggregation = false;
        if (_isInitiator)
        {
            ExecuteEviction(message.Iteration, _accumulated);
        }
        else if (_tagParent.HasValue)
        {
            _transport.Send(SelfId, _tagParent.Value, new TagAggregateResponseMessage(SelfId, message.Iteration, _accumulated));
        }
    }

    /// <summary>
    /// Runs periodic expiry cleanup across waiting tickets, unclaimed evicted tickets,
    /// and active passes on this node (Koopmans Sec. 4.2.3 &amp; 6.1.3).
    /// </summary>
    public NodeCleanupSummary RunCleanup()
    {
        var now = _clock.NowUnixMs;
        var expiredWaiting = _qpid.CleanupExpiredWaitingTickets(now);
        var expiredEvicted = _qpid.CleanupExpiredEvictedTickets(now);
        var expiredPasses = _passRegistry.CleanupExpired(now);
        return new NodeCleanupSummary(expiredWaiting, expiredEvicted, expiredPasses);
    }

    /// <summary>
    /// Aborts any in-flight aggregation when spanning-tree membership changes (DVWR-P4);
    /// the next synchronized eviction interval will cleanly start a fresh aggregation.
    /// </summary>
    public void ResetInFlightAggregation()
    {
        _hasActiveAggregation = false;
        _pendingChildren.Clear();
        _tagParent = null;
        _isInitiator = false;
    }

    private TagAggregateCounts CaptureLocalCounts(long nowUnixMs)
    {
        return new TagAggregateCounts(
            ActiveOnSiteCount: _passRegistry.CountActive(nowUnixMs),
            WaitingQueueCount: _qpid.LocalQueue.Count,
            UnclaimedEvictedCount: _qpid.EvictedTickets.Count);
    }

    private void ExecuteEviction(long iteration, TagAggregateCounts totals)
    {
        var occupied = IncludeUnclaimedEvictedInActiveCount
            ? totals.ActiveOnSiteCount + totals.UnclaimedEvictedCount
            : totals.ActiveOnSiteCount;

        var availableSlots = Math.Max(0, DesiredUserCount - occupied);
        var evictCount = Math.Min(totals.WaitingQueueCount, availableSlots);

        LastEvictionSummary = new TagEvictionSummary(
            iteration,
            _clock.NowUnixMs,
            totals,
            DesiredUserCount,
            evictCount);

        for (var i = 0; i < evictCount; i++)
        {
            _qpid.RequestDeleteMin();
        }
    }
}
