using TixFlow.WaitingRoom.Core.Eviction;
using TixFlow.WaitingRoom.Core.Membership;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Protocol;
using TixFlow.WaitingRoom.Core.Qpid;
using TixFlow.WaitingRoom.Core.Runtime;
using TixFlow.WaitingRoom.Core.Tokens;
using TixFlow.WaitingRoom.Node.Configuration;
using TixFlow.WaitingRoom.Node.Contracts;

namespace TixFlow.WaitingRoom.Node.Cluster;

/// <summary>
/// Thread-safe per-<see cref="EventSessionKey"/> runtime actor hosting the deterministic
/// DVWR Core engines (QPID, TAG, ActivePassRegistry, SWIM, Dynamic Membership) for a single
/// event session inside a <c>TixFlow.WaitingRoom.Node</c> process.
/// </summary>
public sealed class SessionWaitingRoomInstance
{
    private readonly object _gate = new();
    private readonly ISimulationClock _clock;
    private readonly IDeterministicRandom _random;
    private readonly ITokenSigner _signer;
    private readonly NodeRuntimeOptions _options;

    private readonly QpidNodeEngine _qpid;
    private readonly ActivePassRegistry _passes;
    private readonly TagEvictionEngine _tag;
    private readonly SwimFaultDetector _swim;
    private readonly MembershipEngine _membership;

    public SessionWaitingRoomInstance(
        EventSessionKey sessionId,
        NodeId selfId,
        ISimulationClock clock,
        IDeterministicRandom random,
        INodeTransport transport,
        ITokenSigner signer,
        NodeRuntimeOptions options,
        int? desiredUserCountOverride = null)
    {
        SessionId = sessionId;
        SelfId = selfId;
        _clock = clock;
        _random = random;
        _signer = signer;
        _options = options;

        _qpid = new QpidNodeEngine(selfId, clock, transport);
        _passes = new ActivePassRegistry();
        _tag = new TagEvictionEngine(
            _qpid,
            _passes,
            clock,
            transport,
            desiredUserCountOverride ?? options.DefaultDesiredUserCount,
            options.IncludeUnclaimedEvictedInActiveCount,
            options.TicketRefreshIntervalMs);
        _swim = new SwimFaultDetector(selfId, clock, random, transport, options.FaultDetectionTimeoutMs);
        _membership = new MembershipEngine(_qpid, _swim, transport, _tag);
        _tag.SetClusterMembersProvider(() => _membership.CurrentTree.Nodes);
    }

    public EventSessionKey SessionId { get; }

    public NodeId SelfId { get; }

    public void InitializeStandalone()
    {
        lock (_gate)
        {
            if (!_membership.IsInitialized)
            {
                _membership.InitializeAsBootstrapNode();
            }
        }
    }

    /// <summary>
    /// Deterministically initializes this session across an already-discovered peer set so
    /// every node agrees on the identical starting spanning tree (iteration 1) and exchanges
    /// initial QPID weights immediately.
    /// </summary>
    public void InitializeWithKnownPeers(IReadOnlyList<NodeId> orderedPeers)
    {
        ArgumentNullException.ThrowIfNull(orderedPeers);
        lock (_gate)
        {
            if (_membership.IsInitialized)
            {
                return;
            }

            if (orderedPeers.Count <= 1)
            {
                _membership.InitializeAsBootstrapNode();
                return;
            }

            var initialTree = SpanningTree.ReconstructFromScratch(orderedPeers, iterationNumber: 1UL);
            _membership.HandleTreeUpdate(
                new MembershipTreeUpdateMessage(SelfId, initialTree, MembershipChangeKind.Add, SelfId));
        }
    }

    public void RequestJoin(NodeId bootstrapPeer)
    {
        lock (_gate)
        {
            if (!_membership.IsInitialized)
            {
                _membership.RequestJoinCluster(bootstrapPeer);
            }
        }
    }

    public void InitiateAddPeer(NodeId joiningPeer)
    {
        lock (_gate)
        {
            if (_membership.IsInitialized)
            {
                _membership.InitiateAddNode(joiningPeer);
            }
        }
    }

    public void UpdateDesiredUserCount(int desiredUserCount)
    {
        lock (_gate)
        {
            _tag.UpdateDesiredUserCount(desiredUserCount);
        }
    }

    public void UpdateControlPolicy(
        int desiredUserCount,
        int fastPathSlotBudget,
        int? refreshIntervalMs = null,
        TrafficRegime? trafficRegime = null)
    {
        lock (_gate)
        {
            _tag.UpdateControlPolicy(desiredUserCount, fastPathSlotBudget, refreshIntervalMs, trafficRegime);
        }
    }

    public ClusterJoinResponseDto HandleJoin(string subject, int? desiredUserCountOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);

