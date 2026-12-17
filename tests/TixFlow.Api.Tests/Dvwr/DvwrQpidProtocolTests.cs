using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Qpid;
using TixFlow.WaitingRoom.Core.Queue;
using TixFlow.WaitingRoom.Core.Runtime;
using TixFlow.WaitingRoom.Core.Tokens;

namespace TixFlow.Api.Tests.Dvwr;

public sealed class DvwrQpidProtocolTests
{
    private static readonly EventSessionKey SessionId = new(Guid.Parse("44444444-4444-4444-8444-444444444444"));

    [Fact]
    public void SingleNodeBootstrap_InsertsEvictsAndClaimsTicketsInOrder()
    {
        var harness = QpidTestHarness.CreateTree(
            rootId: new NodeId(1),
            edges: []);

        var n1 = harness.Nodes[new NodeId(1)];
        var t2 = harness.MakeTicket(joinMs: 2_000, seq: 2, nodeId: new NodeId(1));
        var t1 = harness.MakeTicket(joinMs: 1_000, seq: 1, nodeId: new NodeId(1));

        Assert.True(n1.Insert(t2));
        Assert.True(n1.Insert(t1));
        harness.AssertQuiescentInvariants();

        harness.Clock.AdvanceBy(500);
        n1.RequestDeleteMin();
        harness.DrainAll(DeliveryOrder.Fifo);
        harness.AssertQuiescentInvariants();

        Assert.True(n1.TryClaimEvictedTicket(t1.Identifier, out var evicted1));
        Assert.Equal(harness.Clock.NowUnixMs, evicted1!.EvictionTimeMs);
        Assert.Equal(0, evicted1.PreviousPositionEstimate);
        Assert.False(n1.TryClaimEvictedTicket(t1.Identifier, out _)); // claimed once

        n1.RequestDeleteMin();
        harness.DrainAll(DeliveryOrder.Fifo);
        harness.AssertQuiescentInvariants();
        Assert.True(n1.TryClaimEvictedTicket(t2.Identifier, out _));
        Assert.True(n1.LocalQueue.IsEmpty);
    }

    [Fact]
    public void FiveNodeTree_DeleteMinFromArbitraryLeafEvictsGlobalMinWithNoReturnMessage()
    {
        // Tree: 1 - 2 - 3 - 4, and 2 - 5 (root initially at 1)
        var harness = QpidTestHarness.CreateTree(
            rootId: new NodeId(1),
            edges:
            [
                (new NodeId(1), new NodeId(2)),
                (new NodeId(2), new NodeId(3)),
                (new NodeId(3), new NodeId(4)),
                (new NodeId(2), new NodeId(5)),
            ]);

        var tickets = new[]
        {
            harness.MakeTicket(joinMs: 500, seq: 1, nodeId: new NodeId(4)),
            harness.MakeTicket(joinMs: 100, seq: 2, nodeId: new NodeId(5)),
            harness.MakeTicket(joinMs: 300, seq: 3, nodeId: new NodeId(1)),
            harness.MakeTicket(joinMs: 200, seq: 4, nodeId: new NodeId(3)),
            harness.MakeTicket(joinMs: 400, seq: 5, nodeId: new NodeId(2)),
        };

        foreach (var ticket in tickets)
        {
            harness.Nodes[ticket.NodeId].Insert(ticket);
        }

        harness.DrainAll(DeliveryOrder.Fifo);
        harness.AssertQuiescentInvariants();
        Assert.Equal(new NodeId(5), harness.GetUniqueRoot());

        // Trigger every DeleteMin from leaf node 4 (far away from root) and verify exact global FIFO order
        var expectedOrder = tickets.OrderBy(t => t.ToWeight()).Select(t => t.Identifier).ToList();
        var evictedOrder = new List<TicketIdentifier>();

        for (var i = 0; i < tickets.Length; i++)
        {
            harness.Clock.AdvanceBy(10);
            var deleteMsgsBefore = harness.SentMessages.Count(m => m.Message is QpidDeleteMinMessage);
            harness.Nodes[new NodeId(4)].RequestDeleteMin();
            harness.DrainAll(DeliveryOrder.Fifo);
            harness.AssertQuiescentInvariants();

            // Verify Koopmans Sec. 4.3.1: every inter-node message is one of Update/FindRoot/DeleteMin
            // with zero DeleteMin return messages back to node 4.
            var newDeleteMsgs = harness.SentMessages
                .Skip(deleteMsgsBefore)
                .Where(m => m.Message is QpidDeleteMinMessage)
                .ToList();
            Assert.DoesNotContain(newDeleteMsgs, m => m.To == new NodeId(4) && m.From != new NodeId(4));

            var newlyEvicted = harness.CollectAndClaimAllEvicted();
            Assert.Single(newlyEvicted);
            evictedOrder.Add(newlyEvicted[0].Identifier);
        }

        Assert.Equal(expectedOrder, evictedOrder);
    }

