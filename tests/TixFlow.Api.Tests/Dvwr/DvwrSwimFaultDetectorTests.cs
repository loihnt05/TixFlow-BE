using TixFlow.WaitingRoom.Core.Membership;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Runtime;

namespace TixFlow.Api.Tests.Dvwr;

public sealed class DvwrSwimFaultDetectorTests
{
    [Fact]
    public void RoundRobinProbeSelection_CoversEveryPeerWithinOneFullCycle()
    {
        var clock = new ManualSimulationClock(1_000);
        var transport = new RecordingTransport();
        var swim = new SwimFaultDetector(
            new NodeId(1),
            clock,
            new SeededRandom(77UL),
            transport,
            faultDetectionTimeoutMs: 200);

        swim.SyncMembers([new NodeId(1), new NodeId(2), new NodeId(3), new NodeId(4), new NodeId(5)]);

        var probedInCycle = new HashSet<NodeId>();
        for (var i = 0; i < 4; i++)
        {
            var target = swim.ProbeNextPeer();
            Assert.NotNull(target);
            Assert.NotEqual(new NodeId(1), target!.Value);
            Assert.True(probedInCycle.Add(target.Value), "Round-robin must visit each peer once per cycle.");
            clock.AdvanceBy(500);
        }

        Assert.Equal(4, probedInCycle.Count);
        Assert.Equal(4, transport.Sent.Count(m => m.Message is SwimPingMessage));
    }

    [Fact]
    public void HealthyAckClearsProbeWhileUnansweredPingTriggersImmediateTimeoutDetection()
    {
        var clock = new ManualSimulationClock(1_000);
        var transport = new RecordingTransport();
        var swim = new SwimFaultDetector(
            new NodeId(1),
            clock,
            new SeededRandom(11UL),
            transport,
            faultDetectionTimeoutMs: 200);

        swim.SyncMembers([new NodeId(1), new NodeId(2), new NodeId(3)]);

        // Probe first peer (say peerA) and reply with Ack at t = 1_050
        var peerA = swim.ProbeNextPeer()!.Value;
        var pingA = Assert.IsType<SwimPingMessage>(transport.Sent[^1].Message);
        clock.AdvanceBy(50);
        swim.HandleAck(new SwimAckMessage(peerA, pingA.ProbeId));
        Assert.Equal(0, swim.PendingProbeCount);
        Assert.Empty(swim.DetectTimedOutPeers());

        // Probe second peer (peerB) at t = 1_500 and DO NOT reply
        clock.AdvanceTo(1_500);
        var peerB = swim.ProbeNextPeer()!.Value;
        Assert.NotEqual(peerA, peerB);

        // At t = 1_699 (1ms before timeout): still not timed out
        clock.AdvanceTo(1_699);
        Assert.Empty(swim.DetectTimedOutPeers());

        // At t = 1_700 (exact timeout): immediately flagged faulty with zero suspicion delay
        clock.AdvanceTo(1_700);
        var faulty = swim.DetectTimedOutPeers();
        Assert.Equal([peerB], faulty);
        Assert.Equal(0, swim.PendingProbeCount);
    }

    [Fact]
    public void SyncMembers_PurgesPendingProbesForAlreadyRemovedPeers()
    {
        var clock = new ManualSimulationClock(1_000);
        var transport = new RecordingTransport();
        var swim = new SwimFaultDetector(new NodeId(1), clock, new SeededRandom(5UL), transport, 200);

        swim.SyncMembers([new NodeId(1), new NodeId(2)]);
        Assert.Equal(new NodeId(2), swim.ProbeNextPeer());
        Assert.Equal(1, swim.PendingProbeCount);

        // Node 2 already removed via another node's membership broadcast
        swim.SyncMembers([new NodeId(1), new NodeId(3)]);
        Assert.Equal(0, swim.PendingProbeCount);

        clock.AdvanceBy(500);
        Assert.Empty(swim.DetectTimedOutPeers());
        Assert.Equal(new NodeId(3), swim.ProbeNextPeer());
    }

    private sealed class RecordingTransport : INodeTransport
    {
        public List<(NodeId From, NodeId To, INodeMessage Message)> Sent { get; } = [];

        public void Send(NodeId from, NodeId to, INodeMessage message)
            => Sent.Add((from, to, message));

        public void Broadcast(NodeId from, IReadOnlyCollection<NodeId> recipients, INodeMessage message)
        {
            foreach (var r in recipients)
            {
                if (r != from)
                {
                    Send(from, r, message);
                }
            }
        }
    }
}
