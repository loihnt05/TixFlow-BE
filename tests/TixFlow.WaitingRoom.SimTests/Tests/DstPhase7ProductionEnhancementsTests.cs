using TixFlow.Application.WaitingRoom;
using TixFlow.WaitingRoom.Core.Control;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Protocol;
using TixFlow.WaitingRoom.Core.Runtime;
using TixFlow.WaitingRoom.Core.Tokens;
using TixFlow.WaitingRoom.SimTests.Simulation;

namespace TixFlow.WaitingRoom.SimTests.Tests;

/// <summary>
/// 1ms-tick Deterministic Simulation Testing (DST) for DVWR-P7 (Koopmans Ch. 9 + AI Control):
/// verifies (1) TAG JoinTimeHistogram top-10 position accuracy vs naive localPos*N on an 8-node
/// cluster, (2) 3-phase Low (Fast-Path) -> HighSurge (AI proactive tighten &amp; revoke) -> Post-Surge
/// Low (hysteresis recovery &amp; fast-path re-enablement) + fault-injected stale fallback, while
/// maintaining 0 invariant violations and Normalized Kendall-Tau tau &lt;= 0.005.
/// </summary>
public sealed class DstPhase7ProductionEnhancementsTests
{
    private const string ValidModelSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly EventSessionKey SessionId = new(Guid.Parse("77777777-7777-4777-8777-777777777777"));

    [Fact]
    public void DstEightNodes_TagHistogramReducesTop10PositionErrorDramaticallyVsNaiveEstimate()
    {
        var config = new SimulationConfig
        {
            RunId = 70_001UL,
            StartingNodeCount = 8,
            TargetUserCount = 0, // Hold queue briefly to compare position estimates
            TotalUserCount = 400,
            NodesAddedRemoved = 0,
            PassExpiryMs = 0,
            EvictionIntervalMs = 500,
            TicketRefreshIntervalMs = 600,
            TicketExpiryMs = 30_000,
        };

        var (clock, network, nodes, routingRandom) = BootstrapEightNodeCluster(config, out _);

        // Enqueue 400 users across the 8 nodes over 4000ms (1 user every 10ms)
        var tickets = new List<(string Subject, NodeId NodeId, WaitingRoomTicket Ticket, string Signed)>();
        for (var i = 0; i < 400; i++)
        {
            clock.AdvanceBy(10);
            DeliverDueMessages(clock, network, nodes);

            var targetId = nodes.Keys.ElementAt(routingRandom.NextInt(0, nodes.Count));
            var resp = nodes[targetId].HandleJoin(new JoinRequest(SessionId, $"hist-u-{i:D3}"));
            Assert.False(resp.FastPathGranted);
            tickets.Add(($"hist-u-{i:D3}", targetId, resp.Ticket!, resp.SignedTicket!));
        }

        // Let QPID stabilize and run 1 synchronized TAG round to disseminate JoinTimeHistogram
        AdvanceAndPump(clock, network, nodes, 300, runTagAtMs: clock.NowUnixMs + 100);

        // Compare Top-10 MAE: TAG Histogram estimate vs Naive (localPos * 8)
        double histAbsErr = 0d;
        double naiveAbsErr = 0d;

        for (var rank = 1; rank <= 10; rank++)
        {
            var entry = tickets[rank - 1];
            var node = nodes[entry.NodeId];
            var localPos = node.Qpid.LocalQueue.GetLocalPosition(entry.Ticket.Identifier) ?? 1;
            var naiveEst = localPos * 8;
            var histEst = node.Tag.EstimateGlobalPosition(entry.Ticket, 8);

            histAbsErr += Math.Abs(histEst - rank);
            naiveAbsErr += Math.Abs(naiveEst - rank);
        }

        var histMae = histAbsErr / 10d;
        var naiveMae = naiveAbsErr / 10d;
        Assert.True(histMae <= 1.0d, $"DST 8-node TAG histogram top-10 MAE should be <= 1.0, got {histMae:F2}.");
        Assert.True(naiveMae >= 3.0d, $"Expected naive localPos*8 top-10 MAE >= 3.0, got {naiveMae:F2}.");
        Assert.True(histMae < naiveMae * 0.25d, $"TAG histogram MAE ({histMae:F2}) must drastically beat naive ({naiveMae:F2}).");
    }

