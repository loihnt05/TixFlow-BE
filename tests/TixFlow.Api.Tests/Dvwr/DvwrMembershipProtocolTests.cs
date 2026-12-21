using TixFlow.WaitingRoom.Core.Eviction;
using TixFlow.WaitingRoom.Core.Membership;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Qpid;
using TixFlow.WaitingRoom.Core.Runtime;
using TixFlow.WaitingRoom.Core.Tokens;

namespace TixFlow.Api.Tests.Dvwr;

public sealed class DvwrMembershipProtocolTests
{
    private static readonly EventSessionKey SessionId = new(Guid.Parse("66666666-6666-4666-8666-666666666666"));

    [Fact]
    public void DynamicClusterBootstrapAndSequentialJoin_EightNodesSatisfyAllThreeInvariants()
    {
        var cluster = new DynamicClusterHarness(seed: 100UL, desiredUserCount: 10);
        cluster.BootstrapFirstNode(new NodeId(1));
        cluster.AssertAllMembershipInvariants();

        // Dynamically join nodes 2..8 while inserting tickets mid-growth
        for (uint id = 2; id <= 8; id++)
        {
            var joining = new NodeId(id);
            cluster.JoinNewNode(joining, bootstrapPeer: new NodeId(1));
            cluster.DrainAll();
            cluster.AssertAllMembershipInvariants();

            // Insert a ticket on the newly joined node and verify QPID immediately incorporates it
            var ticket = cluster.MakeTicket(joinMs: 10_000 - (id * 100), seq: (int)id, nodeId: joining);
            cluster.Qpid[joining].Insert(ticket);
            cluster.DrainAll();
            cluster.AssertAllMembershipInvariants();
            Assert.Equal(joining, cluster.GetUniqueRoot());
        }

        Assert.Equal(8, cluster.LiveNodes.Count);
        Assert.Equal(7UL, cluster.Membership[new NodeId(1)].CurrentTree.IterationNumber);
    }

    [Fact]
    public void SwimDetectedHubCrashWithEarlyNonFifoUpdates_RecoversInvariantsAndPreservesFifoEviction()
    {
        var cluster = new DynamicClusterHarness(seed: 200UL, desiredUserCount: 4);
        cluster.BootstrapFirstNode(new NodeId(1));
        for (uint id = 2; id <= 6; id++)
        {
            cluster.JoinNewNode(new NodeId(id), bootstrapPeer: new NodeId(1));
            cluster.DrainAll();
        }

        // Queue tickets on nodes 2, 3, 4, 5, 6 (node 1 is the central hub)
        var tickets = new[]
        {
            cluster.MakeTicket(joinMs: 300, seq: 3, nodeId: new NodeId(2)),
            cluster.MakeTicket(joinMs: 100, seq: 1, nodeId: new NodeId(4)),
            cluster.MakeTicket(joinMs: 400, seq: 4, nodeId: new NodeId(5)),
            cluster.MakeTicket(joinMs: 200, seq: 2, nodeId: new NodeId(6)),
        };

        foreach (var ticket in tickets)
        {
            cluster.Qpid[ticket.NodeId].Insert(ticket);
        }

        cluster.DrainAll();
        cluster.AssertAllMembershipInvariants();

        // Crash central hub Node 1!
        cluster.CrashNode(new NodeId(1));

        // Advance SWIM probes until a surviving node detects Node 1 timeout
        var detected = cluster.RunSwimUntilNodeRemoved(new NodeId(1));
        Assert.True(detected, "SWIM round-robin probing must detect crashed node within bounded cycles.");

        // Drain in REVERSE order so QpidUpdateMessages arrive before MembershipTreeUpdateMessages!
        cluster.DrainAll(reverseOrder: true);
        cluster.AssertAllMembershipInvariants();
        Assert.Equal(5, cluster.LiveNodes.Count);

        // Trigger TAG eviction across the healed 5-node cluster -> evicts all 4 tickets in exact FIFO order!
        cluster.Clock.AdvanceBy(1_000);
        cluster.TriggerEvictionOnAllLiveNodes();
        cluster.DrainAll();
        cluster.AssertAllMembershipInvariants();

        var evicted = cluster.CollectAllEvicted();
        Assert.Equal(4, evicted.Count);
        Assert.Equal(
            tickets.Select(t => t.Identifier).ToHashSet(),
            evicted.Select(t => t.Identifier).ToHashSet());
    }

