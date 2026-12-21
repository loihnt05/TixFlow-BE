using TixFlow.WaitingRoom.Core.Eviction;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Qpid;
using TixFlow.WaitingRoom.Core.Runtime;

namespace TixFlow.WaitingRoom.Core.Membership;

/// <summary>
/// Manages dynamic cluster membership changes (node joins, SWIM-detected crashes, spanning-tree
/// updates, QPID parent re-election, and deterministic sorted-ID conflict reconstruction)
/// without stopping the waiting room queue (Koopmans 2024, Sec. 4.4, 4.7 &amp; 5.1).
/// </summary>
public sealed class MembershipEngine
{
    private readonly QpidNodeEngine _qpid;
    private readonly SwimFaultDetector _swim;
    private readonly TagEvictionEngine? _tag;
    private readonly INodeTransport _transport;
    private readonly Dictionary<NodeId, QpidUpdateMessage> _earlyNeighborUpdates = new();
    private readonly HashSet<NodeId> _removedNodes = [];

    private bool _isInitialized;
    private bool _waitingForParentElection;
    private bool _needsFindRootOnElection;

    public MembershipEngine(
        QpidNodeEngine qpid,
        SwimFaultDetector swim,
        INodeTransport transport,
        TagEvictionEngine? tag = null)
    {
        ArgumentNullException.ThrowIfNull(qpid);
        ArgumentNullException.ThrowIfNull(swim);
        ArgumentNullException.ThrowIfNull(transport);

        _qpid = qpid;
        _swim = swim;
        _transport = transport;
        _tag = tag;
        CurrentTree = SpanningTree.CreateSingleNode(qpid.SelfId, iterationNumber: 0UL);

        _qpid.NeighborWeightUpdated += OnNeighborWeightUpdated;
    }

    public NodeId SelfId => _qpid.SelfId;

    public SpanningTree CurrentTree { get; private set; }

    public bool IsInitialized => _isInitialized;

    public bool IsWaitingForParentElection => _waitingForParentElection;

    public int ConflictRebuildCount { get; private set; }

    /// <summary>
    /// Bootstraps the first node in a new DVWR network (Koopmans Sec. 4.4).
    /// </summary>
    public void InitializeAsBootstrapNode()
    {
        CurrentTree = SpanningTree.CreateSingleNode(SelfId, iterationNumber: 0UL);
        _isInitialized = true;
        _waitingForParentElection = false;
        _needsFindRootOnElection = false;
        _qpid.InitializeAsSingleRoot();
        _swim.SyncMembers(CurrentTree.Nodes);
    }

    /// <summary>
    /// Sends a join request from a newly started node to an existing cluster peer (Koopmans Sec. 4.4).
    /// </summary>
    public void RequestJoinCluster(NodeId bootstrapPeer)
    {
        if (bootstrapPeer == SelfId)
        {
            throw new ArgumentException("A node cannot send a join request to itself.", nameof(bootstrapPeer));
        }

        _transport.Send(SelfId, bootstrapPeer, new MembershipJoinRequestMessage(SelfId));
    }

    /// <summary>
    /// Initiates a membership addition on this node and broadcasts the updated spanning tree.
    /// </summary>
    public SpanningTree InitiateAddNode(NodeId joiningNode)
    {
        if (!_isInitialized)
        {
            throw new InvalidOperationException($"Node {SelfId} must be initialized before adding peers.");
        }

        if (CurrentTree.ContainsNode(joiningNode))
        {
            return CurrentTree;
        }

        _removedNodes.Remove(joiningNode);
        var updatedTree = CurrentTree.AddNode(joiningNode);
        ApplyTreeLocally(updatedTree, MembershipChangeKind.Add, joiningNode);
        BroadcastTree(updatedTree, MembershipChangeKind.Add, joiningNode);
        return updatedTree;
    }

    /// <summary>
    /// Initiates a membership removal (e.g., triggered by SWIM timeout) and broadcasts the new tree.
    /// </summary>
    public SpanningTree InitiateRemoveNode(NodeId faultyNode)
    {
        if (!_isInitialized || faultyNode == SelfId || !CurrentTree.ContainsNode(faultyNode))
        {
            return CurrentTree;
        }

        _removedNodes.Add(faultyNode);
        var updatedTree = CurrentTree.RemoveNode(faultyNode);
        ApplyTreeLocally(updatedTree, MembershipChangeKind.Remove, faultyNode);
        BroadcastTree(updatedTree, MembershipChangeKind.Remove, faultyNode);
        return updatedTree;
    }