    [Fact]
    public void DstEightNodes_ThreePhaseLowSurgeLowAiControlWithFaultFallbackPreservesFairnessAndInvariants()
    {
        var config = new SimulationConfig
        {
            RunId = 70_002UL,
            StartingNodeCount = 8,
            TargetUserCount = 50,
            TotalUserCount = 300,
            NodesAddedRemoved = 0,
            PassExpiryMs = 3_000,
            EvictionIntervalMs = 500,
            TicketRefreshIntervalMs = 600,
            TicketExpiryMs = 30_000,
        };

        var evictionObservations = new List<QueueOrderObservation>();
        var pendingLeaveQueue = new Queue<(NodeId NodeId, TicketIdentifier TicketId, string Subject)>();
        var signedTickets = new Dictionary<TicketIdentifier, string>();
        long evictSeq = 0;

        var (clock, network, nodes, routingRandom) = BootstrapEightNodeCluster(
            config,
            out var monitor,
            onEvicted: ticket =>
            {
                evictionObservations.Add(new QueueOrderObservation(
                    ticket.Subject,
                    ticket.JoinTimeMs,
                    ++evictSeq));
                pendingLeaveQueue.Enqueue((ticket.NodeId, ticket.Identifier, ticket.Subject));
            });

        var regulator = new AiTrafficRegulator();
        var regConfig = new AiTrafficRegulatorConfig
        {
            Mode = AiControlMode.BoundedAuto,
            ConfiguredDesiredUsers = 50,
            MinDesiredUsers = 10,
            MaxAiTightenFraction = 0.20d,
            RecoveryStepFraction = 0.10d,
            BaseRefreshIntervalMs = 600,
            SurgeRefreshIntervalMs = 1_200,
            MaxFastPathSlots = 16,
            HighSurgeJoinsPerSecondThreshold = 50d,
            HighSurgeHoldRpsThreshold = 40d,
            LowTrafficJoinsPerSecondThreshold = 5d,
            LowTrafficHoldRpsThreshold = 5d,
            RequirePinnedModelForBoundedAuto = true,
        };

        void BroadcastDirective(TrafficControlDecision d)
        {
            foreach (var n in nodes.Values)
            {
                n.Tag.UpdateControlPolicy(
                    d.EffectiveDesiredUsers,
                    d.EffectiveFastPathSlots,
                    d.EffectiveRefreshIntervalMs,
                    d.Regime);
            }
        }

        // --- PHASE 1: Low Traffic (3 Healthy windows) -> Fast-Path Slots enabled ---
        TrafficControlDecision? lowDecision = null;
        for (var w = 0; w < 3; w++)
        {
            AdvanceAndPump(clock, network, nodes, 500, runTagAtMs: clock.NowUnixMs + 200);
            lowDecision = regulator.Evaluate(
                MakeTelemetry(clock.NowUnixMs, nodes),
                MakeForecast(clock.NowUnixMs, 1d, 1d, 1d, 0.5d),
                regConfig);
            BroadcastDirective(lowDecision);
        }

        Assert.Equal(TrafficRegime.Low, lowDecision!.Regime);
        Assert.Equal(16, lowDecision.EffectiveFastPathSlots);

        // Run one TAG cycle so the 16 fast-path slots disseminate to all 8 nodes (2 per node)
        AdvanceAndPump(clock, network, nodes, 500, runTagAtMs: clock.NowUnixMs + 100);
        Assert.Equal(16, nodes.Values.Sum(n => n.Tag.AvailableFastPathSlots));

        // 12 low-traffic users join -> ALL 12 receive immediate Fast-Path Passes!
        var fastPathCount = 0;
        for (var i = 0; i < 12; i++)
        {
            var nodeId = nodes.Keys.ElementAt(i % nodes.Count);
            var res = nodes[nodeId].HandleJoin(new JoinRequest(SessionId, $"low-u-{i:D2}"));
            if (res.FastPathGranted)
            {
                fastPathCount++;
            }
        }

        Assert.Equal(12, fastPathCount);

        // --- PHASE 2: Approaching Flash Surge -> AI revokes fast-path, tightens desired (50 -> 40), stretches refresh ---
        TrafficControlDecision? surgeDecision = null;
        for (var w = 0; w < 2; w++)
        {
            AdvanceAndPump(clock, network, nodes, 300, runTagAtMs: clock.NowUnixMs + 150);
            surgeDecision = regulator.Evaluate(
                MakeTelemetry(clock.NowUnixMs, nodes),
                MakeForecast(clock.NowUnixMs, 120d, 140d, 80d, 55d),
                regConfig);
            BroadcastDirective(surgeDecision);
        }

        Assert.Equal(TrafficRegime.HighSurge, surgeDecision!.Regime);
        Assert.Equal(0, surgeDecision.EffectiveFastPathSlots);
        Assert.Equal(40, surgeDecision.EffectiveDesiredUsers);
        Assert.Equal(1_200, surgeDecision.EffectiveRefreshIntervalMs);
        Assert.Equal(0, nodes.Values.Sum(n => n.Tag.AvailableFastPathSlots));

        // Burst 240 surge users over 2.4s (every 10ms) and verify every single one queues (0 fast-path)
        for (var i = 0; i < 240; i++)
        {
            clock.AdvanceBy(10);
            DeliverDueMessages(clock, network, nodes);
            var targetId = nodes.Keys.ElementAt(routingRandom.NextInt(0, nodes.Count));
            var res = nodes[targetId].HandleJoin(new JoinRequest(SessionId, $"surge-u-{i:D3}"));
            Assert.False(res.FastPathGranted);
            Assert.Equal(1_200L, res.Ticket!.NextRefreshTimeMs - res.Ticket.JoinTimeMs);
            signedTickets[res.Ticket.Identifier] = res.SignedTicket!;
        }

        // --- FAULT INJECTION mid-surge: stale forecast -> deterministic fallback (fastPath=0, safe target=50) ---
        var staleForecast = MakeForecast(clock.NowUnixMs - 200_000, 1d, 1d, 1d, 1d) with
        {
            GeneratedAtUnixMs = clock.NowUnixMs - 200_000,
            ExpiresAtUnixMs = clock.NowUnixMs - 10_000,
        };
        var fallbackDecision = regulator.Evaluate(MakeTelemetry(clock.NowUnixMs, nodes), staleForecast, regConfig);
        Assert.True(fallbackDecision.FallbackToDeterministic);
        Assert.Equal(0, fallbackDecision.EffectiveFastPathSlots);
        Assert.Equal(50, fallbackDecision.EffectiveDesiredUsers);
        BroadcastDirective(fallbackDecision);

        // Drain all 240 queued surge users over TAG rounds + active pass expiry cleanup
        var drainDeadline = clock.NowUnixMs + 45_000L;
        var nextTag = clock.NowUnixMs + 500L;
        var nextCleanup = clock.NowUnixMs + 500L;
        while (evictionObservations.Count < 240 && clock.NowUnixMs < drainDeadline)
        {
            clock.AdvanceBy(1);
            DeliverDueMessages(clock, network, nodes);

            // Exchange newly evicted tickets for Passes (so PassExpiryMs=3000ms releases slots cleanly)
            while (pendingLeaveQueue.Count > 0)
            {
                var (nodeId, ticketId, subject) = pendingLeaveQueue.Dequeue();
                if (signedTickets.TryGetValue(ticketId, out var signed))
                {
                    nodes[nodeId].HandleLeave(new LeaveRequest(signed, SessionId, subject));
                }
            }

            if (clock.NowUnixMs >= nextCleanup)
            {
                foreach (var n in nodes.Values)
                {
                    n.Tag.RunCleanup();
                }

                nextCleanup += 500L;
            }

            if (clock.NowUnixMs >= nextTag)
            {
                foreach (var n in nodes.Values)
                {
                    n.RunEvictionTick();
                }

                nextTag += 500L;
            }

            if (clock.NowUnixMs % 250 == 0 && !network.HasInFlightStructuralMessages)
            {
                monitor.OnTick(clock.NowUnixMs, nodes, network);
            }
        }

        Assert.Equal(240, evictionObservations.Count);
        Assert.Empty(monitor.Violations);

        // Fairness constraint (Koopmans Sec. 2.2): Normalized Kendall-Tau <= 0.005!
        var fairness = KendallTauFairness.Compute(evictionObservations, targetTau: 0.005d);
        Assert.True(
            fairness.NormalizedTau <= 0.005d,
            $"Expected DST Kendall-Tau <= 0.005 across AI regime transitions & fallback, got {fairness.NormalizedTau:E4}.");

        // --- PHASE 3: Post-Surge Low Traffic Recovery -> 3 Healthy windows re-enable Fast-Path ---
        // Wait for remaining passes to expire cleanly
        AdvanceAndPump(clock, network, nodes, 3_500, runTagAtMs: null);
        foreach (var n in nodes.Values)
        {
            n.Tag.RunCleanup();
        }

        TrafficControlDecision? recoveryDecision = null;
        for (var w = 0; w < 3; w++)
        {
            AdvanceAndPump(clock, network, nodes, 500, runTagAtMs: clock.NowUnixMs + 200);
            recoveryDecision = regulator.Evaluate(
                MakeTelemetry(clock.NowUnixMs, nodes),
                MakeForecast(clock.NowUnixMs, 1d, 1d, 1d, 0.5d),
                regConfig);
            BroadcastDirective(recoveryDecision);
        }

        Assert.Equal(TrafficRegime.Low, recoveryDecision!.Regime);
        Assert.True(recoveryDecision.EffectiveFastPathSlots > 0);
        AdvanceAndPump(clock, network, nodes, 500, runTagAtMs: clock.NowUnixMs + 100);
        Assert.True(nodes.Values.Sum(n => n.Tag.AvailableFastPathSlots) > 0);

        // Post-recovery user gets immediate fast-path pass again!
        var postRecoveryJoin = nodes.Values.First(n => n.Tag.AvailableFastPathSlots > 0)
            .HandleJoin(new JoinRequest(SessionId, "post-recovery-user"));
        Assert.True(postRecoveryJoin.FastPathGranted);
        Assert.NotNull(postRecoveryJoin.SignedPass);
    }

