using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Queue;

namespace TixFlow.WaitingRoom.Core.Qpid;

/// <summary>
/// Per-node QPID weight table maintaining the minimum <see cref="QueueWeight"/> of the local
/// queue (<see cref="SelfId"/>) and of each direct spanning-tree neighbor's branch
/// (Koopmans 2024, Sec. 3.3.1 &amp; 4.7.2). Also tracks the last weight sent to each neighbor
/// to implement lazy updating.
/// </summary>
public sealed class QpidWeightTable
{
    private readonly Dictionary<NodeId, QueueWeight?> _weights = new();
    private readonly Dictionary<NodeId, SentState> _lastSent = new();
    private readonly HashSet<NodeId> _receivedNeighbors = [];

    public QpidWeightTable(NodeId selfId)
    {
        SelfId = selfId;
        _weights[selfId] = null;
    }

    public NodeId SelfId { get; }

    public QueueWeight? SelfWeight => _weights[SelfId];

    public int NeighborCount => _weights.Count - 1;

    public bool HasNeighbor(NodeId nodeId) => nodeId != SelfId && _weights.ContainsKey(nodeId);

    /// <summary>
    /// Returns direct spanning-tree neighbors in deterministic ascending <see cref="NodeId"/> order.
    /// </summary>
    public IReadOnlyList<NodeId> GetOrderedNeighbors()
    {
        var neighbors = new List<NodeId>(_weights.Count - 1);
        foreach (var nodeId in _weights.Keys)
        {
            if (nodeId != SelfId)
            {
                neighbors.Add(nodeId);
            }
        }

        neighbors.Sort();
        return neighbors;
    }

    public void AddNeighbor(NodeId neighbor, bool markReceived = false)
    {
        if (neighbor == SelfId)
        {
            throw new ArgumentException("Cannot add self as a spanning-tree neighbor.", nameof(neighbor));
        }

        if (_weights.TryAdd(neighbor, null))
        {
            _lastSent[neighbor] = new SentState(HasSent: false, Weight: null);
            if (markReceived)
            {
                _receivedNeighbors.Add(neighbor);
            }
        }
    }

    public bool RemoveNeighbor(NodeId neighbor)
    {
        if (neighbor == SelfId)
        {
            return false;
        }

        _lastSent.Remove(neighbor);
        _receivedNeighbors.Remove(neighbor);
        return _weights.Remove(neighbor);
    }

    public QueueWeight? GetWeight(NodeId entry)
    {
        if (!_weights.TryGetValue(entry, out var weight))
        {
            throw new KeyNotFoundException($"Node {entry} is not in node {SelfId}'s weight table.");
        }

        return weight;
    }

    public bool SetSelfWeight(QueueWeight? newWeight)
    {
        var previous = _weights[SelfId];
        if (Nullable.Equals(previous, newWeight))
        {
            return false;
        }

        _weights[SelfId] = newWeight;
        return true;
    }

    public bool SetNeighborWeight(NodeId neighbor, QueueWeight? newWeight)
    {
        if (!HasNeighbor(neighbor))
        {
            return false;
        }

        _receivedNeighbors.Add(neighbor);
        var previous = _weights[neighbor];
        if (Nullable.Equals(previous, newWeight))
        {
            return false;
        }

        _weights[neighbor] = newWeight;
        return true;
    }

    public bool HasReceivedAllNeighbors()
    {
        foreach (var nodeId in _weights.Keys)
        {
            if (nodeId != SelfId && !_receivedNeighbors.Contains(nodeId))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Computes the minimum weight across <see cref="SelfId"/> and all neighbors EXCEPT
    /// <paramref name="excludedNeighbor"/>. This is the branch minimum reported to
    /// <paramref name="excludedNeighbor"/> in QPID <c>update</c> and <c>findRoot</c> messages.
    /// </summary>
    public QueueWeight? GetMinWeightExcluding(NodeId excludedNeighbor)
    {
        QueueWeight? best = null;
        foreach (var (nodeId, weight) in _weights)
        {
            if (nodeId == excludedNeighbor)
            {
                continue;
            }

            best = QueueWeight.MinNullable(best, weight);
        }

        return best;
    }

    /// <summary>
    /// Returns the entry (self or neighbor) currently holding the globally smallest non-empty
    /// weight known to this node, or <c>(SelfId, null)</c> if every entry is empty.
    /// </summary>
    public (NodeId Holder, QueueWeight? Weight) GetGlobalMinEntry()
    {
        var bestHolder = SelfId;
        var bestWeight = _weights[SelfId];

        foreach (var nodeId in GetOrderedNeighbors())
        {
            var candidate = _weights[nodeId];
            if (QueueWeight.CompareNullable(candidate, bestWeight) < 0)
            {
                bestHolder = nodeId;
                bestWeight = candidate;
            }
        }

        return (bestHolder, bestWeight);
    }

    public bool NeedsSendUpdate(NodeId neighbor, QueueWeight? currentBranchWeight, bool forceInitialEmpty = false)
    {
        if (!HasNeighbor(neighbor))
        {
            return false;
        }

        var sent = _lastSent[neighbor];
        if (!sent.HasSent)
        {
            return forceInitialEmpty || currentBranchWeight is not null;
        }

        return !Nullable.Equals(sent.Weight, currentBranchWeight);
    }

    public void RecordSentWeight(NodeId neighbor, QueueWeight? weight)
    {
        if (HasNeighbor(neighbor))
        {
            _lastSent[neighbor] = new SentState(HasSent: true, Weight: weight);
        }
    }

    public void ResetSentState(NodeId neighbor)
    {
        if (HasNeighbor(neighbor))
        {
            _lastSent[neighbor] = new SentState(HasSent: false, Weight: null);
        }
    }

    private readonly record struct SentState(bool HasSent, QueueWeight? Weight);
}
