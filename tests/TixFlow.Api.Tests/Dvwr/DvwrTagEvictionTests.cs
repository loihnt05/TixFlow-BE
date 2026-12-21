using TixFlow.WaitingRoom.Core.Eviction;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Qpid;
using TixFlow.WaitingRoom.Core.Runtime;
using TixFlow.WaitingRoom.Core.Tokens;

namespace TixFlow.Api.Tests.Dvwr;

public sealed class DvwrTagEvictionTests
{
    private static readonly EventSessionKey SessionId = new(Guid.Parse("55555555-5555-4555-8555-555555555555"));

    [Fact]
    public void ActivePassRegistry_TracksActiveReleasesAndCleansExpiredPasses()
    {
        var registry = new ActivePassRegistry();
        var p1 = MakePass(idSeed: 1, nodeId: 1, expiryMs: 10_000);
        var p2 = MakePass(idSeed: 2, nodeId: 1, expiryMs: 20_000);
        var p3 = MakePass(idSeed: 3, nodeId: 1, expiryMs: 30_000);

        registry.RegisterOrRefresh(p1);
        registry.RegisterOrRefresh(p2);
        registry.RegisterOrRefresh(p3);

        Assert.Equal(3, registry.CountActive(5_000));
        Assert.Equal(2, registry.CountActive(10_000)); // p1 expired at 10_000

        // Refresh p2 to extend expiry, explicitly release p3
        registry.RegisterOrRefresh(p2.WithRefresh(25_000, new NodeId(1)));
        Assert.True(registry.Release(p3.Identifier));
        Assert.False(registry.Release(p3.Identifier));

        Assert.Equal(1, registry.CleanupExpired(10_000)); // p1 purged
        Assert.Equal(1, registry.TotalStoredCount);
        Assert.True(registry.TryGet(p2.Identifier, out var fetched));
        Assert.Equal(25_000, fetched!.ExpiryTimeMs);
    }

    [Fact]
    public void TriggerEviction_OnlyExecutesOnUniqueQpidRootAndSkipsWhenZeroRoots()
    {
        var harness = TagClusterHarness.CreateBalancedFiveNode(desiredUserCount: 5);

        // Insert a ticket on node 4 so node 4 becomes the unique root
        var t1 = harness.MakeTicket(joinMs: 1_000, seq: 1, nodeId: new NodeId(4));
        harness.Qpid[new NodeId(4)].Insert(t1);
        harness.DrainAll();
        Assert.Equal(new NodeId(4), harness.GetUniqueRoot());

        // Trigger simultaneously on ALL 5 nodes (Koopmans Sec. 4.5.1) -> ONLY root (node 4) initiates
        var triggeredBy = harness.TriggerEvictionOnAllNodes();
        Assert.Equal([new NodeId(4)], triggeredBy);

        harness.DrainAll();
        harness.AssertQpidQuiescentInvariants();

        var summary = harness.Tag[new NodeId(4)].LastEvictionSummary;
        Assert.NotNull(summary);
        Assert.Equal(1, summary!.Counts.WaitingQueueCount);
        Assert.Equal(0, summary.Counts.ActiveOnSiteCount);
        Assert.Equal(1, summary.EvictedCount);
        Assert.Single(harness.CollectAllEvicted());

        // Now force a zero-root transition (FindRoot in flight): Insert on node 5 while root is node 4
        var t2 = harness.MakeTicket(joinMs: 500, seq: 2, nodeId: new NodeId(5));
        harness.Qpid[new NodeId(5)].Insert(t2);
        // Deliver Update messages until node 4 relinquishes rootship (FindRoot in flight, 0 roots)
        while (harness.GetRootCount() == 1 && harness.InFlightCount > 0)
        {
            harness.DeliverOneFifo();
        }

        Assert.Equal(0, harness.GetRootCount());
        Assert.Empty(harness.TriggerEvictionOnAllNodes()); // Safely skipped when 0 roots exist!

        harness.DrainAll();
        harness.AssertQpidQuiescentInvariants();
    }