    private static (
        ManualSimulationClock Clock,
        SimulatedNetwork Network,
        Dictionary<NodeId, SimulatedNode> Nodes,
        SeededRandom RoutingRandom)
        BootstrapEightNodeCluster(
            SimulationConfig config,
            out SimulationInvariantMonitor monitor,
            Action<WaitingRoomTicket>? onEvicted = null)
    {
        var masterRandom = new SeededRandom(config.RunId);
        var networkRandom = new SeededRandom(masterRandom.NextUInt64());
        var routingRandom = new SeededRandom(masterRandom.NextUInt64());
        var keyBytes = new byte[32];
        for (var i = 0; i < keyBytes.Length; i++)
        {
            keyBytes[i] = (byte)masterRandom.NextInt(0, 256);
        }

        var signer = new HmacTokenSigner("dst-p7", new Dictionary<string, byte[]> { ["dst-p7"] = keyBytes });
        var clock = new ManualSimulationClock(0);
        var network = new SimulatedNetwork(clock, networkRandom, config.MinNetworkLatencyMs, config.MaxNetworkLatencyMs);
        monitor = new SimulationInvariantMonitor(config.MaxAllowedRecoveryWindowMs);

        var nodes = new Dictionary<NodeId, SimulatedNode>();
        for (uint id = 1; id <= (uint)config.StartingNodeCount; id++)
        {
            var nodeId = new NodeId(id);
            var node = new SimulatedNode(
                nodeId,
                clock,
                new SeededRandom(unchecked(config.RunId ^ (id * 0x9E3779B97F4A7C15UL))),
                network,
                signer,
                config,
                onEvicted ?? (_ => { }));
            nodes[nodeId] = node;
        }

        nodes[new NodeId(1)].BootstrapFirst();
        for (uint id = 2; id <= (uint)config.StartingNodeCount; id++)
        {
            nodes[new NodeId(id)].RequestJoin(new NodeId(1));
            AdvanceAndPump(clock, network, nodes, 120, runTagAtMs: null);
        }

        AdvanceAndPump(clock, network, nodes, 200, runTagAtMs: null);
        return (clock, network, nodes, routingRandom);
    }

