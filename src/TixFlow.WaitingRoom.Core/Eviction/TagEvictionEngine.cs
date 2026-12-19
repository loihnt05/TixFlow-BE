using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Protocol;
using TixFlow.WaitingRoom.Core.Qpid;
using TixFlow.WaitingRoom.Core.Runtime;
using TixFlow.WaitingRoom.Core.Tokens;

namespace TixFlow.WaitingRoom.Core.Eviction;

/// <summary>
/// Distributed user eviction engine using TAG (Tiny AGgregation) over the QPID spanning tree
/// (Koopmans 2024, Sec. 4.5, 5.2, 9.1 &amp; 9.2). Triggered simultaneously on all nodes at the
/// eviction interval, only the unique QPID root starts an aggregation; newer iterations cleanly
/// supersede stalled or overlapping older rounds, the root executes <c>min(queue, desired - active)</c>
/// QPID <c>deleteMin</c> operations, and then disseminates the merged join-time histogram,
/// dynamic eviction rate, and low-traffic fast-path user slots back down the spanning tree.
/// </summary>
public sealed class TagEvictionEngine
{
    private const double EvictionRateEmaAlpha = 0.35d;

    private readonly QpidNodeEngine _qpid;
    private readonly ActivePassRegistry _passRegistry;
    private readonly ISimulationClock _clock;
    private readonly INodeTransport _transport;
    private readonly HashSet<NodeId> _pendingChildren = [];

    private Func<IReadOnlyList<NodeId>>? _clusterMembersProvider;
    private long _currentIteration;
    private long _lastDisseminationIteration;
    private bool _hasActiveAggregation;
    private bool _isInitiator;
    private NodeId? _tagParent;
    private TagAggregateCounts _accumulated;
    private JoinTimeHistogram _accumulatedHistogram = JoinTimeHistogram.Empty;

    private int _fastPathSlotBudget;
    private bool _fastPathExplicitlyRevoked;
    private int _availableFastPathSlots;
    private int _effectiveRefreshIntervalMs;
    private TrafficRegime _currentTrafficRegime = TrafficRegime.Normal;
    private long? _lastEvictionCompletedAtMs;
    private double _observedEvictionRatePerSecond;
    private long _localDispatchedDeleteMins;

    public TagEvictionEngine(
        QpidNodeEngine qpid,
        ActivePassRegistry passRegistry,
        ISimulationClock clock,
        INodeTransport transport,
        int desiredUserCount,
        bool includeUnclaimedEvictedInActiveCount = false,
        int defaultRefreshIntervalMs = 3_000,
        Func<IReadOnlyList<NodeId>>? clusterMembersProvider = null)
    {
        ArgumentNullException.ThrowIfNull(qpid);
        ArgumentNullException.ThrowIfNull(passRegistry);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentOutOfRangeException.ThrowIfNegative(desiredUserCount);
        ArgumentOutOfRangeException.ThrowIfLessThan(defaultRefreshIntervalMs, 100);

        _qpid = qpid;
        _passRegistry = passRegistry;
        _clock = clock;
        _transport = transport;
        DesiredUserCount = desiredUserCount;
        IncludeUnclaimedEvictedInActiveCount = includeUnclaimedEvictedInActiveCount;
        _effectiveRefreshIntervalMs = defaultRefreshIntervalMs;
        _clusterMembersProvider = clusterMembersProvider;
    }

    public NodeId SelfId => _qpid.SelfId;

    public int DesiredUserCount { get; private set; }

    public int FastPathSlotBudget => _fastPathSlotBudget;

    public int AvailableFastPathSlots => _availableFastPathSlots;

    public int EffectiveRefreshIntervalMs => _effectiveRefreshIntervalMs;

    public TrafficRegime CurrentTrafficRegime => _currentTrafficRegime;

    public double ObservedEvictionRatePerSecond =>
        LatestClusterSnapshot?.ObservedEvictionRatePerSecond ?? _observedEvictionRatePerSecond;

    public bool IncludeUnclaimedEvictedInActiveCount { get; }

    public long CurrentIteration => _currentIteration;

    public bool HasActiveAggregation => _hasActiveAggregation;

    public TagEvictionSummary? LastEvictionSummary { get; private set; }

    public TagClusterSnapshot? LatestClusterSnapshot { get; private set; }