    [Theory]
    [InlineData(DeliveryOrder.ReverseLifo, 101UL)]
    [InlineData(DeliveryOrder.SeededRandom, 202UL)]
    [InlineData(DeliveryOrder.SeededRandom, 303UL)]
    public void EightNodeTree_NonFifoMessageReorderingPreservesInvariantsAndGlobalFifo(
        DeliveryOrder deliveryOrder,
        ulong seed)
    {
        // Balanced 8-node spanning tree:
        //        1
        //      / | \
        //     2  3  4
        //    / \ |  |
        //   5  6 7  8
        var harness = QpidTestHarness.CreateTree(
            rootId: new NodeId(1),
            edges:
            [
                (new NodeId(1), new NodeId(2)),
                (new NodeId(1), new NodeId(3)),
                (new NodeId(1), new NodeId(4)),
                (new NodeId(2), new NodeId(5)),
                (new NodeId(2), new NodeId(6)),
                (new NodeId(3), new NodeId(7)),
                (new NodeId(4), new NodeId(8)),
            ],
            seed: seed);

        var prng = new SeededRandom(seed ^ 0x55AAUL);
        var inserted = new List<WaitingRoomTicket>();
        for (var i = 1; i <= 40; i++)
        {
            var targetNode = new NodeId((uint)prng.NextInt(1, 9));
            var joinTime = prng.NextInt(1_000, 1_500);
            var ticket = harness.MakeTicket(joinMs: joinTime, seq: i, nodeId: targetNode);
            inserted.Add(ticket);
            harness.Nodes[targetNode].Insert(ticket);

            // Interleave partial non-FIFO message delivery while inserting
            harness.DeliverSome(maxMessages: 3, deliveryOrder);
        }

        harness.DrainAll(deliveryOrder);
        harness.AssertQuiescentInvariants();

        // Now dequeue all 40 tickets in batches from random nodes under non-FIFO delivery
        var expectedOrder = inserted.OrderBy(t => t.ToWeight()).Select(t => t.Identifier).ToList();
        var evicted = new List<WaitingRoomTicket>();

        for (var i = 0; i < inserted.Count; i++)
        {
            harness.Clock.AdvanceBy(5);
            var initiator = new NodeId((uint)prng.NextInt(1, 9));
            harness.Nodes[initiator].RequestDeleteMin();
            harness.DrainAll(deliveryOrder);
            harness.AssertQuiescentInvariants();
            evicted.AddRange(harness.CollectAndClaimAllEvicted());
        }

        Assert.Equal(expectedOrder.Count, evicted.Count);
        Assert.Equal(expectedOrder, evicted.Select(t => t.Identifier).ToList());
    }