    [Fact]
    public void MultiNodeTagEviction_SumsAcrossSpanningTreeAndEvictsExactMinOfQueueAndAvailableSlots()
    {
        // Desired = 6 users on site; 3 active passes already spread across nodes 1, 3, 5 -> 3 slots free.
        // 5 waiting tickets spread across all 5 nodes -> must evict exactly 3 earliest tickets in FIFO order!
        var harness = TagClusterHarness.CreateBalancedFiveNode(desiredUserCount: 6);

        harness.Passes[new NodeId(1)].RegisterOrRefresh(MakePass(idSeed: 101, nodeId: 1, expiryMs: 90_000));
        harness.Passes[new NodeId(3)].RegisterOrRefresh(MakePass(idSeed: 102, nodeId: 3, expiryMs: 90_000));
        harness.Passes[new NodeId(5)].RegisterOrRefresh(MakePass(idSeed: 103, nodeId: 5, expiryMs: 90_000));

        var waiting = new[]
        {
            harness.MakeTicket(joinMs: 500, seq: 5, nodeId: new NodeId(1)),
            harness.MakeTicket(joinMs: 100, seq: 1, nodeId: new NodeId(5)),
            harness.MakeTicket(joinMs: 300, seq: 3, nodeId: new NodeId(2)),
            harness.MakeTicket(joinMs: 200, seq: 2, nodeId: new NodeId(4)),
            harness.MakeTicket(joinMs: 400, seq: 4, nodeId: new NodeId(3)),
        };

        foreach (var ticket in waiting)
        {
            harness.Qpid[ticket.NodeId].Insert(ticket);
        }

        harness.DrainAll();
        harness.AssertQpidQuiescentInvariants();

        var rootBefore = harness.GetUniqueRoot()!.Value;
        Assert.Equal(new NodeId(5), rootBefore);

        harness.Clock.AdvanceBy(1_000);
        harness.TriggerEvictionOnAllNodes();
        harness.DrainAll();
        harness.AssertQpidQuiescentInvariants();

        var summary = harness.Tag[rootBefore].LastEvictionSummary!;
        Assert.Equal(3, summary.Counts.ActiveOnSiteCount);
        Assert.Equal(5, summary.Counts.WaitingQueueCount);
        Assert.Equal(3, summary.EvictedCount);

        var evicted = harness.CollectAllEvicted();
        Assert.Equal(3, evicted.Count);
        Assert.Equal(
            waiting.OrderBy(t => t.ToWeight()).Take(3).Select(t => t.Identifier).ToHashSet(),
            evicted.Select(t => t.Identifier).ToHashSet());
        Assert.Equal(2, harness.TotalWaitingCount());
    }

    [Fact]
    public void IncludeUnclaimedEvictedOption_PreventsOverAdmissionBeforeUsersCallLeave()
    {
        var harness = TagClusterHarness.CreateBalancedFiveNode(
            desiredUserCount: 2,
            includeUnclaimedEvictedInActiveCount: true);

        for (var i = 1; i <= 5; i++)
        {
            var nodeId = new NodeId((uint)i);
            harness.Qpid[nodeId].Insert(harness.MakeTicket(joinMs: i * 100, seq: i, nodeId: nodeId));
        }

        harness.DrainAll();

        // Round 1: 0 active, 0 evicted -> evicts 2 tickets (tickets 1 & 2 remain unclaimed in EvictedTickets)
        harness.Clock.AdvanceBy(1_000);
        harness.TriggerEvictionOnAllNodes();
        harness.DrainAll();
        Assert.Equal(2, harness.TotalUnclaimedEvictedCount());
        Assert.Equal(3, harness.TotalWaitingCount());

        // Round 2 fires BEFORE evicted users call Leave -> occupied = 0 active + 2 unclaimed = 2 == desired -> evicts 0!
        harness.Clock.AdvanceBy(1_000);
        var rootRound2 = harness.GetUniqueRoot()!.Value;
        harness.TriggerEvictionOnAllNodes();
        harness.DrainAll();

        Assert.Equal(0, harness.Tag[rootRound2].LastEvictionSummary!.EvictedCount);
        Assert.Equal(2, harness.TotalUnclaimedEvictedCount());
        Assert.Equal(3, harness.TotalWaitingCount());
    }

