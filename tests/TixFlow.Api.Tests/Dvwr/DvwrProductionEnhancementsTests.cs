using TixFlow.WaitingRoom.Core.Control;
using TixFlow.WaitingRoom.Core.Eviction;
using TixFlow.WaitingRoom.Core.Membership;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Protocol;
using TixFlow.WaitingRoom.Core.Qpid;
using TixFlow.WaitingRoom.Core.Runtime;
using TixFlow.WaitingRoom.Core.Tokens;

namespace TixFlow.Api.Tests.Dvwr;

/// <summary>
/// Unit &amp; protocol verification for DVWR-P7 production enhancements:
/// (7A) TAG JoinTimeHistogram global position estimation &amp; dynamic EMA ETA,
/// (7B) Low-traffic Fast-path User Slots allocation &amp; instant revocation,
/// (7C) Deterministic AI Traffic Regime Classifier &amp; Bounded Regulator (HighSurge / Normal / Low,
/// hysteresis, Shadow/Advisory/BoundedAuto, hard guardrail, and fault-injected fallback).
/// </summary>
public sealed class DvwrProductionEnhancementsTests
{
    private const string ValidPinSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public void JoinTimeHistogram_MergePreservesExactTotalAndDramaticallyReducesTop10ErrorVsNaive()
    {
        // 800 users distributed unevenly across 8 nodes
        var rng = new SeededRandom(707);
        var perNode = Enumerable.Range(0, 8).Select(_ => new List<long>()).ToArray();
        var allUsers = new List<(long JoinTimeMs, int NodeIdx)>(800);

        for (var i = 0; i < 800; i++)
        {
            long joinTimeMs = 1_000_000L + (i * 15L);
            // Skew early users slightly toward nodes 0..2 to stress naive localPos * N
            var nodeIdx = i < 20 ? rng.NextInt(0, 3) : rng.NextInt(0, 8);
            perNode[nodeIdx].Add(joinTimeMs);
            allUsers.Add((joinTimeMs, nodeIdx));
        }

        // Build per-node histograms and merge them as in a TAG spanning tree fan-in
        var merged = JoinTimeHistogram.Empty;
        for (var n = 0; n < 8; n++)
        {
            perNode[n].Sort();
            var localHist = JoinTimeHistogram.FromSortedJoinTimes(perNode[n]);
            merged = JoinTimeHistogram.Merge(merged, localHist);
        }

        Assert.Equal(800, merged.TotalCount);
        Assert.Equal(800, merged.Buckets.Sum());
        Assert.Equal(JoinTimeHistogram.DefaultHeadSampleSize, merged.HeadJoinTimesMs.Count);

        // Measure Top-10 MAE: TAG Histogram vs Naive (localPos * 8)
        double histogramTop10AbsErr = 0d;
        double naiveTop10AbsErr = 0d;
        for (var globalRank = 1; globalRank <= 10; globalRank++)
        {
            var (joinTime, nodeIdx) = allUsers[globalRank - 1];
            var localPos = perNode[nodeIdx].IndexOf(joinTime) + 1;
            var naiveEst = localPos * 8;
            var histEst = merged.EstimatePosition(joinTime);

            histogramTop10AbsErr += Math.Abs(histEst - globalRank);
            naiveTop10AbsErr += Math.Abs(naiveEst - globalRank);
        }

        var histMae = histogramTop10AbsErr / 10d;
        var naiveMae = naiveTop10AbsErr / 10d;

        Assert.True(histMae <= 1.0d, $"Expected TAG histogram top-10 MAE <= 1.0, got {histMae:F2}.");
        Assert.True(naiveMae >= 10.0d, $"Expected naive localPos*N top-10 MAE >= 10.0, got {naiveMae:F2}.");
        Assert.True(histMae < naiveMae * 0.1d, $"Histogram MAE ({histMae:F2}) should beat naive ({naiveMae:F2}) by >10x.");

        // Also verify mid-queue accuracy (rank #400)
        var rank400Est = merged.EstimatePosition(allUsers[399].JoinTimeMs);
        Assert.InRange(rank400Est, 360, 440);
    }