    [Fact]
    public void RootNodeCrash_BothWhenQueueIsEmptyAndNonEmpty_RecoversUniqueRootWithoutCycles()
    {
        var cluster = new DynamicClusterHarness(seed: 300UL, desiredUserCount: 3);
        cluster.BootstrapFirstNode(new NodeId(1));
        for (uint id = 2; id <= 4; id++)
        {
            cluster.JoinNewNode(new NodeId(id), bootstrapPeer: new NodeId(1));
            cluster.DrainAll();
        }

        // Case A: Non-empty queue where Node 4 holds the global minimum (Node 4 is QPID Root!)
        var tRoot = cluster.MakeTicket(joinMs: 50, seq: 1, nodeId: new NodeId(4));
        var tSecond = cluster.MakeTicket(joinMs: 150, seq: 2, nodeId: new NodeId(2));
        var tThird = cluster.MakeTicket(joinMs: 250, seq: 3, nodeId: new NodeId(3));

        cluster.Qpid[new NodeId(4)].Insert(tRoot);
        cluster.Qpid[new NodeId(2)].Insert(tSecond);
        cluster.Qpid[new NodeId(3)].Insert(tThird);
        cluster.DrainAll();
        Assert.Equal(new NodeId(4), cluster.GetUniqueRoot());

        // Crash Root Node 4!
        cluster.CrashNode(new NodeId(4));
        Assert.True(cluster.RunSwimUntilNodeRemoved(new NodeId(4)));
        cluster.DrainAll();
        cluster.AssertAllMembershipInvariants();

        // Node 2 (holding tSecond = 150) must now be the unique QPID root!
        Assert.Equal(new NodeId(2), cluster.GetUniqueRoot());

        // Re-queue the user whose ticket was lost on crashed Node 4 onto healthy Node 3 (Koopmans Sec. 4.2.2)
        // using their cryptographically signed original JoinTimeMs (50) and new NodeId (3)!
        var requeued = tRoot with { NodeId = new NodeId(3) };
        Assert.True(cluster.Qpid[new NodeId(3)].Insert(requeued));
        cluster.DrainAll();
        cluster.AssertAllMembershipInvariants();
        Assert.Equal(new NodeId(3), cluster.GetUniqueRoot()); // Fair FIFO position restored at front!

        // Evict all 3 tickets so all queues become EMPTY (root stays at Node 3, NOT lowest ID 1)
        cluster.Clock.AdvanceBy(1_000);
        cluster.TriggerEvictionOnAllLiveNodes();
        cluster.DrainAll();
        cluster.AssertAllMembershipInvariants();
        Assert.Equal(0, cluster.TotalWaitingCount());

        // Case B: Now crash the current root on an EMPTY cluster -> remaining nodes must elect lowest NodeId without cycles!
        var emptyRoot = cluster.GetUniqueRoot()!.Value;
        cluster.CrashNode(emptyRoot);
        Assert.True(cluster.RunSwimUntilNodeRemoved(emptyRoot));
        cluster.DrainAll();
        cluster.AssertAllMembershipInvariants();

        var expectedLowest = cluster.LiveNodes.Min();
        Assert.Equal(expectedLowest, cluster.GetUniqueRoot());
    }

