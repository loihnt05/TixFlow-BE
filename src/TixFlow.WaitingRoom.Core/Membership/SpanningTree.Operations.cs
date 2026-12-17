using TixFlow.WaitingRoom.Core.Primitives;

namespace TixFlow.WaitingRoom.Core.Membership;

public sealed partial class SpanningTree
{
    /// <summary>
    /// Deterministically reconstructs a spanning tree from scratch by sorting all active
    /// node IDs ascending and adding each node in sorted order (Koopmans 2024, Sec. 4.7.4).
    /// Guarantees every node resolving a conflicting concurrent update converges on the exact same tree.
    /// </summary>
    public static SpanningTree ReconstructFromScratch(IEnumerable<NodeId> activeNodes, ulong iterationNumber)
    {
        ArgumentNullException.ThrowIfNull(activeNodes);

        var sorted = activeNodes.Distinct().OrderBy(n => n).ToArray();
        if (sorted.Length == 0)
        {
            return new SpanningTree(iterationNumber, [], []);
        }

        var tree = CreateSingleNode(sorted[0], iterationNumber: 0UL);
        for (var i = 1; i < sorted.Length; i++)
        {
            tree = tree.AddNode(sorted[i]);
        }

        return new SpanningTree(iterationNumber, tree.Nodes, tree.Edges);
    }

    /// <summary>
    /// Returns the immediate spanning-tree neighbor on the unique path from <paramref name="from"/>
    /// to <paramref name="target"/>, or <paramref name="from"/> when <paramref name="from"/> == <paramref name="target"/>.
    /// Used in Koopmans Sec. 4.7.3 to elect the parent toward the lowest-ID node when all queues are empty.
    /// </summary>
    public NodeId GetNextHopToward(NodeId from, NodeId target)
    {
        if (!ContainsNode(from))
        {
            throw new ArgumentException($"Source node {from} is not in the spanning tree.", nameof(from));
        }

        if (!ContainsNode(target))
        {
            throw new ArgumentException($"Target node {target} is not in the spanning tree.", nameof(target));
        }

        if (from == target)
        {
            return from;
        }

        // BFS backwards from target to from so parent[from] is directly the next hop toward target.
        var parentTowardTarget = new Dictionary<NodeId, NodeId> { [target] = target };
        var queue = new Queue<NodeId>();
        queue.Enqueue(target);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current == from)
            {
                return parentTowardTarget[from];
            }

            foreach (var neighbor in GetNeighbors(current))
            {
                if (parentTowardTarget.TryAdd(neighbor, current))
                {
                    queue.Enqueue(neighbor);
                }
            }
        }

        throw new InvalidOperationException(
            $"Spanning tree is disconnected: no path found from {from} to {target}.");
    }

    /// <summary>
    /// Verifies Koopmans Sec. 5.1 Invariant 1: connected and acyclic (<c>|E| = |V| - 1</c>).
    /// </summary>
    public bool IsValidSpanningTree()
    {
        if (_nodes.Length == 0)
        {
            return _edges.Length == 0;
        }

        if (_edges.Length != _nodes.Length - 1)
        {
            return false;
        }

        foreach (var edge in _edges)
        {
            if (!ContainsNode(edge.Lower) || !ContainsNode(edge.Higher))
            {
                return false;
            }
        }

        var visited = new HashSet<NodeId> { _nodes[0] };
        var queue = new Queue<NodeId>();
        queue.Enqueue(_nodes[0]);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var neighbor in GetNeighbors(current))
            {
                if (visited.Add(neighbor))
                {
                    queue.Enqueue(neighbor);
                }
            }
        }

        return visited.Count == _nodes.Length;
    }

    /// <summary>
    /// Compares two trees by exact node set and edge set (ignoring <see cref="IterationNumber"/>).
    /// </summary>
    public bool HasSameTopology(SpanningTree? other)
    {
        if (other is null)
        {
            return false;
        }

        if (_nodes.Length != other._nodes.Length || _edges.Length != other._edges.Length)
        {
            return false;
        }

        for (var i = 0; i < _nodes.Length; i++)
        {
            if (_nodes[i] != other._nodes[i])
            {
                return false;
            }
        }

        for (var i = 0; i < _edges.Length; i++)
        {
            if (_edges[i] != other._edges[i])
            {
                return false;
            }
        }

        return true;
    }
}