    private static void AdvanceAndPump(
        ManualSimulationClock clock,
        SimulatedNetwork network,
        Dictionary<NodeId, SimulatedNode> nodes,
        int durationMs,
        long? runTagAtMs)
    {
        var tagFired = false;
        for (var step = 0; step < durationMs; step++)
        {
            clock.AdvanceBy(1);
            DeliverDueMessages(clock, network, nodes);

            if (!tagFired && runTagAtMs.HasValue && clock.NowUnixMs >= runTagAtMs.Value)
            {
                tagFired = true;
                foreach (var n in nodes.Values)
                {
                    n.RunEvictionTick();
                }
            }
        }
    }

    private static void DeliverDueMessages(
        ManualSimulationClock clock,
        SimulatedNetwork network,
        Dictionary<NodeId, SimulatedNode> nodes)
    {
        var due = network.DequeueDueMessages(clock.NowUnixMs);
        foreach (var envelope in due)
        {
            if (nodes.TryGetValue(envelope.To, out var target))
            {
                target.HandleClusterMessage(envelope.Message);
            }
        }
    }

    private static TrafficTelemetrySnapshot MakeTelemetry(long nowMs, Dictionary<NodeId, SimulatedNode> nodes)
    {
        var queueDepth = nodes.Values.Sum(n => n.Qpid.LocalQueue.Count);
        var active = nodes.Values.Sum(n => n.Passes.CountActive(nowMs));
        return new TrafficTelemetrySnapshot(
            TimestampUnixMs: nowMs,
            ObservedJoinsPerSecond: 1d,
            ObservedStatusRps: 2d,
            ObservedHoldRps: 0.5d,
            ObservedJoinSamples: 20,
            ObservedHoldSamples: 20,
            TrafficRequests: 30,
            QueueDepth: queueDepth,
            QueueGrowthPerSecond: 0d,
            ActiveOnSiteCount: active,
            HoldP95Ms: 80d,
            Error5xxRate: 0d,
            Throttle429Rate: 0d,
            DbProbeMs: 15d,
            OutboxLagSeconds: 0.5d,
            WorkerAgeSeconds: 2d,
            BrokerAvailable: true);
    }

    private static AiForecastSignal MakeForecast(long nowMs, double j1, double j5, double j15, double h1)
        => new(
            IsAvailable: true,
            PredictedJoinsPerSecond1m: j1,
            PredictedJoinsPerSecond5m: j5,
            PredictedJoinsPerSecond15m: j15,
            PredictedStatusRps1m: j1 * 2d,
            PredictedHoldRps1m: h1,
            LowerBoundJoinsPerSecond: Math.Max(0d, j1 * 0.85d),
            UpperBoundJoinsPerSecond: j1 * 1.15d,
            Confidence: 0.85d,
            DataQuality: 1.0d,
            ModelVersion: "linear-v1-dst",
            ModelSha256: ValidModelSha256,
            GeneratedAtUnixMs: nowMs,
            ExpiresAtUnixMs: nowMs + 90_000L);
}
