using TixFlow.WaitingRoom.Core.Eviction;
using TixFlow.WaitingRoom.Core.Membership;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Protocol;
using TixFlow.WaitingRoom.Core.Qpid;
using TixFlow.WaitingRoom.Core.Runtime;
using TixFlow.WaitingRoom.Core.Tokens;

namespace TixFlow.WaitingRoom.SimTests.Simulation;

/// <summary>
/// Wraps a complete deterministic DVWR cluster node (QPID + TAG + ActivePassRegistry +
/// SWIM + Dynamic Spanning Tree Membership + HMAC Token Signer) for 1ms-tick DST execution.
/// </summary>
public sealed class SimulatedNode
{
    private readonly ISimulationClock _clock;
    private readonly IDeterministicRandom _random;
    private readonly ITokenSigner _signer;
    private readonly SimulationConfig _config;
    private readonly HashSet<TicketIdentifier> _observedEvictions = [];
    private readonly Action<WaitingRoomTicket> _onTicketEvicted;

    public SimulatedNode(
        NodeId nodeId,
        ISimulationClock clock,
        IDeterministicRandom random,
        INodeTransport transport,
        ITokenSigner signer,
        SimulationConfig config,
        Action<WaitingRoomTicket> onTicketEvicted)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(random);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(signer);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(onTicketEvicted);

        NodeId = nodeId;
        _clock = clock;
        _random = random;
        _signer = signer;
        _config = config;
        _onTicketEvicted = onTicketEvicted;

        Qpid = new QpidNodeEngine(nodeId, clock, transport);
        Passes = new ActivePassRegistry();
        Tag = new TagEvictionEngine(
            Qpid,
            Passes,
            clock,
            transport,
            config.TargetUserCount,
            config.IncludeUnclaimedEvictedInActiveCount,
            (int)Math.Clamp(config.TicketRefreshIntervalMs, 100L, int.MaxValue));
        Swim = new SwimFaultDetector(
            nodeId,
            clock,
            random,
            transport,
            config.FaultDetectionTimeoutMs);
        Membership = new MembershipEngine(Qpid, Swim, transport, Tag);
        Tag.SetClusterMembersProvider(() => Membership.CurrentTree.Nodes);