    [Fact]
    public void TagEvictionEngine_DisseminatesHistogramDynamicEtaAndFastPathSlotsAcrossFiveNodeTree()
    {
        var clock = new ManualSimulationClock(10_000);
        var bus = new InMemoryClusterBus();
        var session = new EventSessionKey(Guid.NewGuid());
        var nodes = new Dictionary<NodeId, (QpidNodeEngine Qpid, ActivePassRegistry Passes, TagEvictionEngine Tag, MembershipEngine Membership)>();

        for (uint i = 1; i <= 5; i++)
        {
            var id = new NodeId(i);
            var qpid = new QpidNodeEngine(id, clock, bus);
            var passes = new ActivePassRegistry();
            var tag = new TagEvictionEngine(qpid, passes, clock, bus, desiredUserCount: 10, includeUnclaimedEvictedInActiveCount: true);
            var swim = new SwimFaultDetector(id, clock, new SeededRandom(i + 100), bus, 200);
            var membership = new MembershipEngine(qpid, swim, bus, tag);
            tag.SetClusterMembersProvider(() => membership.CurrentTree.Nodes);
            nodes[id] = (qpid, passes, tag, membership);
        }

        // Build deterministic 5-node spanning tree
        var allIds = nodes.Keys.OrderBy(n => n).ToArray();
        var tree = SpanningTree.ReconstructFromScratch(allIds, iterationNumber: 1UL);
        foreach (var (id, n) in nodes)
        {
            n.Membership.HandleTreeUpdate(new MembershipTreeUpdateMessage(id, tree, MembershipChangeKind.Add, id));
        }

        bus.DrainAll(nodes);

        // Insert 20 tickets across the 5 nodes (node 1 holds earliest, etc.)
        var tickets = new List<WaitingRoomTicket>();
        for (var i = 0; i < 20; i++)
        {
            var targetNode = allIds[i % allIds.Length];
            var ticket = new WaitingRoomTicket(
                new TicketIdentifier(Guid.NewGuid()),
                session,
                $"user-{i:D2}",
                JoinTimeMs: 10_000L + (i * 10L),
                NextRefreshTimeMs: 13_000L,
                ExpiryTimeMs: 60_000L,
                NodeId: targetNode,
                PreviousPositionEstimate: null,
                EvictionTimeMs: null);
            nodes[targetNode].Qpid.Insert(ticket);
            tickets.Add(ticket);
        }

        bus.DrainAll(nodes);

        // Trigger TAG with desired=0 first so all 20 stay queued and histogram is disseminated to all 5 nodes
        foreach (var n in nodes.Values)
        {
            n.Tag.UpdateDesiredUserCount(0);
        }

        clock.AdvanceBy(1_000);
        foreach (var n in nodes.Values)
        {
            n.Tag.TriggerEviction();
        }

        bus.DrainAll(nodes);

        // Every node must now hold the 20-user histogram and accurately estimate #1 as 1 and #5 as 5
        foreach (var n in nodes.Values)
        {
            Assert.NotNull(n.Tag.LatestClusterSnapshot);
            Assert.Equal(20, n.Tag.LatestClusterSnapshot!.GlobalHistogram.TotalCount);
        }

        Assert.Equal(1, nodes[tickets[0].NodeId].Tag.EstimateGlobalPosition(tickets[0], 5));
        Assert.Equal(5, nodes[tickets[4].NodeId].Tag.EstimateGlobalPosition(tickets[4], 5));

        // Now open desired=10 so TAG evicts 10 tickets in 1 second -> ObservedEvictionRatePerSecond ~ 10/s
        foreach (var n in nodes.Values)
        {
            n.Tag.UpdateDesiredUserCount(10);
        }

        clock.AdvanceBy(1_000);
        foreach (var n in nodes.Values)
        {
            n.Tag.TriggerEviction();
        }

        bus.DrainAll(nodes);

        // Followers should now know the live observed eviction rate and produce a sensible dynamic ETA
        var followerNode = nodes.Values.First(n => !n.Qpid.IsRoot);
        Assert.True(followerNode.Tag.ObservedEvictionRatePerSecond > 0d);
        var etaForPos10 = followerNode.Tag.EstimateWaitSeconds(10);
        Assert.NotNull(etaForPos10);
        Assert.InRange(etaForPos10!.Value, 1, 5);

        // Drain remaining 10 tickets and enable Low-Traffic Fast-Path budget = 10 across the 5 nodes
        clock.AdvanceBy(1_000);
        foreach (var n in nodes.Values)
        {
            n.Tag.UpdateControlPolicy(desiredUserCount: 30, fastPathSlotBudget: 10, refreshIntervalMs: 3_000, trafficRegime: TrafficRegime.Low);
            n.Tag.TriggerEviction();
        }

        bus.DrainAll(nodes);

        // Queue is now empty (all 20 evicted); next TAG round must distribute 10 fast-path slots (2 per node)
        clock.AdvanceBy(1_000);
        foreach (var n in nodes.Values)
        {
            n.Tag.TriggerEviction();
        }

        bus.DrainAll(nodes);

        var totalFastPath = nodes.Values.Sum(n => n.Tag.AvailableFastPathSlots);
        Assert.Equal(10, totalFastPath);
        foreach (var n in nodes.Values)
        {
            Assert.Equal(2, n.Tag.AvailableFastPathSlots);
            Assert.True(n.Tag.TryConsumeFastPathSlot());
            Assert.Equal(1, n.Tag.AvailableFastPathSlots);
        }

        // Urgent HighSurge revocation zeroes all remaining fast-path slots immediately without waiting for TAG
        foreach (var n in nodes.Values)
        {
            n.Tag.UpdateControlPolicy(desiredUserCount: 24, fastPathSlotBudget: 0, refreshIntervalMs: 4_500, trafficRegime: TrafficRegime.HighSurge);
            Assert.Equal(0, n.Tag.AvailableFastPathSlots);
            Assert.False(n.Tag.TryConsumeFastPathSlot());
            Assert.Equal(4_500, n.Tag.EffectiveRefreshIntervalMs);
        }
    }

