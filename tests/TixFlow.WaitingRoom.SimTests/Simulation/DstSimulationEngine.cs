using TixFlow.Application.WaitingRoom;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Protocol;
using TixFlow.WaitingRoom.Core.Runtime;
using TixFlow.WaitingRoom.Core.Tokens;

namespace TixFlow.WaitingRoom.SimTests.Simulation;

/// <summary>
/// FoundationDB-style 1ms-tick Deterministic Simulation Testing (DST) engine for TixFlow DVWR
/// implementing the exact Koopmans (2024, Sec. 6.1.3) per-millisecond loop:
/// +1ms clock -&gt; invariant check -&gt; deliver cluster messages -&gt; node timers (Eviction, SWIM,
/// Cleanup) -&gt; user CheckIn/Leave &amp; dropouts -&gt; user Join -&gt; cluster churn -&gt; termination check.
/// </summary>
public sealed class DstSimulationEngine
{
    private static readonly EventSessionKey DefaultSessionId =
        new(Guid.Parse("55555555-5555-4555-8555-555555555555"));

    public SimulationResult Run(SimulationConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();

        var masterRandom = new SeededRandom(config.RunId);
        var scheduleRandom = new SeededRandom(masterRandom.NextUInt64());
        var networkRandom = new SeededRandom(masterRandom.NextUInt64());
        var routingRandom = new SeededRandom(masterRandom.NextUInt64());
        var interlaceRandom = new SeededRandom(masterRandom.NextUInt64());
        var signer = CreateClusterSigner(masterRandom);

        var schedule = SimulationEventSchedule.Generate(config, scheduleRandom);
        var clock = new ManualSimulationClock(0);
        var network = new SimulatedNetwork(clock, networkRandom, config.MinNetworkLatencyMs, config.MaxNetworkLatencyMs);
        var monitor = new SimulationInvariantMonitor(config.MaxAllowedRecoveryWindowMs);

        var liveNodes = new Dictionary<NodeId, SimulatedNode>();
        var sortedLiveNodeIds = new List<NodeId>();
        var users = new List<SimulatedUser>(config.TotalUserCount);
        var usersByTicketId = new Dictionary<TicketIdentifier, SimulatedUser>(config.TotalUserCount);
        var checkInQueue = new PriorityQueue<SimulatedUser, (long TickMs, int UserId)>();
        var dropoutQueue = new PriorityQueue<SimulatedUser, (long TickMs, int UserId)>();

        long evictionSequence = 0;
        var nextNodeId = 0U;
        var joinedUsers = 0;
        var completedUsers = 0;
        var droppedOutUsers = 0;
        var churnAppliedCount = 0;
        var lastUserCompletedTickMs = 0L;

        void OnTicketEvicted(WaitingRoomTicket ticket)
        {
            if (usersByTicketId.TryGetValue(ticket.Identifier, out var user))
            {
                user.RecordEvicted(++evictionSequence, ticket.EvictionTimeMs ?? clock.NowUnixMs);
            }
        }

        SimulatedNode CreateNode(NodeId id)
        {
            var nodeSeed = unchecked(config.RunId ^ (id.Value * 0x9E3779B97F4A7C15UL) ^ 0xA5A5A5A5A5A5A5A5UL);
            var node = new SimulatedNode(
                id,
                clock,
                new SeededRandom(nodeSeed),
                network,
                signer,
                config,
                OnTicketEvicted);
            liveNodes[id] = node;
            sortedLiveNodeIds.Add(id);
            sortedLiveNodeIds.Sort();
            return node;
        }

        SimulatedNode PickRandomInitializedNode()
        {
            var initialized = new List<NodeId>(sortedLiveNodeIds.Count);
            foreach (var id in sortedLiveNodeIds)
            {
                if (liveNodes[id].Membership.IsInitialized)
                {
                    initialized.Add(id);
                }
            }

            if (initialized.Count == 0)
            {
                throw new InvalidOperationException("No initialized live nodes remain in the simulated cluster.");
            }

            var chosen = initialized[routingRandom.NextInt(0, initialized.Count)];
            return liveNodes[chosen];
        }

        // Bootstrap initial StartingNodeCount cluster prior to tick 0 so the test starts healthy.
        var bootstrapNode = CreateNode(new NodeId(++nextNodeId));
        bootstrapNode.BootstrapFirst();
        for (var i = 1; i < config.StartingNodeCount; i++)
        {
            var joining = CreateNode(new NodeId(++nextNodeId));
            joining.RequestJoin(bootstrapNode.NodeId);
            DrainBootstrapNetwork(clock, network, liveNodes);
        }

        var baseTickOffsetMs = clock.NowUnixMs;

        void ExecuteClusterMessage(ScheduledClusterMessage item)
        {
            if (liveNodes.TryGetValue(item.To, out var target))
            {
                target.HandleClusterMessage(item.Message);
            }
        }

        void ExecuteUserCheckInAndLeave(SimulatedUser user, long absoluteTickMs)
        {
            if (user.State != SimulatedUserState.Waiting || user.SignedTicket is null)
            {
                return;
            }

            SimulatedNode targetNode;
            if (user.StickyNodeId.HasValue
                && liveNodes.TryGetValue(user.StickyNodeId.Value, out var sticky)
                && sticky.Membership.IsInitialized)
            {
                targetNode = sticky;
            }
            else
            {
                targetNode = PickRandomInitializedNode();
            }

            var checkInResp = targetNode.HandleCheckIn(
                new CheckInRequest(user.SignedTicket, DefaultSessionId, user.Subject));
            user.RecordCheckIn(checkInResp);

            if (checkInResp.CanLeave)
            {
                var leaveResp = targetNode.HandleLeave(
                    new LeaveRequest(checkInResp.SignedTicket, DefaultSessionId, user.Subject));
                user.RecordLeft(leaveResp, absoluteTickMs);
                completedUsers++;
                lastUserCompletedTickMs = absoluteTickMs - baseTickOffsetMs;
            }
            else
            {
                checkInQueue.Enqueue(user, (user.NextCheckInTickMs, user.UserId));
            }
        }

        void ExecuteUserJoin(ScheduledUserArrival arrival, long absoluteTickMs)
        {
            var user = new SimulatedUser(arrival);
            var targetNode = PickRandomInitializedNode();
            var joinResp = targetNode.HandleJoin(new JoinRequest(DefaultSessionId, user.Subject));
            user.RecordJoined(joinResp, absoluteTickMs);
            users.Add(user);
            joinedUsers++;

            if (joinResp.Ticket is not null)
            {
                usersByTicketId[joinResp.Ticket.Identifier] = user;
                checkInQueue.Enqueue(user, (user.NextCheckInTickMs, user.UserId));
                if (user.WillDropOut && user.DropoutTickMs.HasValue)
                {
                    dropoutQueue.Enqueue(user, (baseTickOffsetMs + user.DropoutTickMs.Value, user.UserId));
                }
            }
            else if (user.State == SimulatedUserState.Completed)
            {
                completedUsers++;
                lastUserCompletedTickMs = absoluteTickMs - baseTickOffsetMs;
            }
        }

        void ExecuteClusterChurn(ScheduledClusterChurn churn, long absoluteTickMs)
        {
            churnAppliedCount++;
            if (churn.Kind == ClusterChurnKind.NodeCrash && sortedLiveNodeIds.Count > 1)
            {
                var victimIndex = routingRandom.NextInt(0, sortedLiveNodeIds.Count);
                var victimId = sortedLiveNodeIds[victimIndex];
                sortedLiveNodeIds.RemoveAt(victimIndex);
                liveNodes.Remove(victimId);
                network.MarkNodeCrashed(victimId);
                monitor.NotifyClusterChurn(absoluteTickMs);
            }
            else
            {
                var bootstrapPeer = PickRandomInitializedNode();
                var joining = CreateNode(new NodeId(++nextNodeId));
                joining.RequestJoin(bootstrapPeer.NodeId);
                monitor.NotifyClusterChurn(absoluteTickMs);
            }
        }

        var completed = false;
        var timedOut = false;

        // Main 1ms-tick simulation loop (Koopmans 2024, Sec. 6.1.3)
        for (long relativeTick = 1; relativeTick <= config.MaxSimulationDurationMs; relativeTick++)
        {
            // Step 1: Advance simulated clock by +1ms
            var absoluteTick = baseTickOffsetMs + relativeTick;
            clock.AdvanceTo(absoluteTick);

            // Step 2: Check invariants on every tick
            monitor.OnTick(absoluteTick, liveNodes, network);

            // Step 3: Gather due cluster messages, due dropouts, due user CheckIns, and due user Joins
            var dueMessages = network.DequeueDueMessages(absoluteTick);

            while (dropoutQueue.TryPeek(out var droppingUser, out var dropKey) && dropKey.TickMs <= absoluteTick)
            {
                dropoutQueue.Dequeue();
                if (droppingUser.State == SimulatedUserState.Waiting)
                {
                    droppingUser.MarkDroppedOut();
                    droppedOutUsers++;
                }
            }

            List<SimulatedUser>? dueCheckIns = null;
            while (checkInQueue.TryPeek(out var waitingUser, out var checkKey) && checkKey.TickMs <= absoluteTick)
            {
                checkInQueue.Dequeue();
                if (waitingUser.State == SimulatedUserState.Waiting)
                {
                    dueCheckIns ??= [];
                    dueCheckIns.Add(waitingUser);
                }
            }

            var dueArrivals = schedule.GetArrivalsAtTick(relativeTick);

            if (config.InterlaceMessages)
            {
                InterlacedTickDispatcher.Dispatch(
                    interlaceRandom,
                    dueMessages,
                    dueCheckIns,
                    dueArrivals,
                    absoluteTick,
                    ExecuteClusterMessage,
                    ExecuteUserCheckInAndLeave,
                    ExecuteUserJoin);
            }
            else
            {
                // Step 3: Deliver scheduled cluster messages due at this millisecond
                foreach (var msg in dueMessages)
                {
                    ExecuteClusterMessage(msg);
                }
            }

            // Step 4: Run per-node timers (Eviction synchronized, SWIM fault detection, Expiry cleanup,
            // plus bootstrap join retry if a newly added node's chosen bootstrap peer crashed in flight)
            var triggerEvictionThisTick = relativeTick % config.EvictionIntervalMs == 0;
            var retryBootstrapJoinThisTick = relativeTick % config.FaultDetectionPeriodMs == 0;
            for (var i = 0; i < sortedLiveNodeIds.Count; i++)
            {
                var node = liveNodes[sortedLiveNodeIds[i]];
                if (!node.Membership.IsInitialized)
                {
                    if (retryBootstrapJoinThisTick)
                    {
                        var peer = PickRandomInitializedNode();
                        node.RequestJoin(peer.NodeId);
                    }

                    continue;
                }

                if (triggerEvictionThisTick)
                {
                    node.RunEvictionTick();
                }

                node.RunSwimTick(absoluteTick);
                node.RunCleanupTick(absoluteTick);
            }

            // Step 5 & 6: User CheckIn/Leave followed by new user Joins (standard non-interlaced order)
            if (!config.InterlaceMessages)
            {
                if (dueCheckIns is not null)
                {
                    foreach (var user in dueCheckIns)
                    {
                        ExecuteUserCheckInAndLeave(user, absoluteTick);
                    }
                }

                foreach (var arrival in dueArrivals)
                {
                    ExecuteUserJoin(arrival, absoluteTick);
                }
            }

            // Step 7: Trigger scheduled cluster churn (NodeCrash / NodeJoin)
            var dueChurn = schedule.GetChurnAtTick(relativeTick);
            foreach (var churn in dueChurn)
            {
                ExecuteClusterChurn(churn, absoluteTick);
            }

            // Step 8: Termination check
            var allUsersAccountedFor =
                joinedUsers == config.TotalUserCount
                && (completedUsers + droppedOutUsers) == config.TotalUserCount
                && churnAppliedCount == schedule.ChurnEvents.Count;

            if (allUsersAccountedFor)
            {
                var allQueuesEmpty = AreAllQueuesAndEvictionsEmpty(liveNodes);
                if (allQueuesEmpty
                    && !network.HasInFlightStructuralMessages
                    && !monitor.InRecoveryGraceWindow
                    && AreAllLiveNodesInitialized(liveNodes))
                {
                    monitor.VerifyFinalQuiescence(absoluteTick, liveNodes);
                    completed = true;
                    break;
                }
            }
        }

        if (!completed)
        {
            timedOut = true;
            monitor.VerifyFinalQuiescence(clock.NowUnixMs, liveNodes);
            var diag = BuildTimeoutDiagnostic(liveNodes, network);
            var result = BuildResult(
                config,
                completed,
                timedOut,
                lastUserCompletedTickMs,
                joinedUsers,
                completedUsers,
                droppedOutUsers,
                users,
                liveNodes,
                network,
                monitor);
            var withDiag = result.InvariantViolations.ToList();
            withDiag.Insert(0, diag);
            return result with { InvariantViolations = withDiag };
        }

        return BuildResult(
            config,
            completed,
            timedOut,
            lastUserCompletedTickMs,
            joinedUsers,
            completedUsers,
            droppedOutUsers,
            users,
            liveNodes,
            network,
            monitor);
    }