        // Stagger SWIM probe and cleanup phases deterministically per node
        var now = clock.NowUnixMs;
        NextSwimProbeTickMs = now + random.NextInt(1, (int)Math.Min(int.MaxValue, config.FaultDetectionPeriodMs) + 1);
        NextCleanupTickMs = now + random.NextInt(1, (int)Math.Min(int.MaxValue, config.CleanupIntervalMs) + 1);
    }

    public NodeId NodeId { get; }

    public QpidNodeEngine Qpid { get; }

    public ActivePassRegistry Passes { get; }

    public TagEvictionEngine Tag { get; }

    public SwimFaultDetector Swim { get; }

    public MembershipEngine Membership { get; }

    public long NextSwimProbeTickMs { get; private set; }

    public long NextCleanupTickMs { get; private set; }

    public void BootstrapFirst() => Membership.InitializeAsBootstrapNode();

    public void RequestJoin(NodeId bootstrapPeer) => Membership.RequestJoinCluster(bootstrapPeer);

    /// <summary>
    /// Client Join (Koopmans Sec. 4.2.1): mints a cryptographically signed Ticket and inserts it
    /// into this node's local QPID queue.
    /// </summary>
    public JoinResponse HandleJoin(JoinRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = _clock.NowUnixMs;
        var ticketId = _random.NextTicketIdentifier();

        // DVWR-P7B: low-traffic fast-path direct pass issuance when local queue is empty and slot is available.
        if (Tag.TryConsumeFastPathSlot())
        {
            var fastPass = WaitingRoomPass.CreateFastPath(
                ticketId,
                request.EventSessionId,
                request.Subject,
                NodeId,
                now,
                now + _config.PassExpiryMs);

            if (_config.PassExpiryMs > 0)
            {
                Passes.RegisterOrRefresh(fastPass);
            }

            return new JoinResponse(
                FastPathGranted: true,
                SignedTicket: null,
                Ticket: null,
                SignedPass: _signer.SignPass(fastPass),
                Pass: fastPass,
                PositionEstimate: 0,
                EstimatedWaitSeconds: 0);
        }

        var clusterSize = Math.Max(1, Membership.CurrentTree.Nodes.Count);
        var estimatedPos = Tag.EstimatePositionForNewJoin(now, clusterSize);
        var refreshMs = Tag.EffectiveRefreshIntervalMs;
        var expiryMs = Math.Max(_config.TicketExpiryMs, refreshMs * 3L);

        var ticket = new WaitingRoomTicket(
            Identifier: ticketId,
            EventSessionId: request.EventSessionId,
            Subject: request.Subject,
            JoinTimeMs: now,
            NextRefreshTimeMs: now + refreshMs,
            ExpiryTimeMs: now + expiryMs,
            NodeId: NodeId,
            PreviousPositionEstimate: estimatedPos,
            EvictionTimeMs: null);

        if (!Qpid.Insert(ticket))
        {
            throw new InvalidOperationException($"Failed to insert newly minted ticket {ticketId} on node {NodeId}.");
        }

        var signed = _signer.SignTicket(ticket);
        return new JoinResponse(
            FastPathGranted: false,
            SignedTicket: signed,
            Ticket: ticket,
            SignedPass: null,
            Pass: null,
            PositionEstimate: estimatedPos,
            EstimatedWaitSeconds: Tag.EstimateWaitSeconds(estimatedPos));
    }

    /// <summary>
    /// Client CheckIn (Koopmans Sec. 4.2.2): verifies cryptographic HMAC signature, reports eviction
    /// if already evicted, refreshes expiry if locally queued, or transparently re-queues using the
    /// signed JoinTimeMs when failing over from a crashed node.
    /// </summary>
    public CheckInResponse HandleCheckIn(CheckInRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = _clock.NowUnixMs;
        var verification = _signer.VerifyTicket(
            request.SignedTicket,
            now,
            request.ExpectedEventSessionId,
            request.ExpectedSubject);

        if (!verification.IsValid || verification.Value is null)
        {
            throw new InvalidOperationException(
                $"CheckIn rejected on node {NodeId} with token error {verification.Error}.");
        }

        var ticket = verification.Value;

        // 1. Already evicted on this node -> tell client it can Leave immediately.
        if (Qpid.EvictedTickets.TryGetValue(ticket.Identifier, out var evicted))
        {
            var refreshedEvicted = ticket.WithRefresh(
                nextRefreshTimeMs: now + _config.TicketRefreshIntervalMs,
                expiryTimeMs: now + _config.TicketExpiryMs,
                nodeId: NodeId,
                currentPositionEstimate: 0,
                evictionTimeMs: evicted.EvictionTimeMs);

            return new CheckInResponse(
                SignedTicket: _signer.SignTicket(refreshedEvicted),
                Ticket: refreshedEvicted,
                PositionEstimate: 0,
                EstimatedWaitSeconds: 0,
                CanLeave: true,
                RequeuedOnFailover: false);
        }

        var clusterSize = Math.Max(1, Membership.CurrentTree.Nodes.Count);
        var rawEstimate = Tag.EstimateGlobalPosition(ticket, clusterSize);
        var refreshMs = Tag.EffectiveRefreshIntervalMs;
        var expiryMs = Math.Max(_config.TicketExpiryMs, refreshMs * 3L);

        // 2. Present in local queue -> refresh expiry & nextRefreshTime in place.
        if (Qpid.LocalQueue.Contains(ticket.Identifier))
        {
            var refreshed = ticket.WithRefresh(
                nextRefreshTimeMs: now + refreshMs,
                expiryTimeMs: now + expiryMs,
                nodeId: NodeId,
                currentPositionEstimate: rawEstimate,
                evictionTimeMs: null);

            Qpid.LocalQueue.TryRefreshTicket(refreshed);
            return new CheckInResponse(
                SignedTicket: _signer.SignTicket(refreshed),
                Ticket: refreshed,
                PositionEstimate: refreshed.PreviousPositionEstimate,
                EstimatedWaitSeconds: Tag.EstimateWaitSeconds(refreshed.PreviousPositionEstimate),
                CanLeave: false,
                RequeuedOnFailover: false);
        }

        // 3. Failover re-queue (original node crashed): re-insert preserving signed JoinTimeMs!
        var requeued = ticket.WithRefresh(
            nextRefreshTimeMs: now + refreshMs,
            expiryTimeMs: now + expiryMs,
            nodeId: NodeId,
            currentPositionEstimate: rawEstimate,
            evictionTimeMs: null);

        Qpid.Insert(requeued);
        EmitNewlyEvictedTickets();

        return new CheckInResponse(
            SignedTicket: _signer.SignTicket(requeued),
            Ticket: requeued,
            PositionEstimate: requeued.PreviousPositionEstimate,
            EstimatedWaitSeconds: Tag.EstimateWaitSeconds(requeued.PreviousPositionEstimate),
            CanLeave: false,
            RequeuedOnFailover: true);
    }

    /// <summary>
    /// Client Leave (Koopmans Sec. 4.2.3): exchanges an evicted signed Ticket for a signed Pass
    /// and registers it in <see cref="ActivePassRegistry"/> when <see cref="SimulationConfig.PassExpiryMs"/> &gt; 0.
    /// </summary>
    public LeaveResponse HandleLeave(LeaveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = _clock.NowUnixMs;
        var verification = _signer.VerifyTicket(
            request.SignedTicket,
            now,
            request.ExpectedEventSessionId,
            request.ExpectedSubject);

        if (!verification.IsValid || verification.Value is null)
        {
            throw new InvalidOperationException(
                $"Leave rejected on node {NodeId} with token error {verification.Error}.");
        }

        var ticket = verification.Value;
        if (!Qpid.TryClaimEvictedTicket(ticket.Identifier, out var evicted) || evicted is null)
        {
            throw new InvalidOperationException(
                $"Leave failed on node {NodeId}: ticket {ticket.Identifier} is not in EvictedTickets.");
        }

        _observedEvictions.Remove(ticket.Identifier);

        var pass = WaitingRoomPass.CreateFromEvictedTicket(
            evicted,
            issuingNodeId: NodeId,
            passCreationTimeMs: now,
            expiryTimeMs: now + _config.PassExpiryMs);

        if (_config.PassExpiryMs > 0)
        {
            Passes.RegisterOrRefresh(pass);
        }

        return new LeaveResponse(_signer.SignPass(pass), pass);
    }

    /// <summary>
    /// Dispatches an incoming inter-node message to the appropriate DVWR Core engine and notifies
    /// the simulation observer of any newly evicted tickets.
    /// </summary>
    public void HandleClusterMessage(INodeMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        switch (message)
        {
            case MembershipJoinRequestMessage or MembershipTreeUpdateMessage:
                Membership.HandleMessage(message);
                break;
            case SwimPingMessage or SwimAckMessage:
                Swim.HandleMessage(message);
                break;
            case TagAggregateRequestMessage or TagAggregateResponseMessage or TagDisseminationMessage:
                Tag.HandleMessage(message);
                break;
            case QpidUpdateMessage qpidUpdate:
                Membership.RouteQpidUpdate(qpidUpdate);
                break;
            default:
                Qpid.HandleMessage(message);
                break;
        }

        EmitNewlyEvictedTickets();
    }

    public void RunEvictionTick()
    {
        if (!Membership.IsInitialized)
        {
            return;
        }

        Tag.TriggerEviction();
        EmitNewlyEvictedTickets();
    }

    public void RunSwimTick(long currentTickMs)
    {
        if (!Membership.IsInitialized)
        {
            return;
        }

        Membership.ProcessSwimTimeouts();

        if (currentTickMs >= NextSwimProbeTickMs)
        {
            Swim.ProbeNextPeer();
            NextSwimProbeTickMs = currentTickMs + _config.FaultDetectionPeriodMs;
        }
    }

    public NodeCleanupSummary? RunCleanupTick(long currentTickMs)
    {
        if (currentTickMs < NextCleanupTickMs)
        {
            return null;
        }

        NextCleanupTickMs = currentTickMs + _config.CleanupIntervalMs;
        var summary = Tag.RunCleanup();
        if (summary.ExpiredEvictedTickets > 0)
        {
            _observedEvictions.RemoveWhere(id => !Qpid.EvictedTickets.ContainsKey(id));
        }

        EmitNewlyEvictedTickets();
        return summary;
    }

    private void EmitNewlyEvictedTickets()
    {
        if (Qpid.EvictedTickets.Count <= _observedEvictions.Count)
        {
            return;
        }

        List<WaitingRoomTicket>? newlyEvicted = null;
        foreach (var (id, ticket) in Qpid.EvictedTickets)
        {
            if (_observedEvictions.Add(id))
            {
                newlyEvicted ??= [];
                newlyEvicted.Add(ticket);
            }
        }

        if (newlyEvicted is null)
        {
            return;
        }

        if (newlyEvicted.Count > 1)
        {
            newlyEvicted.Sort(static (a, b) => a.ToWeight().CompareTo(b.ToWeight()));
        }

        foreach (var ticket in newlyEvicted)
        {
            _onTicketEvicted(ticket);
        }
    }
}