    [Fact]
    public void AiTrafficRegulator_ProactivelyTightensAndRevokesFastPathOnPredictedSurgeBeforeDbDegrades()
    {
        var regulator = new AiTrafficRegulator();
        var config = CreateBoundedAutoConfig(configuredDesiredUsers: 100, maxFastPathSlots: 20);
        long now = 1_700_000_000_000L;

        // 1. Enter Low regime via 3 consecutive Healthy + low-traffic windows with empty queue
        TrafficControlDecision? lowDecision = null;
        for (var i = 0; i < 3; i++)
        {
            now += 15_000;
            lowDecision = regulator.Evaluate(
                CreateHealthyTelemetry(now, queueDepth: 0, activeOnSite: 10, dbProbeMs: 12d, holdP95Ms: 60d),
                CreateValidForecast(now, joins1m: 1.5, joins5m: 1.5, joins15m: 1.5, holds1m: 1.0),
                config);
        }

        Assert.NotNull(lowDecision);
        Assert.Equal(TrafficRegime.Low, lowDecision!.Regime);
        Assert.Equal(TrafficHealthStatus.Healthy, lowDecision.Health);
        Assert.Equal(100, lowDecision.EffectiveDesiredUsers);
        Assert.Equal(20, lowDecision.EffectiveFastPathSlots);
        Assert.Contains("LOW_TRAFFIC_FAST_PATH_ENABLED", lowDecision.ReasonCodes);

        // 2. Approaching Flash Surge forecast arrives while DB & Hold p95 are STILL 100% Healthy!
        // Window 1 of surge warning -> immediately pauses fast-path so bypass never stays open into a spike
        now += 15_000;
        var warningDecision = regulator.Evaluate(
            CreateHealthyTelemetry(now, queueDepth: 0, activeOnSite: 15, dbProbeMs: 14d, holdP95Ms: 75d),
            CreateValidForecast(now, joins1m: 120d, joins5m: 140d, joins15m: 90d, holds1m: 50d),
            config);

        Assert.Equal(TrafficHealthStatus.Healthy, warningDecision.Health);
        Assert.Equal(0, warningDecision.EffectiveFastPathSlots);
        Assert.Equal(TrafficRegime.Normal, warningDecision.Regime);

        // Window 2 confirms HighSurge -> proactively tightens desired_user_count by -20% (100 -> 80)
        // and stretches refresh interval (3000 -> 4500ms) BEFORE DB degrades!
        now += 15_000;
        var surgeDecision = regulator.Evaluate(
            CreateHealthyTelemetry(now, queueDepth: 40, activeOnSite: 30, dbProbeMs: 18d, holdP95Ms: 90d),
            CreateValidForecast(now, joins1m: 160d, joins5m: 180d, joins15m: 100d, holds1m: 55d),
            config);

        Assert.Equal(TrafficHealthStatus.Healthy, surgeDecision.Health);
        Assert.Equal(TrafficRegime.HighSurge, surgeDecision.Regime);
        Assert.Equal(80, surgeDecision.EffectiveDesiredUsers);
        Assert.Equal(0, surgeDecision.EffectiveFastPathSlots);
        Assert.Equal(4_500, surgeDecision.EffectiveRefreshIntervalMs);
        Assert.Contains("AI_PREDICTED_SURGE", surgeDecision.ReasonCodes);
        Assert.Contains("FAST_PATH_REVOKED_SURGE", surgeDecision.ReasonCodes);
        Assert.Contains("POLL_BACKOFF_SURGE", surgeDecision.ReasonCodes);
    }