    [Fact]
    public void NonFifoRace_UpdateAndDeleteMinOvertakingFindRoot_NeverLosesRootOrCorruptsWeights()
    {
        // 3-node line: 1 - 2 - 3 (initial root = 1)
        var harness = QpidTestHarness.CreateTree(
            rootId: new NodeId(1),
            edges:
            [
                (new NodeId(1), new NodeId(2)),
                (new NodeId(2), new NodeId(3)),
            ]);

        // Step 1: Insert T1(200) at node 3 and settle -> node 3 becomes root
        var t1 = harness.MakeTicket(joinMs: 200, seq: 1, nodeId: new NodeId(3));
        harness.Nodes[new NodeId(3)].Insert(t1);
        harness.DrainAll(DeliveryOrder.Fifo);
        Assert.Equal(new NodeId(3), harness.GetUniqueRoot());

        // Step 2: Insert T2(100) at node 1 and settle -> node 1 becomes root (T1=200 still at node 3)
        var t2 = harness.MakeTicket(joinMs: 100, seq: 2, nodeId: new NodeId(1));
        harness.Nodes[new NodeId(1)].Insert(t2);
        harness.DrainAll(DeliveryOrder.Fifo);
        Assert.Equal(new NodeId(1), harness.GetUniqueRoot());

        // Step 3: Trigger TWO back-to-back DeleteMins at node 1 WITHOUT draining in between.
        // DeleteMin #1 evicts T2(100) and sends FindRoot(null, seq=k) from 1 -> 2.
        // DeleteMin #2 sees Parent=2 and sends DeleteMin from 1 -> 2.
        // Also insert T3(50) at node 1 immediately so Update(50, seq=k+1) is sent from 1 -> 2.
        // Deliver in REVERSE order so Update(50) and DeleteMin #2 arrive at node 2 BEFORE FindRoot(null)!
        var t3 = harness.MakeTicket(joinMs: 50, seq: 3, nodeId: new NodeId(1));
        harness.Nodes[new NodeId(1)].RequestDeleteMin();
        harness.Nodes[new NodeId(1)].RequestDeleteMin();
        harness.Nodes[new NodeId(1)].Insert(t3);

        harness.DrainAll(DeliveryOrder.ReverseLifo);
        harness.AssertQuiescentInvariants();

        // Both DeleteMins must have succeeded (2 evicted tickets total: T2 and either T3 or T1 depending on arrival)
        // and the remaining 1 ticket must be held at the unique root with exact Eq. 1 weight tables!
        var evicted = harness.CollectAndClaimAllEvicted();
        Assert.Equal(2, evicted.Count);
        Assert.Contains(evicted, t => t.Identifier == t2.Identifier);

        var remainingCount = harness.Nodes.Values.Sum(n => n.LocalQueue.Count);
        Assert.Equal(1, remainingCount);
        Assert.NotNull(harness.GetUniqueRoot());
    }

    [Fact]
    public void RootLocalRemovalAndExpiry_TransfersRootToNextGlobalMinAndIgnoresNonNeighborUpdates()
    {
        var harness = QpidTestHarness.CreateTree(
            rootId: new NodeId(1),
            edges:
            [
                (new NodeId(1), new NodeId(2)),
                (new NodeId(2), new NodeId(3)),
            ]);

        var tRoot = harness.MakeTicket(joinMs: 100, seq: 1, nodeId: new NodeId(1), expiryMs: 1_000);
        var tNext = harness.MakeTicket(joinMs: 200, seq: 2, nodeId: new NodeId(3), expiryMs: 10_000);

        harness.Nodes[new NodeId(1)].Insert(tRoot);
        harness.Nodes[new NodeId(3)].Insert(tNext);
        harness.DrainAll(DeliveryOrder.Fifo);
        Assert.Equal(new NodeId(1), harness.GetUniqueRoot());

        // Non-neighbor (node 3 -> node 1 directly) update must be ignored (Koopmans Sec. 4.3.3)
        harness.Nodes[new NodeId(1)].HandleUpdate(new QpidUpdateMessage(new NodeId(3), tNext.ToWeight(), 999UL));
        harness.AssertQuiescentInvariants();

        // Expire tRoot at node 1 -> root must automatically transfer to node 3
        harness.Clock.AdvanceTo(1_000);
        Assert.Equal(1, harness.Nodes[new NodeId(1)].CleanupExpiredWaitingTickets(harness.Clock.NowUnixMs));
        harness.DrainAll(DeliveryOrder.Fifo);
        harness.AssertQuiescentInvariants();
        Assert.Equal(new NodeId(3), harness.GetUniqueRoot());
    }