    private static void DrainBootstrapNetwork(
        ManualSimulationClock clock,
        SimulatedNetwork network,
        Dictionary<NodeId, SimulatedNode> liveNodes)
    {
        var guard = 0;
        while (network.InFlightCount > 0)
        {
            if (++guard > 50_000)
            {
                throw new InvalidOperationException("Cluster bootstrap exceeded maximum message delivery steps.");
            }

            clock.AdvanceBy(1);
            var due = network.DequeueDueMessages(clock.NowUnixMs);
            foreach (var msg in due)
            {
                if (liveNodes.TryGetValue(msg.To, out var node))
                {
                    node.HandleClusterMessage(msg.Message);
                }
            }
        }
    }

    private static bool AreAllQueuesAndEvictionsEmpty(Dictionary<NodeId, SimulatedNode> liveNodes)
    {
        foreach (var node in liveNodes.Values)
        {
            if (node.Qpid.LocalQueue.Count > 0 || node.Qpid.EvictedTickets.Count > 0)
            {
                return false;
            }
        }

        return true;
    }

    private static bool AreAllLiveNodesInitialized(Dictionary<NodeId, SimulatedNode> liveNodes)
    {
        foreach (var node in liveNodes.Values)
        {
            if (!node.Membership.IsInitialized || node.Membership.IsWaitingForParentElection)
            {
                return false;
            }
        }

        return true;
    }