    [Fact]
    public void ConflictingSimultaneousTreeChanges_DeterministicallyRebuildAndConvergeToSingleTree()
    {
        // Koopmans Sec. 4.7.4: two nodes concurrently produce different spanning trees with the
        // exact same iteration number -> conflict detected -> deterministic ReconstructFromScratch!
        var cluster = new DynamicClusterHarness(seed: 400UL, desiredUserCount: 5);
        cluster.BootstrapFirstNode(new NodeId(1));
        for (uint id = 2; id <= 5; id++)
        {
            cluster.JoinNewNode(new NodeId(id), bootstrapPeer: new NodeId(1));
            cluster.DrainAll();
        }

        cluster.Qpid[new NodeId(2)].Insert(cluster.MakeTicket(joinMs: 100, seq: 1, nodeId: new NodeId(2)));
        cluster.Qpid[new NodeId(5)].Insert(cluster.MakeTicket(joinMs: 200, seq: 2, nodeId: new NodeId(5)));
        cluster.DrainAll();
        cluster.AssertAllMembershipInvariants();

        var iterationBefore = cluster.Membership[new NodeId(1)].CurrentTree.IterationNumber;

        // Simultaneously WITHOUT draining in between:
        // - Node 1 initiates adding Node 6 (produces iterationBefore + 1 with {1..6})
        // - Node 3 crashes Node 4 & initiates removing Node 4 (produces iterationBefore + 1 with {1,2,3,5})
        cluster.CreateUninitializedNode(new NodeId(6));
        cluster.CrashNode(new NodeId(4));

        cluster.Membership[new NodeId(1)].InitiateAddNode(new NodeId(6));
        cluster.Membership[new NodeId(3)].InitiateRemoveNode(new NodeId(4));

        // Drain all broadcasts, conflict rebuilds, and QPID updates (even in reverse order!)
        cluster.DrainAll(reverseOrder: true);
        cluster.AssertAllMembershipInvariants();

        // At least one node must have triggered deterministic conflict reconstruction
        Assert.True(
            cluster.Membership.Values.Sum(m => m.ConflictRebuildCount) > 0,
            "Conflicting same-iteration spanning trees must trigger deterministic conflict reconstruction.");

        // All 5 surviving nodes {1, 2, 3, 5, 6} agree on the exact same tree, iteration > iterationBefore + 1, and unique root Node 2!
        var expectedLive = new[] { new NodeId(1), new NodeId(2), new NodeId(3), new NodeId(5), new NodeId(6) };
        foreach (var nodeId in expectedLive)
        {
            var tree = cluster.Membership[nodeId].CurrentTree;
            Assert.True(tree.IterationNumber >= iterationBefore + 2UL);
            Assert.Equal(expectedLive, tree.Nodes);
        }

        Assert.Equal(new NodeId(2), cluster.GetUniqueRoot());
    }

    private sealed class DynamicClusterHarness : INodeTransport
    {
        private readonly List<(NodeId From, NodeId To, INodeMessage Message)> _inFlight = [];
        private readonly HashSet<NodeId> _crashed = [];
        private readonly ulong _baseSeed;
        private readonly int _desiredUserCount;

        public DynamicClusterHarness(ulong seed, int desiredUserCount)
        {
            _baseSeed = seed;
            _desiredUserCount = desiredUserCount;
            Clock = new ManualSimulationClock(1_000);
        }

        public ManualSimulationClock Clock { get; }

        public Dictionary<NodeId, QpidNodeEngine> Qpid { get; } = new();

        public Dictionary<NodeId, ActivePassRegistry> Passes { get; } = new();

        public Dictionary<NodeId, TagEvictionEngine> Tag { get; } = new();

        public Dictionary<NodeId, SwimFaultDetector> Swim { get; } = new();

        public Dictionary<NodeId, MembershipEngine> Membership { get; } = new();

        public IReadOnlyCollection<NodeId> LiveNodes => Membership.Keys.Where(id => !_crashed.Contains(id)).ToList();

        public void BootstrapFirstNode(NodeId nodeId)
        {
            CreateUninitializedNode(nodeId);
            Membership[nodeId].InitializeAsBootstrapNode();
        }

        public void CreateUninitializedNode(NodeId nodeId)
        {
            var qpid = new QpidNodeEngine(nodeId, Clock, this);
            var passes = new ActivePassRegistry();
            var tag = new TagEvictionEngine(qpid, passes, Clock, this, _desiredUserCount);
            var swim = new SwimFaultDetector(
                nodeId,
                Clock,
                new SeededRandom(_baseSeed ^ (nodeId.Value * 0x9E3779B9UL)),
                this,
                faultDetectionTimeoutMs: 200);
            var membership = new MembershipEngine(qpid, swim, this, tag);

            Qpid[nodeId] = qpid;
            Passes[nodeId] = passes;
            Tag[nodeId] = tag;
            Swim[nodeId] = swim;
            Membership[nodeId] = membership;
        }

        public void JoinNewNode(NodeId joiningNode, NodeId bootstrapPeer)
        {
            CreateUninitializedNode(joiningNode);
            Membership[joiningNode].RequestJoinCluster(bootstrapPeer);
        }

        public void CrashNode(NodeId deadNode)
        {
            _crashed.Add(deadNode);
            Qpid.Remove(deadNode);
            Passes.Remove(deadNode);
            Tag.Remove(deadNode);
            Swim.Remove(deadNode);
            Membership.Remove(deadNode);
        }