    [Fact]
    public void AiTrafficRegulator_PostSurgeRecoveryEnforces3WindowHealthyHysteresisWithoutOscillation()
    {
        var regulator = new AiTrafficRegulator();
        var config = CreateBoundedAutoConfig(configuredDesiredUsers: 100, maxFastPathSlots: 20);
        long now = 1_700_000_000_000L;

        // Drive into HighSurge (target = 80)
        for (var i = 0; i < 2; i++)
        {
            now += 15_000;
            regulator.Evaluate(
                CreateHealthyTelemetry(now, queueDepth: 50, activeOnSite: 60),
                CreateValidForecast(now, joins1m: 150d, joins5m: 150d, joins15m: 100d, holds1m: 50d),
                config);
        }

        Assert.Equal(TrafficRegime.HighSurge, regulator.CurrentRegime);

        // Noisy alternating windows (1 low, 1 brief surge blip) must NOT oscillate into Low or jump back to 100
        now += 15_000;
        var noisy1 = regulator.Evaluate(
            CreateHealthyTelemetry(now, queueDepth: 30, activeOnSite: 50),
            CreateValidForecast(now, joins1m: 2d, joins5m: 2d, joins15m: 2d, holds1m: 1d),
            config);
        Assert.Equal(TrafficRegime.Normal, noisy1.Regime);
        Assert.Equal(80, noisy1.EffectiveDesiredUsers);
        Assert.Equal(0, noisy1.EffectiveFastPathSlots);

        now += 15_000;
        var noisy2 = regulator.Evaluate(
            CreateHealthyTelemetry(now, queueDepth: 25, activeOnSite: 50),
            CreateValidForecast(now, joins1m: 60d, joins5m: 30d, joins15m: 15d, holds1m: 20d),
            config);
        Assert.Equal(TrafficRegime.Normal, noisy2.Regime);
        Assert.Equal(80, noisy2.EffectiveDesiredUsers);
        Assert.Equal(0, noisy2.EffectiveFastPathSlots);

        // Now 3 consecutive Healthy + low-traffic windows while queue is still draining (QueueDepth > 0)
        // Window 1 & 2 stay Normal; Window 3 enters Low and steps up +10% (80 -> 90), keeping fastPath = 0 while queue non-empty!
        TrafficControlDecision? d1 = null, d2 = null, d3 = null;
        now += 15_000;
        d1 = regulator.Evaluate(
            CreateHealthyTelemetry(now, queueDepth: 20, activeOnSite: 40),
            CreateValidForecast(now, joins1m: 1d, joins5m: 1d, joins15m: 1d, holds1m: 1d),
            config);
        now += 15_000;
        d2 = regulator.Evaluate(
            CreateHealthyTelemetry(now, queueDepth: 15, activeOnSite: 35),
            CreateValidForecast(now, joins1m: 1d, joins5m: 1d, joins15m: 1d, holds1m: 1d),
            config);
        now += 15_000;
        d3 = regulator.Evaluate(
            CreateHealthyTelemetry(now, queueDepth: 10, activeOnSite: 30),
            CreateValidForecast(now, joins1m: 1d, joins5m: 1d, joins15m: 1d, holds1m: 1d),
            config);

        Assert.Equal(TrafficRegime.Normal, d1.Regime);
        Assert.Equal(TrafficRegime.Normal, d2.Regime);
        Assert.Equal(TrafficRegime.Low, d3.Regime);
        Assert.Equal(90, d3.EffectiveDesiredUsers);
        Assert.Equal(0, d3.EffectiveFastPathSlots); // Still draining queue!
        Assert.Contains("LOW_TRAFFIC_RECOVERY_STEP_UP", d3.ReasonCodes);

        // Next window: queue is now drained (QueueDepth == 0) -> steps up to 100 and opens fast-path slots!
        now += 15_000;
        var d4 = regulator.Evaluate(
            CreateHealthyTelemetry(now, queueDepth: 0, activeOnSite: 15),
            CreateValidForecast(now, joins1m: 1d, joins5m: 1d, joins15m: 1d, holds1m: 1d),
            config);

        Assert.Equal(TrafficRegime.Low, d4.Regime);
        Assert.Equal(100, d4.EffectiveDesiredUsers);
        Assert.Equal(20, d4.EffectiveFastPathSlots);
        Assert.Contains("LOW_TRAFFIC_FAST_PATH_ENABLED", d4.ReasonCodes);
    }