    private static string BuildTimeoutDiagnostic(
        Dictionary<NodeId, SimulatedNode> liveNodes,
        SimulatedNetwork network)
    {
        var nodeStates = liveNodes
            .OrderBy(kv => kv.Key)
            .Select(kv =>
            {
                var q = kv.Value.Qpid;
                return $"N{kv.Key}(P={q.Parent?.ToString() ?? "null"},Q={q.LocalQueue.Count},Ev={q.EvictedTickets.Count},PendDM={q.PendingDeleteMinCount},Min={q.LocalQueue.PeekMinWeight()?.JoinTimeMs.ToString() ?? "null"})";
            });
        var msgSummary = string.Join(
            ", ",
            network.PeekAllInFlight()
                .GroupBy(m => $"{m.Message.GetType().Name}({m.From}->{m.To})")
                .Select(g => $"{g.Key}x{g.Count()}"));
        return $"TIMEOUT InFlight={network.InFlightCount} Structural={network.HasInFlightStructuralMessages} Msgs=[{msgSummary}] Nodes=[{string.Join(", ", nodeStates)}]";
    }

    private static HmacTokenSigner CreateClusterSigner(IDeterministicRandom random)
    {
        var keyBytes = new byte[32];
        for (var i = 0; i < keyBytes.Length; i += 8)
        {
            var value = random.NextUInt64();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(keyBytes.AsSpan(i, 8), value);
        }

        return new HmacTokenSigner("dst-k1", new Dictionary<string, byte[]> { ["dst-k1"] = keyBytes });
    }

