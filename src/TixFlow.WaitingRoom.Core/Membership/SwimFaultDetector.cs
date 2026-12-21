using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Runtime;

namespace TixFlow.WaitingRoom.Core.Membership;

/// <summary>
/// Simplified SWIM fault detector with Round-Robin Probe Target Selection (Koopmans 2024,
/// Sec. 4.6 &amp; 4.6.1, [4] Sec. 4.3). Guarantees time-bounded fault detection while omitting
/// indirect probes, suspicion delay, and infection dissemination for faster queue recovery.
/// </summary>
public sealed class SwimFaultDetector
{
    private readonly ISimulationClock _clock;
    private readonly IDeterministicRandom _random;
    private readonly INodeTransport _transport;
    private readonly HashSet<NodeId> _members = [];
    private readonly List<NodeId> _roundRobinQueue = [];
    private readonly Dictionary<NodeId, PendingProbe> _pendingProbes = new();

    private ulong _nextProbeId;
    private int _roundRobinIndex;

    public SwimFaultDetector(
        NodeId selfId,
        ISimulationClock clock,
        IDeterministicRandom random,
        INodeTransport transport,
        long faultDetectionTimeoutMs = 200)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(random);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(faultDetectionTimeoutMs);

        SelfId = selfId;
        _clock = clock;
        _random = random;
        _transport = transport;
        FaultDetectionTimeoutMs = faultDetectionTimeoutMs;
        _members.Add(selfId);
    }

    public NodeId SelfId { get; }

    public long FaultDetectionTimeoutMs { get; }

    public int PendingProbeCount => _pendingProbes.Count;

    public IReadOnlyCollection<NodeId> KnownMembers => _members;

    /// <summary>
    /// Synchronizes the SWIM membership list with the latest spanning tree member set.
    /// Newly added members are appended to the current round-robin cycle; removed members
    /// are purged from both the round-robin list and pending probes.
    /// </summary>
    public void SyncMembers(IEnumerable<NodeId> currentMembers)
    {
        ArgumentNullException.ThrowIfNull(currentMembers);

        var nextSet = new HashSet<NodeId>(currentMembers) { SelfId };

        // Remove departed members
        _members.RemoveWhere(m => !nextSet.Contains(m));
        for (var i = _roundRobinQueue.Count - 1; i >= 0; i--)
        {
            if (!nextSet.Contains(_roundRobinQueue[i]))
            {
                _roundRobinQueue.RemoveAt(i);
                if (i < _roundRobinIndex)
                {
                    _roundRobinIndex--;
                }
            }
        }

        foreach (var pendingTarget in _pendingProbes.Keys.ToList())
        {
            if (!nextSet.Contains(pendingTarget))
            {
                _pendingProbes.Remove(pendingTarget);
            }
        }

        // Add newly joined members in deterministic order
        foreach (var member in nextSet.OrderBy(m => m))
        {
            if (_members.Add(member) && member != SelfId)
            {
                _roundRobinQueue.Add(member);
            }
        }

        if (_roundRobinIndex < 0)
        {
            _roundRobinIndex = 0;
        }
    }

    /// <summary>
    /// Runs one periodic SWIM probe step: selects the next peer via Round-Robin Probe Target
    /// Selection and sends a direct <see cref="SwimPingMessage"/>. Returns the probed peer, or
    /// <c>null</c> if this node is the only member in the cluster.
    /// </summary>
    public NodeId? ProbeNextPeer()
    {
        if (_members.Count <= 1)
        {
            return null;
        }

        if (_roundRobinIndex >= _roundRobinQueue.Count)
        {
            RefillRoundRobinCycle();
        }

        if (_roundRobinQueue.Count == 0)
        {
            return null;
        }

        var target = _roundRobinQueue[_roundRobinIndex++];
        var probeId = checked(++_nextProbeId);
        var deadlineMs = checked(_clock.NowUnixMs + FaultDetectionTimeoutMs);

        // Preserve earliest unacknowledged deadline if a previous probe to target is still pending
        if (!_pendingProbes.ContainsKey(target))
        {
            _pendingProbes[target] = new PendingProbe(probeId, deadlineMs);
        }

        _transport.Send(SelfId, target, new SwimPingMessage(SelfId, probeId));
        return target;
    }

    /// <summary>
    /// Checks all unacknowledged probes against the current clock and returns all nodes whose
    /// ping timed out (Koopmans Sec. 4.6: immediately declare faulty without suspicion delay).
    /// </summary>
    public IReadOnlyList<NodeId> DetectTimedOutPeers()
    {
        if (_pendingProbes.Count == 0)
        {
            return [];
        }

        var now = _clock.NowUnixMs;
        List<NodeId>? faulty = null;

        foreach (var (target, probe) in _pendingProbes)
        {
            if (now >= probe.DeadlineUnixMs)
            {
                faulty ??= [];
                faulty.Add(target);
            }
        }

        if (faulty is null)
        {
            return [];
        }

        faulty.Sort();
        foreach (var dead in faulty)
        {
            _pendingProbes.Remove(dead);
        }

        return faulty;
    }

    public void HandleMessage(INodeMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        switch (message)
        {
            case SwimPingMessage ping:
                HandlePing(ping);
                break;
            case SwimAckMessage ack:
                HandleAck(ack);
                break;
            default:
                throw new NotSupportedException($"Unsupported SWIM message type '{message.GetType().Name}'.");
        }
    }

    public void HandlePing(SwimPingMessage ping)
    {
        ArgumentNullException.ThrowIfNull(ping);
        _transport.Send(SelfId, ping.Sender, new SwimAckMessage(SelfId, ping.ProbeId));
    }

    public void HandleAck(SwimAckMessage ack)
    {
        ArgumentNullException.ThrowIfNull(ack);
        if (_pendingProbes.TryGetValue(ack.Sender, out var pending) && ack.ProbeId >= pending.ProbeId)
        {
            _pendingProbes.Remove(ack.Sender);
        }
    }

    private void RefillRoundRobinCycle()
    {
        _roundRobinQueue.Clear();
        foreach (var member in _members)
        {
            if (member != SelfId)
            {
                _roundRobinQueue.Add(member);
            }
        }

        _roundRobinQueue.Sort();
        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_roundRobinQueue);
        _random.Shuffle(span);
        _roundRobinIndex = 0;
    }

    private readonly record struct PendingProbe(ulong ProbeId, long DeadlineUnixMs);
}