    [Fact]
    public void AiTrafficRegulator_ShadowAndAdvisoryRecommendWithoutMutatingLiveTargets()
    {
        long now = 1_700_000_000_000L;
        foreach (var mode in new[] { AiControlMode.Shadow, AiControlMode.Advisory })
        {
            var regulator = new AiTrafficRegulator();
            var config = CreateBoundedAutoConfig(configuredDesiredUsers: 100, maxFastPathSlots: 20) with
            {
                Mode = mode,
            };

            // Trigger 2 HighSurge windows
            TrafficControlDecision? decision = null;
            for (var i = 0; i < 2; i++)
            {
                now += 15_000;
                decision = regulator.Evaluate(
                    CreateHealthyTelemetry(now, queueDepth: 100, activeOnSite: 40),
                    CreateValidForecast(now, joins1m: 150d, joins5m: 150d, joins15m: 100d, holds1m: 50d),
                    config);
            }

            Assert.NotNull(decision);
            Assert.Equal(mode, decision!.EffectiveMode);
            Assert.Equal(TrafficRegime.HighSurge, decision.Regime);
            Assert.Equal(80, decision.RecommendedDesiredUsers);
            Assert.Equal(4_500, decision.RecommendedRefreshIntervalMs);
            // Effective controls remain strictly deterministic (untouched) in Shadow & Advisory!
            Assert.Equal(100, decision.EffectiveDesiredUsers);
            Assert.Equal(0, decision.EffectiveFastPathSlots);
            Assert.Equal(3_000, decision.EffectiveRefreshIntervalMs);
        }
    }