    public void SetClusterMembersProvider(Func<IReadOnlyList<NodeId>>? provider)
    {
        _clusterMembersProvider = provider;
    }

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
    /// Atomically applies a control-plane directive (DVWR-P7B / 7C). Setting
    /// <paramref name="fastPathSlotBudget"/> to <c>0</c> immediately revokes any remaining
    /// local fast-path slots so surge protection activates without waiting for the next TAG tick.
    /// </summary>
    public void UpdateControlPolicy(
        int desiredUserCount,
        int fastPathSlotBudget,
        int? refreshIntervalMs = null,
        TrafficRegime? trafficRegime = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(desiredUserCount);
        ArgumentOutOfRangeException.ThrowIfNegative(fastPathSlotBudget);

        DesiredUserCount = desiredUserCount;
        _fastPathSlotBudget = fastPathSlotBudget;

        if (fastPathSlotBudget == 0)
        {
            _fastPathExplicitlyRevoked = true;
            _availableFastPathSlots = 0;
        }
        else
        {
            _fastPathExplicitlyRevoked = false;
        }

        if (refreshIntervalMs.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(refreshIntervalMs.Value, 100);
            _effectiveRefreshIntervalMs = refreshIntervalMs.Value;
        }

        if (trafficRegime.HasValue)
        {
            _currentTrafficRegime = trafficRegime.Value;
        }
    }

    /// <summary>
    /// Attempts to consume one local fast-path user slot for an incoming Join request
    /// (Koopmans 2024, Sec. 9.2 / DVWR-P7B). Strictly denied whenever any waiting ticket
    /// is queued locally or fast-path slots have been revoked.
    /// </summary>
    public bool TryConsumeFastPathSlot()
    {
        if (!_qpid.LocalQueue.IsEmpty || _availableFastPathSlots <= 0 || _fastPathExplicitlyRevoked)
        {
            return false;
        }

        _availableFastPathSlots--;
        return true;
    }

    /// <summary>
    /// Estimates a queued ticket's global 1-based FIFO position using the latest TAG-disseminated
    /// <see cref="JoinTimeHistogram"/> (Koopmans Sec. 9.1), falling back to <c>localPos * N</c>
    /// only before the first TAG dissemination has arrived.
    /// </summary>
    public int EstimateGlobalPosition(WaitingRoomTicket ticket, int clusterSize)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        var normalizedCluster = Math.Max(1, clusterSize);
        var snapshot = LatestClusterSnapshot;

        if (snapshot is not null && !snapshot.GlobalHistogram.IsEmpty)
        {
            if (ticket.JoinTimeMs > snapshot.GlobalHistogram.MaxJoinTimeMs)
            {
                // Ticket joined after the latest TAG snapshot; estimate near tail using local delta.
                var localCount = _qpid.LocalQueue.Count;
                return Math.Max(snapshot.GlobalHistogram.TotalCount + 1, localCount);
            }

            return snapshot.GlobalHistogram.EstimatePosition(ticket.JoinTimeMs);
        }

