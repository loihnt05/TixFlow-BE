using TixFlow.WaitingRoom.Core.Primitives;

namespace TixFlow.WaitingRoom.Core.Membership;

/// <summary>
/// Canonical undirected edge between two cluster nodes (<see cref="Lower"/> &lt; <see cref="Higher"/>).
/// </summary>
public readonly record struct SpanningTreeEdge : IComparable<SpanningTreeEdge>
{
    public SpanningTreeEdge(NodeId a, NodeId b)
    {
        if (a == b)
        {
            throw new ArgumentException("Spanning tree edge cannot be a self-loop.", nameof(b));
        }

        if (a < b)
        {
            Lower = a;
            Higher = b;
        }
        else
        {
            Lower = b;
            Higher = a;
        }
    }

    public NodeId Lower { get; }

    public NodeId Higher { get; }

    public bool Connects(NodeId nodeId) => Lower == nodeId || Higher == nodeId;

    public NodeId OtherEnd(NodeId nodeId)
    {
        if (Lower == nodeId)
        {
            return Higher;
        }

        if (Higher == nodeId)
        {
            return Lower;
        }

        throw new ArgumentException($"Node {nodeId} is not an endpoint of edge ({Lower}, {Higher}).", nameof(nodeId));
    }

    public int CompareTo(SpanningTreeEdge other)
    {
        var lowerComparison = Lower.CompareTo(other.Lower);
        return lowerComparison != 0 ? lowerComparison : Higher.CompareTo(other.Higher);
    }

    public static bool operator <(SpanningTreeEdge left, SpanningTreeEdge right) => left.CompareTo(right) < 0;

    public static bool operator <=(SpanningTreeEdge left, SpanningTreeEdge right) => left.CompareTo(right) <= 0;

    public static bool operator >(SpanningTreeEdge left, SpanningTreeEdge right) => left.CompareTo(right) > 0;

    public static bool operator >=(SpanningTreeEdge left, SpanningTreeEdge right) => left.CompareTo(right) >= 0;

    public override string ToString() => $"({Lower}-{Higher})";
}

/// <summary>
/// Versioned undirected spanning tree connecting all DVWR nodes (Koopmans 2024, Sec. 4.7.1).
/// Node additions and removals deterministically reconnect disconnected spanning-tree
/// components using a lowest-degree / lowest-ID balanced heuristic.
/// </summary>
public sealed partial class SpanningTree
{
    private readonly NodeId[] _nodes;
    private readonly SpanningTreeEdge[] _edges;

    public SpanningTree(ulong iterationNumber, IEnumerable<NodeId> nodes, IEnumerable<SpanningTreeEdge> edges)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(edges);