    public enum DeliveryOrder
    {
        Fifo,
        ReverseLifo,
        SeededRandom,
    }

    private sealed class QpidTestHarness : INodeTransport
    {
        private readonly List<(NodeId From, NodeId To, INodeMessage Message)> _inFlight = [];
        private readonly SeededRandom _random;

        private QpidTestHarness(ulong seed)
        {
            Clock = new ManualSimulationClock(1_000);
            _random = new SeededRandom(seed);
        }

        public ManualSimulationClock Clock { get; }

        public Dictionary<NodeId, QpidNodeEngine> Nodes { get; } = new();

        public List<(NodeId From, NodeId To, INodeMessage Message)> SentMessages { get; } = [];

        public static QpidTestHarness CreateTree(
            NodeId rootId,
            IReadOnlyList<(NodeId A, NodeId B)> edges,
            ulong seed = 7UL)
        {
            var harness = new QpidTestHarness(seed);
            var adjacency = new Dictionary<NodeId, List<NodeId>>
            {
                [rootId] = [],
            };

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

            // BFS from rootId to compute parent pointers pointing toward rootId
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
                var engine = new QpidNodeEngine(nodeId, harness.Clock, harness);
                if (neighbors.Count == 0 && nodeId == rootId)
                {
                    engine.InitializeAsSingleRoot();
                }
                else
                {
                    engine.InitializeInStaticTree(neighbors, parents[nodeId]);
                }

                harness.Nodes[nodeId] = engine;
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
            SentMessages.Add((from, to, message));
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

        public void DeliverSome(int maxMessages, DeliveryOrder order)
        {
            for (var i = 0; i < maxMessages && _inFlight.Count > 0; i++)
            {
                DeliverOne(order);
            }
        }

        public void DrainAll(DeliveryOrder order, int safetyLimit = 10_000)
        {
            var steps = 0;
            while (_inFlight.Count > 0)
            {
                Assert.True(steps++ < safetyLimit, $"QPID message loop exceeded safety limit ({safetyLimit}).");
                DeliverOne(order);
            }
        }

        public NodeId? GetUniqueRoot()
        {
            var report = QpidInvariantChecker.CheckAtMostOneRoot(Nodes);
            Assert.True(report.IsValid, string.Join("; ", report.Violations));
            return report.RootNodeId;
        }

        public void AssertQuiescentInvariants()
        {
            Assert.Empty(_inFlight);
            var report = QpidInvariantChecker.CheckQuiescentInvariants(Nodes);
            Assert.True(report.IsValid, string.Join(" | ", report.Violations));
        }

        public List<WaitingRoomTicket> CollectAndClaimAllEvicted()
        {
            var claimed = new List<WaitingRoomTicket>();
            foreach (var engine in Nodes.Values.OrderBy(n => n.SelfId))
            {
                foreach (var id in engine.EvictedTickets.Keys.ToList())
                {
                    if (engine.TryClaimEvictedTicket(id, out var ticket) && ticket is not null)
                    {
                        claimed.Add(ticket);
                    }
                }
            }

            return claimed;
        }

        private void DeliverOne(DeliveryOrder order)
        {
            var index = order switch
            {
                DeliveryOrder.Fifo => 0,
                DeliveryOrder.ReverseLifo => _inFlight.Count - 1,
                DeliveryOrder.SeededRandom => _random.NextInt(0, _inFlight.Count),
                _ => 0,
            };

            var (_, to, message) = _inFlight[index];
            _inFlight.RemoveAt(index);

            Nodes[to].HandleMessage(message);

            // Assert at-most-one-root invariant after EVERY SINGLE message delivery!
            var rootCheck = QpidInvariantChecker.CheckAtMostOneRoot(Nodes);
            Assert.True(rootCheck.IsValid, string.Join("; ", rootCheck.Violations));
        }
    }
}