    [Fact]
    public void AiTrafficRegulator_FaultInjectionFallsBackSafelyAndHealthAlwaysVetoesAi()
    {
        var config = CreateBoundedAutoConfig(configuredDesiredUsers: 100, maxFastPathSlots: 20);
        long now = 1_700_000_000_000L;

        // 1. Model unavailable -> deterministic fallback
        var reg1 = new AiTrafficRegulator();
        var dUnavail = reg1.Evaluate(
            CreateHealthyTelemetry(now, 0, 10),
            AiForecastSignal.Unavailable(now, "TIMEOUT"),
            config);
        Assert.True(dUnavail.FallbackToDeterministic);
        Assert.Equal(100, dUnavail.EffectiveDesiredUsers);
        Assert.Equal(0, dUnavail.EffectiveFastPathSlots);
        Assert.Contains("FALLBACK_MODEL_UNAVAILABLE", dUnavail.ReasonCodes);

        // 2. Stale forecast (now > ExpiresAtUnixMs) -> deterministic fallback
        var reg2 = new AiTrafficRegulator();
        var staleForecast = CreateValidForecast(now - 200_000, 1d, 1d, 1d, 1d) with
        {
            GeneratedAtUnixMs = now - 200_000,
            ExpiresAtUnixMs = now - 50_000,
        };
        var dStale = reg2.Evaluate(CreateHealthyTelemetry(now, 0, 10), staleForecast, config);
        Assert.True(dStale.FallbackToDeterministic);
        Assert.Contains("FALLBACK_FORECAST_STALE", dStale.ReasonCodes);

        // 3. Low confidence -> deterministic fallback
        var reg3 = new AiTrafficRegulator();
        var lowConf = CreateValidForecast(now, 1d, 1d, 1d, 1d) with { Confidence = 0.25d };
        var dLowConf = reg3.Evaluate(CreateHealthyTelemetry(now, 0, 10), lowConf, config);
        Assert.True(dLowConf.FallbackToDeterministic);
        Assert.Contains("FALLBACK_LOW_CONFIDENCE", dLowConf.ReasonCodes);

        // 4. Unpinned SHA-256 in BoundedAuto -> deterministic fallback
        var reg4 = new AiTrafficRegulator();
        var unpinned = CreateValidForecast(now, 1d, 1d, 1d, 1d) with { ModelSha256 = "not-a-sha256" };
        var dUnpinned = reg4.Evaluate(CreateHealthyTelemetry(now, 0, 10), unpinned, config);
        Assert.True(dUnpinned.FallbackToDeterministic);
        Assert.Contains("FALLBACK_UNPINNED_MODEL", dUnpinned.ReasonCodes);

        // 5. Kill switch -> deterministic fallback
        var reg5 = new AiTrafficRegulator();
        var dKill = reg5.Evaluate(
            CreateHealthyTelemetry(now, 0, 10),
            CreateValidForecast(now, 1d, 1d, 1d, 1d),
            config with { KillSwitchActive = true });
        Assert.True(dKill.FallbackToDeterministic);
        Assert.Contains("FALLBACK_KILL_SWITCH", dKill.ReasonCodes);

        // 6. Health veto (DB Degraded -> reduced target & fastPath=0; DB Stopped -> target=0 & fastPath=0)
        // even when AI forecasts completely Low traffic!
        var reg6 = new AiTrafficRegulator();
        var dDegraded = reg6.Evaluate(
            CreateHealthyTelemetry(now, queueDepth: 0, activeOnSite: 10, dbProbeMs: 450d, holdP95Ms: 2_500d),
            CreateValidForecast(now, 0.5d, 0.5d, 0.5d, 0.5d),
            config);
        Assert.Equal(TrafficHealthStatus.Degraded, dDegraded.Health);
        Assert.Equal(70, dDegraded.DeterministicSafeTarget);
        Assert.Equal(70, dDegraded.EffectiveDesiredUsers);
        Assert.Equal(0, dDegraded.EffectiveFastPathSlots);
        Assert.True(dDegraded.EffectiveDesiredUsers <= dDegraded.DeterministicSafeTarget);

        var dStopped = reg6.Evaluate(
            CreateHealthyTelemetry(now + 15_000, queueDepth: 0, activeOnSite: 10, dbProbeMs: 2_000d, holdP95Ms: 4_500d),
            CreateValidForecast(now + 15_000, 0.5d, 0.5d, 0.5d, 0.5d),
            config);
        Assert.Equal(TrafficHealthStatus.Stopped, dStopped.Health);
        Assert.Equal(0, dStopped.DeterministicSafeTarget);
        Assert.Equal(0, dStopped.EffectiveDesiredUsers);
        Assert.Equal(0, dStopped.EffectiveFastPathSlots);
    }

    private static AiTrafficRegulatorConfig CreateBoundedAutoConfig(int configuredDesiredUsers, int maxFastPathSlots)
        => new()
        {
            Mode = AiControlMode.BoundedAuto,
            ConfiguredDesiredUsers = configuredDesiredUsers,
            MinDesiredUsers = Math.Max(1, configuredDesiredUsers / 5),
            MaxAiTightenFraction = 0.20d,
            DegradedReduceFraction = 0.30d,
            RecoveryStepFraction = 0.10d,
            BaseRefreshIntervalMs = 3_000,
            SurgeRefreshIntervalMs = 4_500,
            MaxFastPathSlots = maxFastPathSlots,
            HighSurgeJoinsPerSecondThreshold = 50d,
            HighSurgeHoldRpsThreshold = 40d,
            HighSurgeQueueGrowthThreshold = 10d,
            LowTrafficJoinsPerSecondThreshold = 5d,
            LowTrafficHoldRpsThreshold = 5d,
            MinConfidence = 0.60d,
            MinDataQuality = 0.60d,
            HighSurgeHysteresisWindows = 2,
            LowTrafficHysteresisWindows = 3,
            RecoveryHealthyHysteresisWindows = 3,
            RequirePinnedModelForBoundedAuto = true,
        };

