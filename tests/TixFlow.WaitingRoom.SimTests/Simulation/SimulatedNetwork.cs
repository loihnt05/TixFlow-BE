using TixFlow.WaitingRoom.Core.Membership;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Qpid;
using TixFlow.WaitingRoom.Core.Runtime;

namespace TixFlow.WaitingRoom.SimTests.Simulation;

public sealed record ScheduledClusterMessage(
    NodeId From,
    NodeId To,
    INodeMessage Message,
    long SentTickMs,
    long DeliveryTickMs,
    ulong Sequence);

/// <summary>
/// Deterministic in-memory cluster transport with per-message uniform latency (default 10–20ms,
/// Koopmans Sec. 6.1.3) that naturally produces non-FIFO reordering, plus crash-stop drop semantics.
/// </summary>
public sealed class SimulatedNetwork : INodeTransport
{
    private readonly ISimulationClock _clock;
    private readonly IDeterministicRandom _random;
    private readonly int _minLatencyMs;
    private readonly int _maxLatencyMs;
    private readonly PriorityQueue<ScheduledClusterMessage, DeliveryKey> _queue = new();
    private readonly HashSet<NodeId> _crashedNodes = [];

    private ulong _nextSequence;
    private int _inFlightStructuralCount;

    public SimulatedNetwork(
        ISimulationClock clock,
        IDeterministicRandom random,
        int minLatencyMs = 10,
        int maxLatencyMs = 20)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(random);
        if (minLatencyMs < 0 || maxLatencyMs < minLatencyMs)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLatencyMs), maxLatencyMs, "Latency bounds must satisfy 0 <= min <= max.");
        }

        _clock = clock;
        _random = random;
        _minLatencyMs = minLatencyMs;
        _maxLatencyMs = maxLatencyMs;
    }

    public int InFlightCount => _queue.Count;

    public bool HasInFlightStructuralMessages => _inFlightStructuralCount > 0;

    public long TotalMessagesSent { get; private set; }

    public long TotalMessagesDelivered { get; private set; }

    public long TotalMessagesDropped { get; private set; }

    public void MarkNodeCrashed(NodeId nodeId) => _crashedNodes.Add(nodeId);

    public bool IsNodeCrashed(NodeId nodeId) => _crashedNodes.Contains(nodeId);

    public void Send(NodeId from, NodeId to, INodeMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (_crashedNodes.Contains(from) || _crashedNodes.Contains(to))
        {
            TotalMessagesDropped++;
            return;
        }

        var now = _clock.NowUnixMs;
        var latency = _minLatencyMs == _maxLatencyMs
            ? _minLatencyMs
            : _random.NextInt(_minLatencyMs, _maxLatencyMs + 1);
        var deliveryTick = checked(now + latency);
        var seq = checked(++_nextSequence);

        var scheduled = new ScheduledClusterMessage(from, to, message, now, deliveryTick, seq);
        _queue.Enqueue(scheduled, new DeliveryKey(deliveryTick, seq));
        TotalMessagesSent++;

        if (IsStructuralMessage(message))
        {
            _inFlightStructuralCount++;
        }
    }

    public void Broadcast(NodeId from, IReadOnlyCollection<NodeId> recipients, INodeMessage message)
    {
        ArgumentNullException.ThrowIfNull(recipients);
        ArgumentNullException.ThrowIfNull(message);

        foreach (var recipient in recipients)
        {
            if (recipient != from)
            {
                Send(from, recipient, message);
            }
        }
    }

    /// <summary>
    /// Dequeues all messages scheduled to arrive on or before <paramref name="currentTickMs"/>,
    /// filtering out messages addressed to nodes that crashed while in flight.
    /// </summary>
    public List<ScheduledClusterMessage> DequeueDueMessages(long currentTickMs)
    {
        var due = new List<ScheduledClusterMessage>();

        while (_queue.TryPeek(out var next, out _) && next.DeliveryTickMs <= currentTickMs)
        {
            var item = _queue.Dequeue();
            if (IsStructuralMessage(item.Message))
            {
                _inFlightStructuralCount--;
            }

            if (_crashedNodes.Contains(item.To))
            {
                TotalMessagesDropped++;
                continue;
            }

            TotalMessagesDelivered++;
            due.Add(item);
        }

        return due;
    }

    public IReadOnlyList<ScheduledClusterMessage> PeekAllInFlight()
        => _queue.UnorderedItems.Select(x => x.Element).OrderBy(x => x.DeliveryTickMs).ThenBy(x => x.Sequence).ToList();

    private static bool IsStructuralMessage(INodeMessage message)
        => message is QpidUpdateMessage
            or QpidFindRootMessage
            or QpidDeleteMinMessage
            or MembershipJoinRequestMessage
            or MembershipTreeUpdateMessage;

    private readonly record struct DeliveryKey(long DeliveryTickMs, ulong Sequence) : IComparable<DeliveryKey>
    {
        public int CompareTo(DeliveryKey other)
        {
            var cmp = DeliveryTickMs.CompareTo(other.DeliveryTickMs);
            return cmp != 0 ? cmp : Sequence.CompareTo(other.Sequence);
        }
    }
}