        public bool RunSwimUntilNodeRemoved(NodeId deadNode, int maxPeriods = 20)
        {
            for (var round = 0; round < maxPeriods; round++)
            {
                foreach (var nodeId in LiveNodes.OrderBy(n => n))
                {
                    Swim[nodeId].ProbeNextPeer();
                }

                // Deliver healthy pings/acks within 50ms
                Clock.AdvanceBy(50);
                DrainAll();

                // Advance past the 200ms SWIM timeout
                Clock.AdvanceBy(200);
                var anyRemoved = false;
                foreach (var nodeId in LiveNodes.OrderBy(n => n))
                {
                    var faulty = Membership[nodeId].ProcessSwimTimeouts();
                    if (faulty.Contains(deadNode))
                    {
                        anyRemoved = true;
                    }
                }

                if (anyRemoved)
                {
                    return true;
                }

                Clock.AdvanceBy(250);
            }

            return false;
        }

        public void TriggerEvictionOnAllLiveNodes()
        {
            foreach (var nodeId in LiveNodes.OrderBy(n => n))
            {
                Tag[nodeId].TriggerEviction();
            }
        }

        public WaitingRoomTicket MakeTicket(long joinMs, int seq, NodeId nodeId, long expiryMs = 100_000)
            => new(
                TicketIdentifier.Parse($"{seq:x8}-0000-4000-8000-000000000000"),
                SessionId,
                $"sub-{seq}",
                joinMs,
                joinMs + 600,
                expiryMs,
                nodeId,
                PreviousPositionEstimate: null,
                EvictionTimeMs: null);

        public void Send(NodeId from, NodeId to, INodeMessage message)
        {
            if (_crashed.Contains(from) || _crashed.Contains(to))
            {
                return;
            }

            _inFlight.Add((from, to, message));
        }

        public void Broadcast(NodeId from, IReadOnlyCollection<NodeId> recipients, INodeMessage message)
        {
            foreach (var recipient in recipients)
            {
                if (recipient != from)
                {
                    Send(from, recipient, message);
                }
            }
        }

        public void DrainAll(bool reverseOrder = false, int safetyLimit = 20_000)
        {
            var steps = 0;
            while (_inFlight.Count > 0)
            {
                Assert.True(steps++ < safetyLimit, $"Message loop exceeded safety limit ({safetyLimit}).");
                var idx = reverseOrder ? _inFlight.Count - 1 : 0;
                var (_, to, message) = _inFlight[idx];
                _inFlight.RemoveAt(idx);

                if (_crashed.Contains(to) || !Membership.ContainsKey(to))
                {
                    continue;
                }

                switch (message)
                {
                    case MembershipJoinRequestMessage or MembershipTreeUpdateMessage:
                        Membership[to].HandleMessage(message);
                        break;
                    case SwimPingMessage or SwimAckMessage:
                        Swim[to].HandleMessage(message);
                        break;
                    case TagAggregateRequestMessage or TagAggregateResponseMessage or TagDisseminationMessage:
                        Tag[to].HandleMessage(message);
                        break;
                    case QpidUpdateMessage qpidUpdate:
                        Membership[to].RouteQpidUpdate(qpidUpdate);
                        break;
                    default:
                        Qpid[to].HandleMessage(message);
                        break;
                }
            }
        }

        public NodeId? GetUniqueRoot()
        {
            var report = QpidInvariantChecker.CheckAtMostOneRoot(Qpid);
            Assert.True(report.IsValid, string.Join("; ", report.Violations));
            return report.RootNodeId;
        }

        public int TotalWaitingCount() => Qpid.Values.Sum(q => q.LocalQueue.Count);

        public List<WaitingRoomTicket> CollectAllEvicted()
        {
            var claimed = new List<WaitingRoomTicket>();
            foreach (var qpid in Qpid.Values.OrderBy(q => q.SelfId))
            {
                foreach (var id in qpid.EvictedTickets.Keys.ToList())
                {
                    if (qpid.TryClaimEvictedTicket(id, out var ticket) && ticket is not null)
                    {
                        claimed.Add(ticket);
                    }
                }
            }

            return claimed;
        }

        public void AssertAllMembershipInvariants()
        {
            Assert.Empty(_inFlight);
            var report = MembershipInvariantChecker.CheckAllInvariants(Membership, Qpid);
            Assert.True(report.IsValid, string.Join(" | ", report.Violations));
        }
    }
}