    [Fact]
    public void OverlappingConcurrentTagAggregations_HigherIterationSupersedesAndPreventsDoubleEviction()
    {
        // Koopmans Sec. 5.2: two aggregations running concurrently must discard the older round
        // and complete ONLY the newer iteration with exact totals.
        var harness = TagClusterHarness.CreateBalancedFiveNode(desiredUserCount: 2);

        for (var i = 1; i <= 4; i++)
        {
            var nodeId = new NodeId((uint)i);
            harness.Qpid[nodeId].Insert(harness.MakeTicket(joinMs: i * 100, seq: i, nodeId: nodeId));
        }

        harness.DrainAll();
        var root = harness.GetUniqueRoot()!.Value;

        // Trigger Aggregation #1 at t = 2_000 and deliver only 2 TAG messages (halfway through tree)
        harness.Clock.AdvanceTo(2_000);
        Assert.Equal([root], harness.TriggerEvictionOnAllNodes());
        harness.DeliverOneFifo();
        harness.DeliverOneFifo();
        Assert.True(harness.Tag[root].HasActiveAggregation);

        // Trigger Aggregation #2 at t = 3_000 BEFORE #1 completes!
        harness.Clock.AdvanceTo(3_000);
        Assert.Equal([root], harness.TriggerEvictionOnAllNodes());

        // Deliver ALL remaining messages from BOTH rounds in reverse order (interleaving #2 ahead of #1)
        harness.DrainAll(reverseOrder: true);
        harness.AssertQpidQuiescentInvariants();

        // Only Aggregation #2 (iteration 3_000) should have completed -> exactly 2 tickets evicted (not 4!)
        var summary = harness.Tag[root].LastEvictionSummary!;
        Assert.Equal(3_000, summary.Iteration);
        Assert.Equal(4, summary.Counts.WaitingQueueCount);
        Assert.Equal(2, summary.EvictedCount);
        Assert.Equal(2, harness.TotalUnclaimedEvictedCount());
        Assert.Equal(2, harness.TotalWaitingCount());
    }

    [Fact]
    public void FaultyNodeMidAggregation_DoesNotDeadlockSubsequentAggregationsAfterRemoval()
    {
        // Koopmans Sec. 5.2 (p. 29): if a node fails during an aggregation, that round never completes,
        // but the next aggregation with a higher iteration completes cleanly once the failed node is removed.
        var harness = TagClusterHarness.CreateBalancedFiveNode(desiredUserCount: 3);

        harness.Qpid[new NodeId(1)].Insert(harness.MakeTicket(joinMs: 100, seq: 1, nodeId: new NodeId(1)));
        harness.Qpid[new NodeId(2)].Insert(harness.MakeTicket(joinMs: 200, seq: 2, nodeId: new NodeId(2)));
        harness.DrainAll();

        // Fail leaf node 5 (drop all messages addressed to node 5)
        harness.BlockedNodes.Add(new NodeId(5));

        harness.Clock.AdvanceTo(2_000);
        var root = harness.GetUniqueRoot()!.Value;
        harness.TriggerEvictionOnAllNodes();
        harness.DrainAll();

        // Aggregation #1 never completed because leaf 5 never replied -> 0 evicted
        Assert.Null(harness.Tag[root].LastEvictionSummary);
        Assert.Equal(0, harness.TotalUnclaimedEvictedCount());

        // Simulate membership removing dead leaf node 5 from its neighbor (node 2)
        harness.Qpid[new NodeId(2)].WeightTable.RemoveNeighbor(new NodeId(5));
        harness.BlockedNodes.Remove(new NodeId(5));

        // Next eviction interval starts Aggregation #2 (iteration 3_000) -> supersedes stalled #1 and completes!
        harness.Clock.AdvanceTo(3_000);
        harness.TriggerEvictionOnAllNodes();
        harness.DrainAll();

        var summary = harness.Tag[root].LastEvictionSummary;
        Assert.NotNull(summary);
        Assert.Equal(3_000, summary!.Iteration);
        Assert.Equal(2, summary.EvictedCount);
        Assert.Equal(2, harness.TotalUnclaimedEvictedCount());
    }