    /// <summary>
    /// Checks SWIM probe timeouts and triggers membership removal for every faulty peer detected.
    /// </summary>
    public IReadOnlyList<NodeId> ProcessSwimTimeouts()
    {
        var faulty = _swim.DetectTimedOutPeers();
        foreach (var deadNode in faulty)
        {
            InitiateRemoveNode(deadNode);
        }

        return faulty;
    }

    /// <summary>
    /// Handles an incoming QPID <see cref="QpidUpdateMessage"/>, stashing early updates that arrive
    /// from an upcoming neighbor before the corresponding <see cref="MembershipTreeUpdateMessage"/>
    /// (Koopmans Sec. 4.7.2, p. 23).
    /// </summary>
    public void RouteQpidUpdate(QpidUpdateMessage update)
    {
        ArgumentNullException.ThrowIfNull(update);

        if (!_qpid.WeightTable.HasNeighbor(update.Sender))
        {
            if (!_removedNodes.Contains(update.Sender))
            {
                if (!_earlyNeighborUpdates.TryGetValue(update.Sender, out var existing)
                    || update.SequenceNumber > existing.SequenceNumber)
                {
                    _earlyNeighborUpdates[update.Sender] = update;
                }
            }

            return;
        }

        _qpid.HandleUpdate(update);
    }

    public void HandleMessage(INodeMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        switch (message)
        {
            case MembershipJoinRequestMessage joinRequest:
                HandleJoinRequest(joinRequest);
                break;
            case MembershipTreeUpdateMessage treeUpdate:
                HandleTreeUpdate(treeUpdate);
                break;
            default:
                throw new NotSupportedException($"Unsupported Membership message type '{message.GetType().Name}'.");
        }
    }

    public void HandleJoinRequest(MembershipJoinRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_isInitialized)
        {
            return;
        }

        if (CurrentTree.ContainsNode(request.JoiningNode))
        {
            // Joining node may have missed the initial broadcast; resend current tree directly.
            _transport.Send(
                SelfId,
                request.JoiningNode,
                new MembershipTreeUpdateMessage(SelfId, CurrentTree, MembershipChangeKind.Add, request.JoiningNode));
            return;
        }

