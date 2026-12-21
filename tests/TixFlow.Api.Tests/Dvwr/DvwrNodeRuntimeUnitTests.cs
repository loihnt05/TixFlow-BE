using TixFlow.Api.Modules.WaitingRoom;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Protocol;
using TixFlow.WaitingRoom.Core.Runtime;
using TixFlow.WaitingRoom.Node.Cluster;
using TixFlow.WaitingRoom.Node.Configuration;

namespace TixFlow.Api.Tests.Dvwr;

public sealed class DvwrNodeRuntimeUnitTests
{
    private const string TestKey = "unit-test-dvwr-signing-key-at-least-32-bytes!";

    [Fact]
    public void NodePeerDirectory_RegistersMergesOrdersAndProtectsSelfFromRemoval()
    {
        var dir = new NodePeerDirectory(
            new NodeId(2),
            "http://127.0.0.1:5202/",
            new Dictionary<uint, string> { [1] = "http://127.0.0.1:5201" });

        dir.RegisterOrUpdate(new NodeId(3), "http://127.0.0.1:5203/");
        dir.Merge(new Dictionary<uint, string> { [4] = "http://127.0.0.1:5204" });

        Assert.Equal([new NodeId(1), new NodeId(2), new NodeId(3), new NodeId(4)], dir.GetOrderedNodeIds());
        Assert.True(dir.TryGetUri(new NodeId(3), out var uri3));
        Assert.Equal("http://127.0.0.1:5203/", uri3!.ToString());

        Assert.False(dir.Remove(new NodeId(2)));
        Assert.True(dir.Remove(new NodeId(4)));
        Assert.Equal(3, dir.SnapshotMap().Count);
    }

    [Fact]
    public void NodeRuntimeOptions_ValidatesKeyLengthAndTimerBounds()
    {
        var valid = new NodeRuntimeOptions
        {
            NodeId = 1,
            PublicUrl = "http://127.0.0.1:5201",
            ActiveSigningKeyId = "k1",
            SigningKeys = new Dictionary<string, string> { ["k1"] = TestKey },
        };
        Assert.True(valid.IsValid(out _));

        var weakKey = new NodeRuntimeOptions
        {
            NodeId = 1,
            PublicUrl = "http://127.0.0.1:5201",
            ActiveSigningKeyId = "k1",
            SigningKeys = new Dictionary<string, string> { ["k1"] = "short" },
        };
        Assert.False(weakKey.IsValid(out _));

        var zeroNode = new NodeRuntimeOptions
        {
            NodeId = 0,
            PublicUrl = "http://127.0.0.1:5201",
            ActiveSigningKeyId = "k1",
            SigningKeys = new Dictionary<string, string> { ["k1"] = TestKey },
        };
        Assert.False(zeroNode.IsValid(out _));
    }

    [Fact]
    public void SessionWaitingRoomInstance_SupportsFullJoinEvictLeavePassRefreshAndReleaseLifecycle()
    {
        var clock = new ManualSimulationClock(10_000);
        var options = new NodeRuntimeOptions
        {
            NodeId = 1,
            PublicUrl = "http://127.0.0.1:5201",
            ActiveSigningKeyId = "k1",
            SigningKeys = new Dictionary<string, string> { ["k1"] = TestKey },
            DefaultDesiredUserCount = 2,
            TicketRefreshIntervalMs = 1_000,
            TicketExpiryMs = 5_000,
            PassExpiryMs = 60_000,
        };

        var signer = options.CreateTokenSigner();
        var sessionId = new EventSessionKey(Guid.NewGuid());
        var instance = new SessionWaitingRoomInstance(
            sessionId,
            new NodeId(1),
            clock,
            new SeededRandom(42UL),
            new NullNodeTransport(),
            signer,
            options);
        instance.InitializeStandalone();

        var joined = instance.HandleJoin("cust-1");
        Assert.Equal("Waiting", joined.Status);
        Assert.NotNull(joined.SignedTicket);

        // Before eviction, Leave reports NotEvicted
        var (prematureLeave, tokenErr, notEvicted) = instance.HandleLeave(joined.SignedTicket!, "cust-1");
        Assert.Null(prematureLeave);
        Assert.Equal(TokenVerificationError.None, tokenErr);
        Assert.True(notEvicted);

        // Trigger TAG eviction on standalone root -> user becomes evicted
        clock.AdvanceBy(1_000);
        instance.RunEvictionTick();

        var (checkIn, checkErr) = instance.HandleCheckIn(joined.SignedTicket!, "cust-1");
        Assert.Equal(TokenVerificationError.None, checkErr);
        Assert.NotNull(checkIn);
        Assert.True(checkIn!.CanLeave);
        Assert.Equal(0, checkIn.PositionEstimate);

        // Leave exchanges evicted Ticket for signed Pass
        var (left, leaveErr, leaveNotEvicted) = instance.HandleLeave(checkIn.SignedTicket, "cust-1");
        Assert.Equal(TokenVerificationError.None, leaveErr);
        Assert.False(leaveNotEvicted);
        Assert.NotNull(left);
        Assert.Equal(1, instance.GetStatusSnapshot().ActivePassCount);

        // Refresh Pass and then Release Pass -> frees active slot immediately
        clock.AdvanceBy(5_000);
        var (refreshedPass, refreshErr) = instance.HandlePassRefresh(left!.SignedPass, "cust-1");
        Assert.Equal(TokenVerificationError.None, refreshErr);
        Assert.NotNull(refreshedPass);
        Assert.True(refreshedPass!.ExpiresAtUnixMs > left.ExpiresAtUnixMs);

        Assert.True(instance.HandlePassRelease(new TicketIdentifier(left.TicketId)));
        Assert.Equal(0, instance.GetStatusSnapshot().ActivePassCount);
    }

    [Fact]
    public void DistributedPassIntentLedger_AllowsIdempotentRetryAndBlocksDifferentIntentReuse()
    {
        var ledger = new DistributedPassIntentLedger(TimeProvider.System);
        var passId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var expiryMs = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeMilliseconds();

        Assert.Equal(
            PassIntentBindStatus.Ok,
            ledger.TryBindIntent(passId, sessionId, "cust-1", issuingNodeId: 2, "key-hash-1", "req-hash-A", expiryMs));

        // Exact same intent retry is idempotently allowed
        Assert.Equal(
            PassIntentBindStatus.Ok,
            ledger.TryBindIntent(passId, sessionId, "cust-1", issuingNodeId: 2, "key-hash-1", "req-hash-A", expiryMs));
        Assert.Equal(2U, ledger.TryGetIssuingNodeId(passId));

        // Different idempotency key or request payload is blocked
        Assert.Equal(
            PassIntentBindStatus.Conflict,
            ledger.TryBindIntent(passId, sessionId, "cust-1", issuingNodeId: 2, "key-hash-2", "req-hash-A", expiryMs));
        Assert.Equal(
            PassIntentBindStatus.Conflict,
            ledger.TryBindIntent(passId, sessionId, "cust-1", issuingNodeId: 2, "key-hash-1", "req-hash-B", expiryMs));
    }

    private sealed class NullNodeTransport : INodeTransport
    {
        public void Send(NodeId from, NodeId to, INodeMessage message) { }
        public void Broadcast(NodeId from, IReadOnlyCollection<NodeId> recipients, INodeMessage message) { }
    }
}