    [Fact]
    public void PeriodicCleanupAndDynamicDesiredCount_FreeCapacityAndReopenEviction()
    {
        var harness = TagClusterHarness.CreateBalancedFiveNode(desiredUserCount: 1);

        // Node 2 has 1 active pass expiring at t = 5_000 -> currently at full capacity (1/1)
        harness.Passes[new NodeId(2)].RegisterOrRefresh(MakePass(idSeed: 90, nodeId: 2, expiryMs: 5_000));
        harness.Qpid[new NodeId(1)].Insert(harness.MakeTicket(joinMs: 100, seq: 1, nodeId: new NodeId(1), expiryMs: 50_000));
        harness.Qpid[new NodeId(3)].Insert(harness.MakeTicket(joinMs: 200, seq: 2, nodeId: new NodeId(3), expiryMs: 50_000));
        harness.DrainAll();

        // At t = 2_000: 1 active == desired 1 -> evicts 0
        harness.Clock.AdvanceTo(2_000);
        harness.TriggerEvictionOnAllNodes();
        harness.DrainAll();
        Assert.Equal(0, harness.TotalUnclaimedEvictedCount());

        // Advance to t = 6_000 and run cleanup -> pass expires (1 purged)
        harness.Clock.AdvanceTo(6_000);
        var cleanup = harness.Tag[new NodeId(2)].RunCleanup();
        Assert.Equal(1, cleanup.ExpiredActivePasses);

        // Dynamic desired count raised to 2 (e.g., AI Low-Traffic Ramp-Up) -> evicts both waiting tickets!
        foreach (var tag in harness.Tag.Values)
        {
            tag.UpdateDesiredUserCount(2);
        }

        harness.TriggerEvictionOnAllNodes();
        harness.DrainAll();
        harness.AssertQpidQuiescentInvariants();

        Assert.Equal(2, harness.TotalUnclaimedEvictedCount());
        Assert.Equal(0, harness.TotalWaitingCount());
    }

    private static WaitingRoomPass MakePass(int idSeed, uint nodeId, long expiryMs)
        => new(
            TicketIdentifier.Parse($"{idSeed:x8}-0000-4000-8000-000000000000"),
            SessionId,
            $"sub-{idSeed}",
            new NodeId(nodeId),
            QueueJoinTimeMs: 100,
            PassCreationTimeMs: 300,
            ExpiryTimeMs: expiryMs,
            EvictionTimeMs: 200);

    private sealed class TagClusterHarness : INodeTransport
    {
        private readonly List<(NodeId From, NodeId To, INodeMessage Message)> _inFlight = [];

        private TagClusterHarness()
        {
            Clock = new ManualSimulationClock(1_000);
        }

        public ManualSimulationClock Clock { get; }

        public Dictionary<NodeId, QpidNodeEngine> Qpid { get; } = new();

        public Dictionary<NodeId, ActivePassRegistry> Passes { get; } = new();

        public Dictionary<NodeId, TagEvictionEngine> Tag { get; } = new();

        public HashSet<NodeId> BlockedNodes { get; } = [];

        public int InFlightCount => _inFlight.Count;