        InitiateAddNode(request.JoiningNode);
    }

    public void HandleTreeUpdate(MembershipTreeUpdateMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var incoming = message.Tree;
        if (!incoming.ContainsNode(SelfId) || !incoming.IsValidSpanningTree())
        {
            return;
        }

        if (message.ChangeKind == MembershipChangeKind.Remove)
        {
            _removedNodes.Add(message.ChangedNode);
        }
        else if (message.ChangeKind == MembershipChangeKind.Add)
        {
            _removedNodes.Remove(message.ChangedNode);
        }

        // Uninitialized joining node adopts the first valid tree containing itself.
        if (!_isInitialized)
        {
            ApplyTreeLocally(incoming, message.ChangeKind, message.ChangedNode);
            return;
        }

        // Ignore older tree iterations (Koopmans Sec. 4.7.2).
        if (incoming.IterationNumber < CurrentTree.IterationNumber)
        {
            return;
        }

        // Same iteration number: either identical tree (ignore) or conflicting concurrent changes!
        if (incoming.IterationNumber == CurrentTree.IterationNumber)
        {
            if (CurrentTree.HasSameTopology(incoming))
            {
                return;
            }

            ResolveConflictingTreeChange(incoming);
            return;
        }

        // Strictly newer tree iteration: apply locally.
        ApplyTreeLocally(incoming, message.ChangeKind, message.ChangedNode);
    }

    private void ResolveConflictingTreeChange(SpanningTree conflictingTree)
    {
        // Koopmans Sec. 4.7.4: reconstruct deterministically from scratch by sorting the active
        // node list by NodeId and adding each node in sorted order to an empty spanning tree.
        var mergedNodes = new HashSet<NodeId>(CurrentTree.Nodes);
        foreach (var node in conflictingTree.Nodes)
        {
            mergedNodes.Add(node);
        }

        mergedNodes.ExceptWith(_removedNodes);
        mergedNodes.Add(SelfId);

        var nextIteration = checked(Math.Max(CurrentTree.IterationNumber, conflictingTree.IterationNumber) + 1UL);
        var rebuilt = SpanningTree.ReconstructFromScratch(mergedNodes, nextIteration);
        ConflictRebuildCount++;

        ApplyTreeLocally(rebuilt, MembershipChangeKind.ConflictRebuild, SelfId);
        BroadcastTree(rebuilt, MembershipChangeKind.ConflictRebuild, SelfId);
    }

    private void ApplyTreeLocally(
        SpanningTree newTree,
        MembershipChangeKind changeKind,
        NodeId changedNode)
    {
        var wasInitialized = _isInitialized;
        var oldNeighbors = wasInitialized
            ? new HashSet<NodeId>(_qpid.WeightTable.GetOrderedNeighbors())
            : new HashSet<NodeId>();
        var newNeighbors = new HashSet<NodeId>(newTree.GetNeighbors(SelfId));

        CurrentTree = newTree;
        _isInitialized = true;
        _tag?.ResetInFlightAggregation();
        _swim.SyncMembers(newTree.Nodes);

        var removedNeighbors = oldNeighbors.Where(n => !newNeighbors.Contains(n)).OrderBy(n => n).ToList();
        var addedNeighbors = newNeighbors.Where(n => !oldNeighbors.Contains(n)).OrderBy(n => n).ToList();

        foreach (var removed in removedNeighbors)
        {
            _qpid.RemoveNeighborForMembership(removed);
            _earlyNeighborUpdates.Remove(removed);
        }

        foreach (var added in addedNeighbors)
        {
            _qpid.WeightTable.AddNeighbor(added, markReceived: false);
        }

        // Discard QPID parent if any edge was removed or this node is newly joining (Koopmans Sec. 4.7.2).
        if (!wasInitialized || removedNeighbors.Count > 0)
        {
            _qpid.SetParentForMembership(null);
            _waitingForParentElection = true;
            _needsFindRootOnElection = removedNeighbors.Count > 0;
        }
        else if ((changeKind == MembershipChangeKind.Remove || changeKind == MembershipChangeKind.ConflictRebuild)
                 && _qpid.WeightTable.GetGlobalMinEntry().Weight is null)
        {
            // When all queues are empty and a remote root may have crashed without touching our edges,
            // align parent deterministically toward the lowest NodeId to guarantee a single root.
            var lowestNode = CurrentTree.Nodes[0];
            var nextHop = CurrentTree.GetNextHopToward(SelfId, lowestNode);
            _qpid.SetParentForMembership(nextHop);
        }

        // Replay any early updates that arrived from newly added neighbors before this tree update.
        foreach (var added in addedNeighbors)
        {
            if (_earlyNeighborUpdates.Remove(added, out var earlyUpdate))
            {
                _qpid.HandleUpdate(earlyUpdate);
            }
        }

        // If we are waiting to elect a parent and already have weights from all neighbors, elect now!
        if (_waitingForParentElection && _qpid.WeightTable.HasReceivedAllNeighbors())
        {
            ElectQpidParent();
        }

        // Send up-to-date branch weights to all neighbors (including empty weights for newly added edges).
        _qpid.PropagateUpdates(forceInitialEmpty: true);

        _ = changedNode;
    }

    private void OnNeighborWeightUpdated(NodeId _)
    {
        if (_waitingForParentElection && _qpid.WeightTable.HasReceivedAllNeighbors())
        {
            ElectQpidParent();
        }
    }

    private void ElectQpidParent()
    {
        _waitingForParentElection = false;
        var needsFindRoot = _needsFindRootOnElection;
        _needsFindRootOnElection = false;

        // Koopmans Sec. 4.7.3: pick smallest non-empty weight in weight table; if all empty,
        // point toward the node with the lowest NodeId in the spanning tree.
        var (bestHolder, bestWeight) = _qpid.WeightTable.GetGlobalMinEntry();
        NodeId electedParent;
        if (bestWeight is not null)
        {
            electedParent = bestHolder;
        }
        else
        {
            var lowestNode = CurrentTree.Nodes[0];
            electedParent = CurrentTree.GetNextHopToward(SelfId, lowestNode);
        }

        _qpid.SetParentForMembership(electedParent);

        if (needsFindRoot)
        {
            _qpid.TriggerFindRootAfterMembership();
        }

        // Final synchronization round of updates (Koopmans Sec. 4.7.3).
        _qpid.PropagateUpdates(forceInitialEmpty: true);
    }

    private void BroadcastTree(SpanningTree tree, MembershipChangeKind changeKind, NodeId changedNode)
    {
        var message = new MembershipTreeUpdateMessage(SelfId, tree, changeKind, changedNode);
        _transport.Broadcast(SelfId, tree.Nodes, message);
    }
}