        var localPos = _qpid.LocalQueue.Count <= 128
            ? _qpid.LocalQueue.GetLocalPosition(ticket.Identifier) ?? Math.Max(1, _qpid.LocalQueue.Count)
            : Math.Max(1, _qpid.LocalQueue.Count);
        return localPos * normalizedCluster;
    }

    /// <summary>
    /// Estimates global 1-based FIFO position for a newly joining ticket at <paramref name="joinTimeMs"/>.
    /// </summary>
    public int EstimatePositionForNewJoin(long joinTimeMs, int clusterSize)
    {
        var normalizedCluster = Math.Max(1, clusterSize);
        var snapshot = LatestClusterSnapshot;
        if (snapshot is not null && !snapshot.GlobalHistogram.IsEmpty)
        {
            if (joinTimeMs >= snapshot.GlobalHistogram.MaxJoinTimeMs)
            {
                return snapshot.GlobalHistogram.TotalCount + 1;
            }

            return snapshot.GlobalHistogram.EstimatePosition(joinTimeMs);
        }

        return (_qpid.LocalQueue.Count + 1) * normalizedCluster;
    }

    /// <summary>
    /// Computes dynamic ETA in seconds from the observed TAG eviction rate (EMA), falling back
    /// to <paramref name="fallbackRatePerSecond"/> when no eviction rate has been observed yet.
    /// </summary>
    public int? EstimateWaitSeconds(int? positionEstimate, double? fallbackRatePerSecond = null)
    {
        if (positionEstimate is null)
        {
            return null;
        }

        if (positionEstimate.Value <= 0)
        {
            return 0;
        }

        var rate = ObservedEvictionRatePerSecond;
        if (rate <= 0.01d)
        {
            rate = fallbackRatePerSecond.GetValueOrDefault(0d);
        }

        if (rate <= 0.01d)
        {
            return null;
        }

        return Math.Max(1, (int)Math.Ceiling(positionEstimate.Value / rate));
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
        var localHistogram = CaptureLocalHistogram();

        _currentIteration = iteration;
        _pendingChildren.Clear();
        _tagParent = null;
        _isInitiator = true;
        _accumulated = localCounts;
        _accumulatedHistogram = localHistogram;

        var neighbors = _qpid.WeightTable.GetOrderedNeighbors();
        if (neighbors.Count == 0)
        {
            _hasActiveAggregation = false;
            ExecuteEvictionAndDisseminate(iteration, localCounts, localHistogram);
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
    /// Dispatches TAG aggregation and dissemination protocol messages.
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
            case TagDisseminationMessage dissemination:
                HandleDissemination(dissemination);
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
        var localHistogram = CaptureLocalHistogram();
        _currentIteration = message.Iteration;
        _pendingChildren.Clear();
        _isInitiator = false;
        _tagParent = message.Sender;
        _accumulated = localCounts;
        _accumulatedHistogram = localHistogram;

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
            _transport.Send(
                SelfId,
                message.Sender,
                new TagAggregateResponseMessage(SelfId, message.Iteration, _accumulated, _accumulatedHistogram));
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
        _accumulatedHistogram = JoinTimeHistogram.Merge(_accumulatedHistogram, message.Histogram);

        if (_pendingChildren.Count > 0)
        {
            return;
        }

        _hasActiveAggregation = false;
        if (_isInitiator)
        {
            ExecuteEvictionAndDisseminate(message.Iteration, _accumulated, _accumulatedHistogram);
        }
        else if (_tagParent.HasValue)
        {
            _transport.Send(
                SelfId,
                _tagParent.Value,
                new TagAggregateResponseMessage(SelfId, message.Iteration, _accumulated, _accumulatedHistogram));
        }
    }

    public void HandleDissemination(TagDisseminationMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!_qpid.WeightTable.HasNeighbor(message.Sender))
        {
            return;
        }

        if (message.Iteration <= _lastDisseminationIteration)
        {
            return;
        }

        _lastDisseminationIteration = message.Iteration;
        ApplyDisseminatedSnapshot(message, _clock.NowUnixMs);

        // Forward down the spanning tree to every neighbor except the sender.
        var neighbors = _qpid.WeightTable.GetOrderedNeighbors();
        foreach (var neighbor in neighbors)
        {
            if (neighbor != message.Sender)
            {
                _transport.Send(
                    SelfId,
                    neighbor,
                    message with { Sender = SelfId });
            }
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
        _localDispatchedDeleteMins = 0L;
        _qpid.ResetCompletedDeleteMinCounter();
    }

    private TagAggregateCounts CaptureLocalCounts(long nowUnixMs)
    {
        return new TagAggregateCounts(
            ActiveOnSiteCount: _passRegistry.CountActive(nowUnixMs),
            WaitingQueueCount: _qpid.LocalQueue.Count,
            UnclaimedEvictedCount: _qpid.EvictedTickets.Count,
            DispatchedDeleteMins: _localDispatchedDeleteMins,
            CompletedDeleteMins: _qpid.CompletedDeleteMins);
    }

    private JoinTimeHistogram CaptureLocalHistogram()
    {
        var joinTimes = _qpid.LocalQueue.SnapshotSortedJoinTimesMs();
        return joinTimes.Length == 0
            ? JoinTimeHistogram.Empty
            : JoinTimeHistogram.FromSortedJoinTimes(joinTimes);
    }

    private void ExecuteEvictionAndDisseminate(
        long iteration,
        TagAggregateCounts totals,
        JoinTimeHistogram globalHistogram)
    {
        var now = _clock.NowUnixMs;
        var inFlightDeleteMins = totals.InFlightDeleteMinCount;
        var occupied = IncludeUnclaimedEvictedInActiveCount
            ? totals.ActiveOnSiteCount + totals.UnclaimedEvictedCount + inFlightDeleteMins
            : totals.ActiveOnSiteCount + inFlightDeleteMins;

        var unassignedWaiting = Math.Max(0, totals.WaitingQueueCount - inFlightDeleteMins);
        var availableSlots = Math.Max(0, DesiredUserCount - occupied);
        var evictCount = Math.Min(unassignedWaiting, availableSlots);

        UpdateEvictionRateEma(now, evictCount);

        // Koopmans Sec. 9.2 / DVWR-P7B: only allocate fast-path slots when queue is completely empty,
        // no deleteMin bursts are still draining, capacity remains available, and the AI/policy
        // controller authorizes FastPathSlotBudget > 0.
        var totalFastPathSlots = totals.WaitingQueueCount == 0
            && inFlightDeleteMins == 0
            && _fastPathSlotBudget > 0
            && availableSlots > 0
            ? Math.Min(_fastPathSlotBudget, availableSlots)
            : 0;

        var allocations = BuildFastPathAllocations(totalFastPathSlots);

        LastEvictionSummary = new TagEvictionSummary(
            iteration,
            now,
            totals,
            DesiredUserCount,
            evictCount,
            totalFastPathSlots,
            _observedEvictionRatePerSecond);

        _localDispatchedDeleteMins += evictCount;
        for (var i = 0; i < evictCount; i++)
        {
            _qpid.RequestDeleteMin();
        }

        // Update local snapshot on root and disseminate down the spanning tree.
        _lastDisseminationIteration = Math.Max(_lastDisseminationIteration, iteration);
        var dissemination = new TagDisseminationMessage(
            Sender: SelfId,
            Iteration: iteration,
            GlobalCounts: totals,
            GlobalHistogram: globalHistogram,
            ObservedEvictionRatePerSecond: _observedEvictionRatePerSecond,
            TotalFastPathSlots: totalFastPathSlots,
            FastPathSlotAllocations: allocations,
            EffectiveRefreshIntervalMs: _effectiveRefreshIntervalMs,
            TrafficRegime: _currentTrafficRegime);

        ApplyDisseminatedSnapshot(dissemination, now);

        var neighbors = _qpid.WeightTable.GetOrderedNeighbors();
        foreach (var neighbor in neighbors)
        {
            _transport.Send(SelfId, neighbor, dissemination);
        }
    }

    private void ApplyDisseminatedSnapshot(TagDisseminationMessage message, long nowUnixMs)
    {
        var mySlots = 0;
        if (message.TotalFastPathSlots > 0
            && message.GlobalCounts.WaitingQueueCount == 0
            && !_fastPathExplicitlyRevoked
            && message.FastPathSlotAllocations.TryGetValue(SelfId, out var allocated))
        {
            mySlots = Math.Max(0, allocated);
        }

        _availableFastPathSlots = mySlots;
        _observedEvictionRatePerSecond = message.ObservedEvictionRatePerSecond;
        if (message.EffectiveRefreshIntervalMs >= 100)
        {
            _effectiveRefreshIntervalMs = message.EffectiveRefreshIntervalMs;
        }

        _currentTrafficRegime = message.TrafficRegime;

        LatestClusterSnapshot = new TagClusterSnapshot(
            Iteration: message.Iteration,
            ReceivedAtUnixMs: nowUnixMs,
            GlobalCounts: message.GlobalCounts,
            GlobalHistogram: message.GlobalHistogram,
            ObservedEvictionRatePerSecond: message.ObservedEvictionRatePerSecond,
            AllocatedFastPathSlots: mySlots,
            EffectiveRefreshIntervalMs: _effectiveRefreshIntervalMs,
            TrafficRegime: _currentTrafficRegime);
    }

    private Dictionary<NodeId, int> BuildFastPathAllocations(int totalFastPathSlots)
    {
        var allocations = new Dictionary<NodeId, int>();
        if (totalFastPathSlots <= 0)
        {
            return allocations;
        }

        IReadOnlyList<NodeId> members;
        var provided = _clusterMembersProvider?.Invoke();
        if (provided is not null && provided.Count > 0)
        {
            var sorted = provided.ToArray();
            Array.Sort(sorted);
            members = sorted;
        }
        else
        {
            var fallback = new List<NodeId> { SelfId };
            fallback.AddRange(_qpid.WeightTable.GetOrderedNeighbors());
            fallback.Sort();
            members = fallback;
        }

        var count = members.Count;
        var baseShare = totalFastPathSlots / count;
        var remainder = totalFastPathSlots % count;

        // Deterministic fair partition across sorted cluster members; sum == totalFastPathSlots exactly.
        for (var i = 0; i < count; i++)
        {
            var share = baseShare + (i < remainder ? 1 : 0);
            if (share > 0)
            {
                allocations[members[i]] = share;
            }
        }

        return allocations;
    }

    private void UpdateEvictionRateEma(long nowUnixMs, int evictedCount)
    {
        if (!_lastEvictionCompletedAtMs.HasValue)
        {
            _lastEvictionCompletedAtMs = nowUnixMs;
            if (evictedCount > 0)
            {
                _observedEvictionRatePerSecond = evictedCount;
            }

            return;
        }

        var elapsedMs = Math.Max(100L, nowUnixMs - _lastEvictionCompletedAtMs.Value);
        _lastEvictionCompletedAtMs = nowUnixMs;

        if (evictedCount <= 0)
        {
            return;
        }

        var instantaneousRate = evictedCount / (elapsedMs / 1000.0d);
        _observedEvictionRatePerSecond = _observedEvictionRatePerSecond <= 0d
            ? instantaneousRate
            : (EvictionRateEmaAlpha * instantaneousRate) + ((1d - EvictionRateEmaAlpha) * _observedEvictionRatePerSecond);
    }
}