        public static TagClusterHarness CreateBalancedFiveNode(
            int desiredUserCount,
            bool includeUnclaimedEvictedInActiveCount = false)
        {
            // Spanning tree: 1 - 2 - 3 - 4, and 2 - 5 (initial root = 1)
            (NodeId A, NodeId B)[] edges =
            [
                (new NodeId(1), new NodeId(2)),
                (new NodeId(2), new NodeId(3)),
                (new NodeId(3), new NodeId(4)),
                (new NodeId(2), new NodeId(5)),
            ];

            var harness = new TagClusterHarness();
            var rootId = new NodeId(1);
            var adjacency = new Dictionary<NodeId, List<NodeId>> { [rootId] = [] };

            foreach (var (a, b) in edges)
            {
                if (!adjacency.TryGetValue(a, out var listA))
                {
                    adjacency[a] = listA = [];
                }

                if (!adjacency.TryGetValue(b, out var listB))
                {
                    adjacency[b] = listB = [];
                }

                listA.Add(b);
                listB.Add(a);
            }

            var parents = new Dictionary<NodeId, NodeId> { [rootId] = rootId };
            var bfs = new Queue<NodeId>();
            bfs.Enqueue(rootId);
            while (bfs.Count > 0)
            {
                var current = bfs.Dequeue();
                foreach (var neighbor in adjacency[current])
                {
                    if (parents.TryAdd(neighbor, current))
                    {
                        bfs.Enqueue(neighbor);
                    }
                }
            }

            foreach (var (nodeId, neighbors) in adjacency)
            {
                var qpid = new QpidNodeEngine(nodeId, harness.Clock, harness);
                qpid.InitializeInStaticTree(neighbors, parents[nodeId]);
                var passRegistry = new ActivePassRegistry();
                var tag = new TagEvictionEngine(
                    qpid,
                    passRegistry,
                    harness.Clock,
                    harness,
                    desiredUserCount,
                    includeUnclaimedEvictedInActiveCount);

                harness.Qpid[nodeId] = qpid;
                harness.Passes[nodeId] = passRegistry;
                harness.Tag[nodeId] = tag;
            }

            return harness;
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
            if (BlockedNodes.Contains(from) || BlockedNodes.Contains(to))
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

        public List<NodeId> TriggerEvictionOnAllNodes()
        {
            var triggered = new List<NodeId>();
            foreach (var nodeId in Tag.Keys.OrderBy(id => id))
            {
                if (Tag[nodeId].TriggerEviction())
                {
                    triggered.Add(nodeId);
                }
            }

            return triggered;
        }

        public void DeliverOneFifo()
        {
            DeliverOne(reverseOrder: false);
        }

        public void DrainAll(bool reverseOrder = false, int safetyLimit = 10_000)
        {
            var steps = 0;
            while (_inFlight.Count > 0)
            {
                Assert.True(steps++ < safetyLimit, "TAG/QPID message loop exceeded safety limit.");
                DeliverOne(reverseOrder);
            }
        }

        public int GetRootCount() => QpidInvariantChecker.CheckAtMostOneRoot(Qpid).RootCount;

        public NodeId? GetUniqueRoot()
        {
            var report = QpidInvariantChecker.CheckAtMostOneRoot(Qpid);
            Assert.True(report.IsValid, string.Join("; ", report.Violations));
            return report.RootNodeId;
        }

        public void AssertQpidQuiescentInvariants()
        {
            Assert.Empty(_inFlight);
            var report = QpidInvariantChecker.CheckQuiescentInvariants(Qpid);
            Assert.True(report.IsValid, string.Join(" | ", report.Violations));
        }

        public int TotalWaitingCount() => Qpid.Values.Sum(q => q.LocalQueue.Count);

        public int TotalUnclaimedEvictedCount() => Qpid.Values.Sum(q => q.EvictedTickets.Count);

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

        private void DeliverOne(bool reverseOrder)
        {
            var index = reverseOrder ? _inFlight.Count - 1 : 0;
            var (_, to, message) = _inFlight[index];
            _inFlight.RemoveAt(index);

            switch (message)
            {
                case TagAggregateRequestMessage or TagAggregateResponseMessage or TagDisseminationMessage:
                    Tag[to].HandleMessage(message);
                    break;
                default:
                    Qpid[to].HandleMessage(message);
                    break;
            }

            var rootCheck = QpidInvariantChecker.CheckAtMostOneRoot(Qpid);
            Assert.True(rootCheck.IsValid, string.Join("; ", rootCheck.Violations));
        }
    }
}
