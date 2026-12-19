using TixFlow.WaitingRoom.Core.Membership;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Protocol;
using TixFlow.WaitingRoom.Core.Runtime;
using TixFlow.WaitingRoom.Core.Tokens;
using TixFlow.WaitingRoom.SimTests.Simulation;

namespace TixFlow.WaitingRoom.SimTests.Tests;

public sealed class DstNetworkAndNodeTests
{
    private static readonly EventSessionKey SessionId = new(Guid.Parse("77777777-7777-4777-8777-777777777777"));

    [Fact]
    public void SimulatedNetwork_RespectsUniformLatencyBoundsReordersNonFifoAndDropsCrashedPeers()
    {
        var clock = new ManualSimulationClock(1_000);
        var network = new SimulatedNetwork(clock, new SeededRandom(42UL), minLatencyMs: 10, maxLatencyMs: 20);
        var from = new NodeId(1);
        var to = new NodeId(2);
        var crashed = new NodeId(3);

        for (ulong seq = 1; seq <= 200; seq++)
        {
            network.Send(from, to, new SwimPingMessage(from, seq));
        }

        // Send a message to node 3, then crash node 3 while message is in flight
        network.Send(from, crashed, new SwimPingMessage(from, 999));
        network.MarkNodeCrashed(crashed);
        network.Send(from, crashed, new SwimPingMessage(from, 1000));

        var delivered = new List<ScheduledClusterMessage>();
        for (long tick = 1_000; tick <= 1_025; tick++)
        {
            clock.AdvanceTo(tick);
            delivered.AddRange(network.DequeueDueMessages(tick));
        }

        Assert.Equal(200, delivered.Count);
        Assert.All(delivered, m =>
        {
            var latency = m.DeliveryTickMs - m.SentTickMs;
            Assert.InRange(latency, 10L, 20L);
            Assert.Equal(to, m.To);
        });

        // Verify non-FIFO reordering naturally occurred across 200 messages with uniform [10, 20]ms latency
        var inversions = 0;
        for (var i = 1; i < delivered.Count; i++)
        {
            if (delivered[i].Sequence < delivered[i - 1].Sequence)
            {
                inversions++;
            }
        }

        Assert.True(inversions > 0, "Uniform(10, 20)ms latency must produce non-FIFO arrival order.");
        Assert.Equal(2, network.TotalMessagesDropped);
        Assert.Equal(0, network.InFlightCount);
    }

    [Fact]
    public void SimulatedNode_SupportsJoinCheckInFailoverRequeueAndSignedPassIssuance()
    {
        var clock = new ManualSimulationClock(5_000);
        var network = new SimulatedNetwork(clock, new SeededRandom(77UL), minLatencyMs: 10, maxLatencyMs: 10);
        var key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var signer = new HmacTokenSigner("k1", new Dictionary<string, byte[]> { ["k1"] = key });
        var config = new SimulationConfig
        {
            RunId = 77UL,
            TargetUserCount = 5,
            PassExpiryMs = 10_000,
        };

        var evictedObserved = new List<WaitingRoomTicket>();
        var node1 = new SimulatedNode(new NodeId(1), clock, new SeededRandom(101UL), network, signer, config, evictedObserved.Add);
        var node2 = new SimulatedNode(new NodeId(2), clock, new SeededRandom(202UL), network, signer, config, evictedObserved.Add);
        node1.BootstrapFirst();
        node2.BootstrapFirst();

        // User joins on node 1 at t=5000ms
        var joinResp = node1.HandleJoin(new JoinRequest(SessionId, "alice"));
        Assert.False(joinResp.FastPathGranted);
        Assert.NotNull(joinResp.SignedTicket);
        Assert.NotNull(joinResp.Ticket);
        Assert.Equal(5_000L, joinResp.Ticket.JoinTimeMs);

        // Simulate node 1 crash -> user fails over and checks in on node 2 at t=5600ms!
        clock.AdvanceTo(5_600);
        var failoverResp = node2.HandleCheckIn(new CheckInRequest(joinResp.SignedTicket, SessionId, "alice"));
        Assert.True(failoverResp.RequeuedOnFailover);
        Assert.False(failoverResp.CanLeave);
        Assert.Equal(5_000L, failoverResp.Ticket.JoinTimeMs);
        Assert.Equal(new NodeId(2), failoverResp.Ticket.NodeId);
        Assert.True(node2.Qpid.LocalQueue.Contains(failoverResp.Ticket.Identifier));

        // Evict on node 2 -> CheckIn reports CanLeave -> Leave exchanges for valid signed Pass
        clock.AdvanceTo(6_000);
        node2.RunEvictionTick();
        Assert.Single(evictedObserved);

        clock.AdvanceTo(6_200);
        var readyResp = node2.HandleCheckIn(new CheckInRequest(failoverResp.SignedTicket, SessionId, "alice"));
        Assert.True(readyResp.CanLeave);
        Assert.Equal(0, readyResp.PositionEstimate);

        var leaveResp = node2.HandleLeave(new LeaveRequest(readyResp.SignedTicket, SessionId, "alice"));
        var verifiedPass = signer.VerifyPass(leaveResp.SignedPass, clock.NowUnixMs, SessionId, "alice");
        Assert.True(verifiedPass.IsValid);
        Assert.Equal(5_000L, verifiedPass.Value!.QueueJoinTimeMs);
        Assert.Equal(1, node2.Passes.CountActive(clock.NowUnixMs));
    }
}