        IterationNumber = iterationNumber;
        _nodes = nodes.Distinct().OrderBy(n => n).ToArray();
        _edges = edges.Distinct().OrderBy(e => e).ToArray();
    }

    public ulong IterationNumber { get; }

    public IReadOnlyList<NodeId> Nodes => _nodes;

    public IReadOnlyList<SpanningTreeEdge> Edges => _edges;

    public static SpanningTree CreateSingleNode(NodeId rootNode, ulong iterationNumber = 0UL)
        => new(iterationNumber, [rootNode], []);

    public bool ContainsNode(NodeId nodeId) => Array.BinarySearch(_nodes, nodeId) >= 0;

    public IReadOnlyList<NodeId> GetNeighbors(NodeId nodeId)
    {
        var neighbors = new List<NodeId>();
        foreach (var edge in _edges)
        {
            if (edge.Connects(nodeId))
            {
                neighbors.Add(edge.OtherEnd(nodeId));
            }
        }

        neighbors.Sort();
        return neighbors;
    }

    /// <summary>
    /// Deterministically adds a single node to the spanning tree (Koopmans Sec. 4.7.1):
    /// adds the node with 0 edges and reconnects components with a single balanced edge.
    /// </summary>
    public SpanningTree AddNode(NodeId newNode)
    {
        if (ContainsNode(newNode))
        {
            return this;
        }

        var nextNodes = new List<NodeId>(_nodes.Length + 1);
        nextNodes.AddRange(_nodes);
        nextNodes.Add(newNode);

        var nextEdges = new List<SpanningTreeEdge>(_edges);
        ReconnectComponentsDeterministically(nextNodes, nextEdges);
        return new SpanningTree(checked(IterationNumber + 1UL), nextNodes, nextEdges);
    }

    /// <summary>
    /// Deterministically removes a single node and all incident edges, then reconnects
    /// the resulting disconnected spanning-tree components (Koopmans Sec. 4.7.1).
    /// </summary>
    public SpanningTree RemoveNode(NodeId removedNode)
    {
        if (!ContainsNode(removedNode))
        {
            return this;
        }

        var nextNodes = _nodes.Where(n => n != removedNode).ToList();
        var nextEdges = _edges.Where(e => !e.Connects(removedNode)).ToList();

        if (nextNodes.Count > 1)
        {
            ReconnectComponentsDeterministically(nextNodes, nextEdges);
        }

        return new SpanningTree(checked(IterationNumber + 1UL), nextNodes, nextEdges);
    }

    private static void ReconnectComponentsDeterministically(
        List<NodeId> nodes,
        List<SpanningTreeEdge> edges)
    {
        nodes.Sort();
        if (nodes.Count <= 1)
        {
            return;
        }

        while (true)
        {
            var components = FindConnectedComponents(nodes, edges);
            if (components.Count <= 1)
            {
                return;
            }

            // Deterministically connect the two components with smallest minimum NodeId,
            // preferring the lowest-ID node with degree < PreferredMaxDegree (3) so incremental
            // joins form a balanced O(log N)-diameter tree rather than a worst-case path graph.
            var degrees = ComputeDegrees(nodes, edges);
            var repA = SelectRepresentative(components[0], degrees);
            var repB = SelectRepresentative(components[1], degrees);
            edges.Add(new SpanningTreeEdge(repA, repB));
        }
    }

    private static List<List<NodeId>> FindConnectedComponents(
        List<NodeId> sortedNodes,
        List<SpanningTreeEdge> edges)
    {
        var adjacency = new Dictionary<NodeId, List<NodeId>>(sortedNodes.Count);
        foreach (var node in sortedNodes)
        {
            adjacency[node] = [];
        }

        foreach (var edge in edges)
        {
            adjacency[edge.Lower].Add(edge.Higher);
            adjacency[edge.Higher].Add(edge.Lower);
        }

        var visited = new HashSet<NodeId>();
        var components = new List<List<NodeId>>();

        foreach (var start in sortedNodes)
        {
            if (!visited.Add(start))
            {
                continue;
            }

            var component = new List<NodeId>();
            var queue = new Queue<NodeId>();
            queue.Enqueue(start);

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                component.Add(current);
                foreach (var neighbor in adjacency[current])
                {
                    if (visited.Add(neighbor))
                    {
                        queue.Enqueue(neighbor);
                    }
                }
            }

            component.Sort();
            components.Add(component);
        }

        components.Sort((a, b) => a[0].CompareTo(b[0]));
        return components;
    }

    private static Dictionary<NodeId, int> ComputeDegrees(
        List<NodeId> nodes,
        List<SpanningTreeEdge> edges)
    {
        var degrees = new Dictionary<NodeId, int>(nodes.Count);
        foreach (var node in nodes)
        {
            degrees[node] = 0;
        }

        foreach (var edge in edges)
        {
            degrees[edge.Lower]++;
            degrees[edge.Higher]++;
        }

        return degrees;
    }

    private const int PreferredMaxDegree = 3;

    private static NodeId SelectRepresentative(List<NodeId> sortedComponent, Dictionary<NodeId, int> degrees)
    {
        // Prefer the lowest-NodeId vertex that still has room below PreferredMaxDegree
        // (produces a compact breadth-first ternary tree of diameter O(log N) instead of a line).
        for (var i = 0; i < sortedComponent.Count; i++)
        {
            var candidate = sortedComponent[i];
            if (degrees[candidate] < PreferredMaxDegree)
            {
                return candidate;
            }
        }

        // Fallback if all nodes already reached PreferredMaxDegree: pick lowest degree (tie-break lowest NodeId).
        var best = sortedComponent[0];
        var bestDegree = degrees[best];

        for (var i = 1; i < sortedComponent.Count; i++)
        {
            var candidate = sortedComponent[i];
            var candidateDegree = degrees[candidate];
            if (candidateDegree < bestDegree)
            {
                best = candidate;
                bestDegree = candidateDegree;
            }
        }

        return best;
    }
}
