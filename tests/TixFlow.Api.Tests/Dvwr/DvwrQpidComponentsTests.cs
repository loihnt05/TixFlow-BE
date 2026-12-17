using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Qpid;
using TixFlow.WaitingRoom.Core.Queue;
using TixFlow.WaitingRoom.Core.Tokens;

namespace TixFlow.Api.Tests.Dvwr;

public sealed class DvwrQpidComponentsTests
{
    private static readonly EventSessionKey SessionId = new(Guid.Parse("33333333-3333-4333-8333-333333333333"));

    private static WaitingRoomTicket MakeTicket(long joinMs, int idSeed, uint nodeId, long expiryMs = 100_000)
        => new(
            TicketIdentifier.Parse($"{idSeed:x8}-0000-4000-8000-000000000000"),
            SessionId,
            $"sub-{idSeed}",
            joinMs,
            joinMs + 600,
            expiryMs,
            new NodeId(nodeId),
            PreviousPositionEstimate: null,
            EvictionTimeMs: null);

    [Fact]
    public void LocalTicketQueue_MaintainsPriorityOrderLookupRefreshAndExpiry()
    {
        var queue = new LocalTicketQueue();
        var t2 = MakeTicket(joinMs: 2_000, idSeed: 2, nodeId: 1, expiryMs: 10_000);
        var t1 = MakeTicket(joinMs: 1_000, idSeed: 1, nodeId: 1, expiryMs: 5_000);
        var t3 = MakeTicket(joinMs: 3_000, idSeed: 3, nodeId: 1, expiryMs: 20_000);

        Assert.True(queue.TryInsert(t2));
        Assert.False(queue.TryInsert(t2)); // duplicate rejected
        Assert.True(queue.TryInsert(t1));
        Assert.True(queue.TryInsert(t3));

        Assert.Equal(3, queue.Count);
        Assert.Equal(t1.ToWeight(), queue.PeekMinWeight());
        Assert.Equal(1, queue.GetLocalPosition(t1.Identifier));
        Assert.Equal(2, queue.GetLocalPosition(t2.Identifier));
        Assert.Equal(3, queue.GetLocalPosition(t3.Identifier));

        // Refresh expiry on t2 without changing QueueWeight
        var t2Refreshed = t2.WithRefresh(2_600, 30_000, new NodeId(1), 2, null);
        Assert.True(queue.TryRefreshTicket(t2Refreshed));
        Assert.True(queue.TryGet(t2.Identifier, out var fetched));
        Assert.Equal(30_000, fetched!.ExpiryTimeMs);

        // Expire t1 at now = 6_000 (t2 was refreshed to 30_000, t3 expires at 20_000)
        Assert.Equal(1, queue.RemoveExpired(6_000));
        Assert.Equal(2, queue.Count);
        Assert.Equal(t2.ToWeight(), queue.PeekMinWeight());

        // Dequeue remaining in strict weight order
        Assert.True(queue.TryDequeueMin(out var firstOut));
        Assert.Equal(t2.Identifier, firstOut!.Identifier);
        Assert.True(queue.TryDequeueMin(out var secondOut));
        Assert.Equal(t3.Identifier, secondOut!.Identifier);
        Assert.True(queue.IsEmpty);
    }

    [Fact]
    public void PeerSequenceTracker_RejectsStaleAndDuplicateMessagesOverNonFifoChannel()
    {
        var tracker = new PeerSequenceTracker();
        var peer = new NodeId(2);

        Assert.Equal(1UL, tracker.NextOutgoing(peer));
        Assert.Equal(2UL, tracker.NextOutgoing(peer));
        Assert.Equal(2UL, tracker.GetLastOutgoing(peer));

        Assert.False(tracker.TryAcceptIncoming(peer, 0UL));
        Assert.True(tracker.TryAcceptIncoming(peer, 5UL));
        Assert.False(tracker.TryAcceptIncoming(peer, 3UL)); // reordered older message ignored
        Assert.False(tracker.TryAcceptIncoming(peer, 5UL)); // duplicate ignored
        Assert.True(tracker.TryAcceptIncoming(peer, 6UL));
        Assert.Equal(6UL, tracker.GetHighestIncoming(peer));

        tracker.RemovePeer(peer);
        Assert.Equal(0UL, tracker.GetHighestIncoming(peer));
    }

    [Fact]
    public void QpidWeightTable_ComputesBranchExcludedMinAndLazyUpdateTracking()
    {
        var n1 = new NodeId(1);
        var n2 = new NodeId(2);
        var n3 = new NodeId(3);

        var table = new QpidWeightTable(n1);
        table.AddNeighbor(n2, markReceived: true);
        table.AddNeighbor(n3, markReceived: true);

        var wSelf = MakeTicket(joinMs: 500, idSeed: 1, nodeId: 1).ToWeight();
        var w2 = MakeTicket(joinMs: 200, idSeed: 2, nodeId: 2).ToWeight();
        var w3 = MakeTicket(joinMs: 800, idSeed: 3, nodeId: 3).ToWeight();

        Assert.True(table.SetSelfWeight(wSelf));
        Assert.True(table.SetNeighborWeight(n2, w2));
        Assert.True(table.SetNeighborWeight(n3, w3));

        // Branch weight reported to n2 excludes n2 -> min(wSelf=500, w3=800) = 500
        Assert.Equal(wSelf, table.GetMinWeightExcluding(n2));
        // Branch weight reported to n3 excludes n3 -> min(wSelf=500, w2=200) = 200
        Assert.Equal(w2, table.GetMinWeightExcluding(n3));

        var (bestHolder, bestWeight) = table.GetGlobalMinEntry();
        Assert.Equal(n2, bestHolder);
        Assert.Equal(w2, bestWeight);

        // Lazy updating: needs send initially, then suppressed until value changes
        Assert.True(table.NeedsSendUpdate(n3, w2));
        table.RecordSentWeight(n3, w2);
        Assert.False(table.NeedsSendUpdate(n3, w2));
        Assert.True(table.NeedsSendUpdate(n3, wSelf));
    }
}