    private static TrafficTelemetrySnapshot CreateHealthyTelemetry(
        long nowUnixMs,
        int queueDepth,
        int activeOnSite,
        double dbProbeMs = 15d,
        double holdP95Ms = 80d)
        => new(
            TimestampUnixMs: nowUnixMs,
            ObservedJoinsPerSecond: 2d,
            ObservedStatusRps: 5d,
            ObservedHoldRps: 1d,
            ObservedJoinSamples: 60,
            ObservedHoldSamples: 25,
            TrafficRequests: 50,
            QueueDepth: queueDepth,
            QueueGrowthPerSecond: 0d,
            ActiveOnSiteCount: activeOnSite,
            HoldP95Ms: holdP95Ms,
            Error5xxRate: 0d,
            Throttle429Rate: 0d,
            DbProbeMs: dbProbeMs,
            OutboxLagSeconds: 0.5d,
            WorkerAgeSeconds: 2d,
            BrokerAvailable: true);

    private static AiForecastSignal CreateValidForecast(
        long nowUnixMs,
        double joins1m,
        double joins5m,
        double joins15m,
        double holds1m)
        => new(
            IsAvailable: true,
            PredictedJoinsPerSecond1m: joins1m,
            PredictedJoinsPerSecond5m: joins5m,
            PredictedJoinsPerSecond15m: joins15m,
            PredictedStatusRps1m: joins1m * 2d,
            PredictedHoldRps1m: holds1m,
            LowerBoundJoinsPerSecond: Math.Max(0d, joins1m * 0.85d),
            UpperBoundJoinsPerSecond: joins1m * 1.15d,
            Confidence: 0.85d,
            DataQuality: 1.0d,
            ModelVersion: "linear-v1-test",
            ModelSha256: ValidPinSha256,
            GeneratedAtUnixMs: nowUnixMs,
            ExpiresAtUnixMs: nowUnixMs + 90_000L);

    private sealed class InMemoryClusterBus : INodeTransport
    {
        private readonly Queue<(NodeId From, NodeId To, INodeMessage Message)> _queue = new();

        public void Send(NodeId from, NodeId to, INodeMessage message)
        {
            if (from != to)
            {
                _queue.Enqueue((from, to, message));
            }
        }

        public void Broadcast(NodeId from, IReadOnlyCollection<NodeId> recipients, INodeMessage message)
        {
            foreach (var r in recipients)
            {
                Send(from, r, message);
            }
        }

        public void DrainAll(
            Dictionary<NodeId, (QpidNodeEngine Qpid, ActivePassRegistry Passes, TagEvictionEngine Tag, MembershipEngine Membership)> nodes)
        {
            var guard = 0;
            while (_queue.Count > 0)
            {
                if (++guard > 50_000)
                {
                    throw new InvalidOperationException("In-memory cluster bus exceeded message drain limit.");
                }

                var (_, to, msg) = _queue.Dequeue();
                if (!nodes.TryGetValue(to, out var target))
                {
                    continue;
                }

                switch (msg)
                {
                    case MembershipJoinRequestMessage or MembershipTreeUpdateMessage:
                        target.Membership.HandleMessage(msg);
                        break;
                    case SwimPingMessage or SwimAckMessage:
                        break;
                    case TagAggregateRequestMessage or TagAggregateResponseMessage or TagDisseminationMessage:
                        target.Tag.HandleMessage(msg);
                        break;
                    case QpidUpdateMessage qpidUpdate:
                        target.Membership.RouteQpidUpdate(qpidUpdate);
                        break;
                    default:
                        target.Qpid.HandleMessage(msg);
                        break;
                }
            }
        }
    }
}
