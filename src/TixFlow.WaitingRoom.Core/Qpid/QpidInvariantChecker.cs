using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Queue;

namespace TixFlow.WaitingRoom.Core.Qpid;

public sealed record QpidInvariantReport(
    bool IsValid,
    int RootCount,
    NodeId? RootNodeId,
    IReadOnlyList<string> Violations)
{
    public static QpidInvariantReport Valid(int rootCount, NodeId? rootNodeId)
        => new(true, rootCount, rootNodeId, []);
}

/// <summary>
/// Verifies QPID safety invariants required by Koopmans (2024, Sec. 6.1.3) and Bajpai et al.
/// (2008, Chapter 5, Equation 1):
/// 1. At every moment, there is at most one QPID root (<c>RootCount &lt;= 1</c>).
/// 2. When quiescent (no in-flight QPID messages), there is exactly one root, parent pointers
///    form a cycle-free rooted tree converging on that root, every node's weight table entry for
///    neighbor <c>v</c> equals the true minimum weight of <c>v</c>'s spanning-tree component, and
///    the root holds the global minimum weight across the entire network.
/// </summary>
public static class QpidInvariantChecker
{
    public static QpidInvariantReport CheckAtMostOneRoot(IReadOnlyDictionary<NodeId, QpidNodeEngine> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);

        var roots = new List<NodeId>();
        foreach (var (nodeId, engine) in nodes)
        {
            if (engine.IsRoot)
            {
                roots.Add(nodeId);
            }
        }

        if (roots.Count > 1)
        {
            roots.Sort();
            return new QpidInvariantReport(
                IsValid: false,
                RootCount: roots.Count,
                RootNodeId: roots[0],
                Violations: [$"Multiple QPID roots detected simultaneously: {string.Join(", ", roots)}."]);
        }

        return QpidInvariantReport.Valid(roots.Count, roots.Count == 1 ? roots[0] : null);
    }

    public static QpidInvariantReport CheckQuiescentInvariants(IReadOnlyDictionary<NodeId, QpidNodeEngine> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);

        if (nodes.Count == 0)
        {
            return QpidInvariantReport.Valid(0, null);
        }

        var violations = new List<string>();

        // 1. Exactly one root when quiescent
        var roots = new List<NodeId>();
        foreach (var (nodeId, engine) in nodes)
        {
            if (engine.IsRoot)
            {
                roots.Add(nodeId);
            }
        }

        roots.Sort();
        if (roots.Count != 1)
        {
            violations.Add($"Expected exactly 1 QPID root when quiescent, found {roots.Count}.");
        }

        var rootId = roots.Count == 1 ? roots[0] : (NodeId?)null;

        // 2. Symmetry of spanning-tree neighbor edges & self-weight accuracy
        foreach (var (nodeId, engine) in nodes)
        {
            var actualSelfMin = engine.LocalQueue.PeekMinWeight();
            if (!Nullable.Equals(engine.WeightTable.SelfWeight, actualSelfMin))
            {
                violations.Add(
                    $"Node {nodeId} WeightTable[self]={engine.WeightTable.SelfWeight} does not match LocalQueue min={actualSelfMin}.");
            }

            foreach (var neighbor in engine.WeightTable.GetOrderedNeighbors())
            {
                if (!nodes.TryGetValue(neighbor, out var neighborEngine)
                    || !neighborEngine.WeightTable.HasNeighbor(nodeId))
                {
                    violations.Add($"Asymmetric spanning tree edge between {nodeId} and {neighbor}.");
                }
            }
        }

        // 3. Every node follows parent pointers without cycles to the single root
        if (rootId.HasValue)
        {
            foreach (var (nodeId, _) in nodes)
            {
                var visited = new HashSet<NodeId>();
                var current = nodeId;
                while (true)
                {
                    if (!visited.Add(current))
                    {
                        violations.Add($"Cycle detected in QPID parent pointers starting at node {nodeId}.");
                        break;
                    }

                    var parent = nodes[current].Parent;
                    if (!parent.HasValue)
                    {
                        violations.Add($"Node {current} has null parent when network is quiescent.");
                        break;
                    }

                    if (parent.Value == current)
                    {
                        if (current != rootId.Value)
                        {
                            violations.Add($"Node {nodeId} reached root {current} instead of unique root {rootId.Value}.");
                        }

                        break;
                    }

                    if (!nodes.ContainsKey(parent.Value))
                    {
                        violations.Add($"Node {current} points to unknown parent {parent.Value}.");
                        break;
                    }

                    current = parent.Value;
                }
            }
        }

        // 4. QPID Node Invariant (Eq. 1): each neighbor entry equals true minimum of that branch
        foreach (var (nodeId, engine) in nodes)
        {
            foreach (var neighbor in engine.WeightTable.GetOrderedNeighbors())
            {
                var recordedWeight = engine.WeightTable.GetWeight(neighbor);
                var expectedBranchMin = ComputeSubtreeMin(nodes, startNode: neighbor, blockedNode: nodeId);
                if (!Nullable.Equals(recordedWeight, expectedBranchMin))
                {
                    violations.Add(
                        $"QPID Eq.1 violation at node {nodeId} for neighbor {neighbor}: recorded={recordedWeight}, expected={expectedBranchMin}.");
                }
            }
        }

        // 5. Root holds the global minimum weight across the entire network
        if (rootId.HasValue)
        {
            QueueWeight? globalMin = null;
            foreach (var engine in nodes.Values)
            {
                globalMin = QueueWeight.MinNullable(globalMin, engine.LocalQueue.PeekMinWeight());
            }

            var rootMin = nodes[rootId.Value].LocalQueue.PeekMinWeight();
            if (!Nullable.Equals(rootMin, globalMin))
            {
                violations.Add(
                    $"Root node {rootId.Value} min weight ({rootMin}) does not equal global minimum ({globalMin}).");
            }
        }

        return new QpidInvariantReport(violations.Count == 0, roots.Count, rootId, violations);
    }

    private static QueueWeight? ComputeSubtreeMin(
        IReadOnlyDictionary<NodeId, QpidNodeEngine> nodes,
        NodeId startNode,
        NodeId blockedNode)
    {
        QueueWeight? min = null;
        var visited = new HashSet<NodeId> { blockedNode };
        var queue = new Queue<NodeId>();

        if (visited.Add(startNode))
        {
            queue.Enqueue(startNode);
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!nodes.TryGetValue(current, out var engine))
            {
                continue;
            }

            min = QueueWeight.MinNullable(min, engine.LocalQueue.PeekMinWeight());
            foreach (var neighbor in engine.WeightTable.GetOrderedNeighbors())
            {
                if (visited.Add(neighbor))
                {
                    queue.Enqueue(neighbor);
                }
            }
        }

        return min;
    }
}
