using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Qpid;

namespace TixFlow.WaitingRoom.Core.Membership;

public sealed record MembershipInvariantReport(
    bool IsValid,
    ulong? AgreedIteration,
    NodeId? UniqueRootId,
    IReadOnlyList<string> Violations);

/// <summary>
/// Verifies all three membership-change correctness invariants from Koopmans (2024, Sec. 4.7 &amp; 5.1):
/// 1. The QPID spanning tree remains a valid spanning tree (connected, acyclic).
/// 2. There is at most one QPID root (and exactly one root with Eq. 1 weight tables when quiescent).
/// 3. All live nodes converge on the exact same spanning tree iteration, member list, and edges.
/// </summary>
public static class MembershipInvariantChecker
{
    public static MembershipInvariantReport CheckAllInvariants(
        IReadOnlyDictionary<NodeId, MembershipEngine> memberships,
        IReadOnlyDictionary<NodeId, QpidNodeEngine> qpids)
    {
        ArgumentNullException.ThrowIfNull(memberships);
        ArgumentNullException.ThrowIfNull(qpids);

        if (memberships.Count == 0)
        {
            return new MembershipInvariantReport(true, null, null, []);
        }

        var violations = new List<string>();
        var orderedNodeIds = memberships.Keys.OrderBy(n => n).ToList();
        var referenceNode = orderedNodeIds[0];
        var referenceTree = memberships[referenceNode].CurrentTree;

        // Invariant 1 & 3: Every live node is initialized, holds a valid spanning tree containing
        // exactly the live node set, and agrees on identical iteration and topology.
        foreach (var nodeId in orderedNodeIds)
        {
            var engine = memberships[nodeId];
            if (!engine.IsInitialized)
            {
                violations.Add($"Node {nodeId} is not initialized.");
                continue;
            }

            if (engine.IsWaitingForParentElection)
            {
                violations.Add($"Node {nodeId} is still waiting for QPID parent election when quiescent.");
            }

            if (!engine.CurrentTree.IsValidSpanningTree())
            {
                violations.Add($"Node {nodeId} does not hold a valid spanning tree (Invariant 1).");
            }

            if (engine.CurrentTree.IterationNumber != referenceTree.IterationNumber)
            {
                violations.Add(
                    $"Node {nodeId} tree iteration ({engine.CurrentTree.IterationNumber}) differs from node {referenceNode} ({referenceTree.IterationNumber}) (Invariant 3).");
            }

            if (!engine.CurrentTree.HasSameTopology(referenceTree))
            {
                violations.Add(
                    $"Node {nodeId} spanning tree topology differs from node {referenceNode} (Invariant 3).");
            }

            if (!engine.CurrentTree.Nodes.SequenceEqual(orderedNodeIds))
            {
                violations.Add($"Node {nodeId} member list does not match the live cluster set (Invariant 3).");
            }
        }

        // Invariant 2: QPID quiescent invariants (exactly 1 root, cycle-free parents, Eq. 1 weight tables, global min at root)
        var qpidReport = QpidInvariantChecker.CheckQuiescentInvariants(qpids);
        if (!qpidReport.IsValid)
        {
            violations.AddRange(qpidReport.Violations);
        }

        return new MembershipInvariantReport(
            IsValid: violations.Count == 0,
            AgreedIteration: referenceTree.IterationNumber,
            UniqueRootId: qpidReport.RootNodeId,
            Violations: violations);
    }
}