    private static SimulationResult BuildResult(
        SimulationConfig config,
        bool completed,
        bool timedOut,
        long lastUserCompletedTickMs,
        int joinedUsers,
        int completedUsers,
        int droppedOutUsers,
        List<SimulatedUser> users,
        Dictionary<NodeId, SimulatedNode> liveNodes,
        SimulatedNetwork network,
        SimulationInvariantMonitor monitor)
    {
        var finishedUsers = users
            .Where(u => u.State == SimulatedUserState.Completed && u.CurrentTicket is not null)
            .ToList();

        var evictionObservations = finishedUsers
            .Select(u => new QueueOrderObservation(
                EntryId: u.CurrentTicket!.Identifier.ToString(),
                JoinedAtOrder: u.CurrentTicket!.JoinTimeMs,
                AdmittedAtOrder: u.EvictionSequence ?? u.ActualEvictedTickMs ?? 0L))
            .ToList();

        var leaveObservations = finishedUsers
            .Select(u => new QueueOrderObservation(
                EntryId: u.CurrentTicket!.Identifier.ToString(),
                JoinedAtOrder: u.CurrentTicket!.JoinTimeMs,
                AdmittedAtOrder: u.ActualLeaveTickMs ?? 0L))
            .ToList();

        var evictionFairness = KendallTauFairness.Compute(evictionObservations, config.TargetKendallTau);
        var leaveFairness = KendallTauFairness.Compute(leaveObservations, config.TargetKendallTau);

        var totalRequeues = users.Sum(u => u.FailoverRequeueCount);
        var totalMonotonicViolations = users.Sum(u => u.MonotonicPositionViolations);
        var conflictRebuilds = liveNodes.Values.Sum(n => n.Membership.ConflictRebuildCount);

        return new SimulationResult(
            RunId: config.RunId,
            Config: config,
            Completed: completed,
            TimedOut: timedOut,
            DrainTimeMs: lastUserCompletedTickMs,
            TotalUsersJoined: joinedUsers,
            TotalUsersCompleted: completedUsers,
            TotalUsersDroppedOut: droppedOutUsers,
            TotalFailoverRequeues: totalRequeues,
            TotalMonotonicPositionViolations: totalMonotonicViolations,
            FinalLiveNodeCount: liveNodes.Count,
            ConflictRebuildCount: conflictRebuilds,
            TotalClusterMessagesSent: network.TotalMessagesSent,
            TotalClusterMessagesDelivered: network.TotalMessagesDelivered,
            TotalClusterMessagesDropped: network.TotalMessagesDropped,
            TotalTickInvariantChecks: monitor.TotalTickChecks,
            TotalQuiescentInvariantChecks: monitor.TotalQuiescentChecks,
            MaxObservedRecoveryWindowMs: monitor.MaxObservedRecoveryWindowMs,
            MaxConcurrentActivePasses: monitor.MaxConcurrentActivePasses,
            EvictionFairness: evictionFairness,
            LeaveFairness: leaveFairness,
            InvariantViolations: monitor.Violations.ToList());
    }
}