        lock (_gate)
        {
            if (desiredUserCountOverride.HasValue && desiredUserCountOverride.Value >= 0)
            {
                _tag.UpdateDesiredUserCount(desiredUserCountOverride.Value);
            }

            if (!_membership.IsInitialized)
            {
                _membership.InitializeAsBootstrapNode();
            }

            var now = _clock.NowUnixMs;
            var ticketId = _random.NextTicketIdentifier();

            // DVWR-P7B (Koopmans Sec. 9.2): frictionless low-traffic bypass when local queue is
            // empty and TAG has allocated a fast-path slot to this node.
            if (_tag.TryConsumeFastPathSlot())
            {
                var passExpiryMs = now + _options.PassExpiryMs;
                var fastPass = WaitingRoomPass.CreateFastPath(
                    ticketId,
                    SessionId,
                    subject,
                    SelfId,
                    now,
                    passExpiryMs);

                _passes.RegisterOrRefresh(fastPass);
                var signedPass = _signer.SignPass(fastPass);

                return new ClusterJoinResponseDto(
                    NodeId: SelfId.Value,
                    QueueId: fastPass.Identifier.Value,
                    EventSessionId: SessionId.Value,
                    Status: "Admitted",
                    FastPathGranted: true,
                    SignedTicket: null,
                    SignedPass: signedPass,
                    PositionEstimate: 0,
                    JoinTimeMs: now,
                    NextRefreshTimeMs: now + _tag.EffectiveRefreshIntervalMs,
                    ExpiresAtUnixMs: fastPass.ExpiryTimeMs,
                    EstimatedWaitSeconds: 0,
                    TrafficRegime: _tag.CurrentTrafficRegime);
            }

            var clusterSize = Math.Max(1, _membership.CurrentTree.Nodes.Count);
            var estimatedPos = _tag.EstimatePositionForNewJoin(now, clusterSize);
            var refreshIntervalMs = _tag.EffectiveRefreshIntervalMs;
            var expiryDurationMs = Math.Max(_options.TicketExpiryMs, refreshIntervalMs * 3);

            var ticket = new WaitingRoomTicket(
                Identifier: ticketId,
                EventSessionId: SessionId,
                Subject: subject,
                JoinTimeMs: now,
                NextRefreshTimeMs: now + refreshIntervalMs,
                ExpiryTimeMs: now + expiryDurationMs,
                NodeId: SelfId,
                PreviousPositionEstimate: estimatedPos,
                EvictionTimeMs: null);

            _qpid.Insert(ticket);
            var signed = _signer.SignTicket(ticket);

            return new ClusterJoinResponseDto(
                NodeId: SelfId.Value,
                QueueId: ticket.Identifier.Value,
                EventSessionId: SessionId.Value,
                Status: "Waiting",
                FastPathGranted: false,
                SignedTicket: signed,
                SignedPass: null,
                PositionEstimate: estimatedPos,
                JoinTimeMs: ticket.JoinTimeMs,
                NextRefreshTimeMs: ticket.NextRefreshTimeMs,
                ExpiresAtUnixMs: ticket.ExpiryTimeMs,
                EstimatedWaitSeconds: _tag.EstimateWaitSeconds(estimatedPos),
                TrafficRegime: _tag.CurrentTrafficRegime);
        }
    }

    public (ClusterCheckInResponseDto? Response, TokenVerificationError Error) HandleCheckIn(
        string signedTicket,
        string expectedSubject)
    {
        lock (_gate)
        {
            var now = _clock.NowUnixMs;
            var verification = _signer.VerifyTicket(signedTicket, now, SessionId, expectedSubject);
            if (!verification.IsValid || verification.Value is null)
            {
                return (null, verification.Error);
            }

            if (!_membership.IsInitialized)
            {
                _membership.InitializeAsBootstrapNode();
            }

            var ticket = verification.Value;
            var refreshIntervalMs = _tag.EffectiveRefreshIntervalMs;
            var expiryDurationMs = Math.Max(_options.TicketExpiryMs, refreshIntervalMs * 3);

            // 1. Ticket already evicted on this node -> signal CanLeave so Interface exchanges for Pass.
            if (_qpid.EvictedTickets.TryGetValue(ticket.Identifier, out var evicted))
            {
                var refreshedEvicted = ticket.WithRefresh(
                    nextRefreshTimeMs: now + refreshIntervalMs,
                    expiryTimeMs: now + expiryDurationMs,
                    nodeId: SelfId,
                    currentPositionEstimate: 0,
                    evictionTimeMs: evicted.EvictionTimeMs);

                return (new ClusterCheckInResponseDto(
                    NodeId: SelfId.Value,
                    QueueId: refreshedEvicted.Identifier.Value,
                    EventSessionId: SessionId.Value,
                    Status: "Evicted",
                    SignedTicket: _signer.SignTicket(refreshedEvicted),
                    PositionEstimate: 0,
                    NextRefreshTimeMs: refreshedEvicted.NextRefreshTimeMs,
                    ExpiresAtUnixMs: refreshedEvicted.ExpiryTimeMs,
                    CanLeave: true,
                    RequeuedOnFailover: false,
                    EstimatedWaitSeconds: 0,
                    TrafficRegime: _tag.CurrentTrafficRegime), TokenVerificationError.None);
            }

            var clusterSize = Math.Max(1, _membership.CurrentTree.Nodes.Count);
            var rawEstimate = _tag.EstimateGlobalPosition(ticket, clusterSize);

            // 2. Present in local queue -> refresh expiry in place.
            if (_qpid.LocalQueue.Contains(ticket.Identifier))
            {
                var refreshed = ticket.WithRefresh(
                    nextRefreshTimeMs: now + refreshIntervalMs,
                    expiryTimeMs: now + expiryDurationMs,
                    nodeId: SelfId,
                    currentPositionEstimate: rawEstimate,
                    evictionTimeMs: null);

                _qpid.LocalQueue.TryRefreshTicket(refreshed);
                return (new ClusterCheckInResponseDto(
                    NodeId: SelfId.Value,
                    QueueId: refreshed.Identifier.Value,
                    EventSessionId: SessionId.Value,
                    Status: "Waiting",
                    SignedTicket: _signer.SignTicket(refreshed),
                    PositionEstimate: refreshed.PreviousPositionEstimate,
                    NextRefreshTimeMs: refreshed.NextRefreshTimeMs,
                    ExpiresAtUnixMs: refreshed.ExpiryTimeMs,
                    CanLeave: false,
                    RequeuedOnFailover: false,
                    EstimatedWaitSeconds: _tag.EstimateWaitSeconds(refreshed.PreviousPositionEstimate),
                    TrafficRegime: _tag.CurrentTrafficRegime), TokenVerificationError.None);
            }

            // 3. Not found locally -> transparent failover re-queue preserving cryptographically signed JoinTimeMs!
            var requeued = ticket.WithRefresh(
                nextRefreshTimeMs: now + refreshIntervalMs,
                expiryTimeMs: now + expiryDurationMs,
                nodeId: SelfId,
                currentPositionEstimate: rawEstimate,
                evictionTimeMs: null);

            _qpid.Insert(requeued);
            return (new ClusterCheckInResponseDto(
                NodeId: SelfId.Value,
                QueueId: requeued.Identifier.Value,
                EventSessionId: SessionId.Value,
                Status: "Waiting",
                SignedTicket: _signer.SignTicket(requeued),
                PositionEstimate: requeued.PreviousPositionEstimate,
                NextRefreshTimeMs: requeued.NextRefreshTimeMs,
                ExpiresAtUnixMs: requeued.ExpiryTimeMs,
                CanLeave: false,
                RequeuedOnFailover: true,
                EstimatedWaitSeconds: _tag.EstimateWaitSeconds(requeued.PreviousPositionEstimate),
                TrafficRegime: _tag.CurrentTrafficRegime), TokenVerificationError.None);
        }
    }

    public (ClusterLeaveResponseDto? Response, TokenVerificationError TokenError, bool NotEvicted) HandleLeave(
        string signedTicket,
        string expectedSubject)
    {
        lock (_gate)
        {
            var now = _clock.NowUnixMs;
            var verification = _signer.VerifyTicket(signedTicket, now, SessionId, expectedSubject);
            if (!verification.IsValid || verification.Value is null)
            {
                return (null, verification.Error, false);
            }

            var ticket = verification.Value;
            if (!_qpid.TryClaimEvictedTicket(ticket.Identifier, out var evicted) || evicted is null)
            {
                return (null, TokenVerificationError.None, true);
            }

            var pass = WaitingRoomPass.CreateFromEvictedTicket(
                evicted,
                issuingNodeId: SelfId,
                passCreationTimeMs: now,
                expiryTimeMs: now + _options.PassExpiryMs);

            _passes.RegisterOrRefresh(pass);
            var signedPass = _signer.SignPass(pass);

            return (new ClusterLeaveResponseDto(
                NodeId: SelfId.Value,
                TicketId: pass.Identifier.Value,
                EventSessionId: SessionId.Value,
                SignedPass: signedPass,
                QueueJoinTimeMs: pass.QueueJoinTimeMs,
                EvictionTimeMs: pass.EvictionTimeMs,
                PassCreationTimeMs: pass.PassCreationTimeMs,
                ExpiresAtUnixMs: pass.ExpiryTimeMs), TokenVerificationError.None, false);
        }
    }

    public (bool Removed, TokenVerificationError Error) HandleAbandon(
        string signedTicket,
        string expectedSubject)
    {
        lock (_gate)
        {
            var verification = _signer.VerifyTicket(signedTicket, _clock.NowUnixMs, SessionId, expectedSubject);
            if (!verification.IsValid || verification.Value is null)
            {
                return (false, verification.Error);
            }

            var id = verification.Value.Identifier;
            var removedQueue = _qpid.RemoveLocal(id, out _);
            var removedEvicted = _qpid.TryClaimEvictedTicket(id, out _);
            return (removedQueue || removedEvicted, TokenVerificationError.None);
        }
    }

    public (ClusterPassRefreshResponseDto? Response, TokenVerificationError Error) HandlePassRefresh(
        string signedPass,
        string expectedSubject)
    {
        lock (_gate)
        {
            var now = _clock.NowUnixMs;
            var verification = _signer.VerifyPass(signedPass, now, SessionId, expectedSubject);
            if (!verification.IsValid || verification.Value is null)
            {
                return (null, verification.Error);
            }

            var refreshed = verification.Value.WithRefresh(now + _options.PassExpiryMs, SelfId);
            _passes.RegisterOrRefresh(refreshed);
            return (new ClusterPassRefreshResponseDto(
                SelfId.Value,
                _signer.SignPass(refreshed),
                refreshed.ExpiryTimeMs), TokenVerificationError.None);
        }
    }

    public bool HandlePassRelease(TicketIdentifier ticketId)
    {
        lock (_gate)
        {
            var releasedPass = _passes.Release(ticketId);
            var releasedEvicted = _qpid.TryClaimEvictedTicket(ticketId, out _);
            return releasedPass || releasedEvicted;
        }
    }

    public void HandleClusterMessage(INodeMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        lock (_gate)
        {
            switch (message)
            {
                case MembershipJoinRequestMessage or MembershipTreeUpdateMessage:
                    _membership.HandleMessage(message);
                    break;
                case SwimPingMessage or SwimAckMessage:
                    _swim.HandleMessage(message);
                    break;
                case TagAggregateRequestMessage or TagAggregateResponseMessage or TagDisseminationMessage:
                    _tag.HandleMessage(message);
                    break;
                case QpidUpdateMessage qpidUpdate:
                    _membership.RouteQpidUpdate(qpidUpdate);
                    break;
                default:
                    _qpid.HandleMessage(message);
                    break;
            }
        }
    }

    public void RunEvictionTick()
    {
        lock (_gate)
        {
            if (_membership.IsInitialized)
            {
                _tag.TriggerEviction();
            }
        }
    }

    public void RunSwimProbeTick()
    {
        lock (_gate)
        {
            if (_membership.IsInitialized)
            {
                _swim.ProbeNextPeer();
            }
        }
    }

    public IReadOnlyList<NodeId> RunSwimTimeoutTick()
    {
        lock (_gate)
        {
            return _membership.IsInitialized
                ? _membership.ProcessSwimTimeouts()
                : [];
        }
    }

    public NodeCleanupSummary RunCleanupTick()
    {
        lock (_gate)
        {
            return _tag.RunCleanup();
        }
    }

    public SessionStatusDto GetStatusSnapshot()
    {
        lock (_gate)
        {
            var now = _clock.NowUnixMs;
            var snapshot = _tag.LatestClusterSnapshot;
            return new SessionStatusDto(
                EventSessionId: SessionId.Value,
                NodeId: SelfId.Value,
                IsInitialized: _membership.IsInitialized,
                IsWaitingForParentElection: _membership.IsWaitingForParentElection,
                TreeIteration: _membership.CurrentTree.IterationNumber,
                Members: _membership.CurrentTree.Nodes.Select(n => n.Value).ToArray(),
                Neighbors: _qpid.WeightTable.GetOrderedNeighbors().Select(n => n.Value).ToArray(),
                IsRoot: _qpid.IsRoot,
                ParentNodeId: _qpid.Parent?.Value,
                LocalQueueCount: _qpid.LocalQueue.Count,
                EvictedCount: _qpid.EvictedTickets.Count,
                ActivePassCount: _passes.CountActive(now),
                DesiredUserCount: _tag.DesiredUserCount,
                ConflictRebuildCount: _membership.ConflictRebuildCount,
                AvailableFastPathSlots: _tag.AvailableFastPathSlots,
                FastPathSlotBudget: _tag.FastPathSlotBudget,
                EffectiveRefreshIntervalMs: _tag.EffectiveRefreshIntervalMs,
                TrafficRegime: _tag.CurrentTrafficRegime,
                ObservedEvictionRatePerSecond: _tag.ObservedEvictionRatePerSecond,
                GlobalWaitingEstimate: snapshot?.GlobalCounts.WaitingQueueCount,
                GlobalActiveEstimate: snapshot?.GlobalCounts.ActiveOnSiteCount);
        }
    }
}
