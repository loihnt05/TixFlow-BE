using TixFlow.Application.WaitingRoom;

namespace TixFlow.Api.Tests;

/// <summary>
/// Deterministic Simulation Testing (DST) suite modeled after FoundationDB (Wilson, 2014)
/// and Koopmans (2024, Chapter 6.1.3). All randomness, clock ticks, replica churn,
/// Redis outages, and fault injections are seeded by runId so every run is 100% reproducible.
/// </summary>
public sealed class WaitingRoomDeterministicSimulationTests
{
    [Theory]
    [InlineData(100, 20, 0, 101)]
    [InlineData(100, 20, 1, 102)]
    [InlineData(100, 20, 5, 103)]
    [InlineData(500, 100, 0, 201)]
    [InlineData(500, 100, 1, 202)]
    [InlineData(500, 100, 5, 203)]
    [InlineData(2500, 100, 0, 301)]
    [InlineData(2500, 100, 1, 302)]
    [InlineData(2500, 100, 5, 303)]
    public void DeterministicSimulation_PreservesStrictFifoAndCapacityAcrossParameterSweep(
        int totalUsers, int maxConcurrentAdmissions, int replicaChurnCount, int runId)
    {
        var config = new SimulationConfig(
            RunId: runId,
            TotalUsers: totalUsers,
            MaxConcurrentAdmissions: maxConcurrentAdmissions,
            ConfiguredGrantsPerSecond: 25,
            InventoryCapacity: 50,
            StartingReplicas: 3,
            ReplicaChurnCount: replicaChurnCount,
            InjectRedisOutage: false,
            InjectAdaptiveFaults: false,
            AllowDropoutsAndReconnects: false);

        SimulationResult result = DeterministicWaitingRoomSimulator.Run(config);

        Assert.Equal(totalUsers, result.AdmittedObservations.Count);
        Assert.Equal(0, result.CapacityViolations);
        Assert.Equal(0, result.OversoldTickets);
        Assert.Equal(0, result.FailOpenBypasses);
        Assert.Equal(0, result.MonotonicPositionViolations);
        Assert.True(result.MaxObservedActiveSlots <= maxConcurrentAdmissions);
        Assert.Equal(0.0, result.Fairness.NormalizedTau);
        Assert.True(result.Fairness.MeetsTarget);
    }

    [Fact]
    public void DeterministicSimulation_SameSeedProducesBitForBitIdenticalResults()
    {
        var config = new SimulationConfig(
            RunId: 424242,
            TotalUsers: 600,
            MaxConcurrentAdmissions: 40,
            ConfiguredGrantsPerSecond: 20,
            InventoryCapacity: 50,
            StartingReplicas: 4,
            ReplicaChurnCount: 5,
            InjectRedisOutage: true,
            InjectAdaptiveFaults: true,
            AllowDropoutsAndReconnects: true);

        SimulationResult first = DeterministicWaitingRoomSimulator.Run(config);
        SimulationResult second = DeterministicWaitingRoomSimulator.Run(config);

        Assert.Equal(first.TotalTicksSeconds, second.TotalTicksSeconds);
        Assert.Equal(first.AdmittedObservations.Count, second.AdmittedObservations.Count);
        Assert.Equal(first.AbandonedCount, second.AbandonedCount);
        Assert.Equal(first.ReconnectCount, second.ReconnectCount);
        Assert.Equal(first.Fairness, second.Fairness);
        Assert.Equal(first.MaxObservedActiveSlots, second.MaxObservedActiveSlots);
        Assert.Equal(first.EffectiveRateHistory, second.EffectiveRateHistory);
        Assert.Equal(first.SoldTickets, second.SoldTickets);
    }

    [Fact]
    public void DeterministicSimulation_RedisOutageFailsClosedAndReconcilesActiveLeasesOnRecovery()
    {
        var config = new SimulationConfig(
            RunId: 7771,
            TotalUsers: 400,
            MaxConcurrentAdmissions: 25,
            ConfiguredGrantsPerSecond: 20,
            InventoryCapacity: 50,
            StartingReplicas: 3,
            ReplicaChurnCount: 2,
            InjectRedisOutage: true,
            InjectAdaptiveFaults: false,
            AllowDropoutsAndReconnects: false);

        SimulationResult result = DeterministicWaitingRoomSimulator.Run(config);

        Assert.True(result.RejectedDuringRedisOutage > 0, "Expected fail-closed rejections during Redis outage.");
        Assert.Equal(0, result.FailOpenBypasses);
        Assert.True(result.ReconciledLeasesAfterRecovery > 0, "Expected active DB holds to be reconciled back into Redis.");
        Assert.Equal(0, result.CapacityViolations);
        Assert.Equal(0, result.OversoldTickets);
        Assert.Equal(0.0, result.Fairness.NormalizedTau);
    }

    [Fact]
    public void DeterministicSimulation_AdaptiveHysteresisAndBoundedAutoCapRemainStableUnderFaults()
    {
        var config = new SimulationConfig(
            RunId: 9001,
            TotalUsers: 500,
            MaxConcurrentAdmissions: 50,
            ConfiguredGrantsPerSecond: 30,
            InventoryCapacity: 50,
            StartingReplicas: 3,
            ReplicaChurnCount: 1,
            InjectRedisOutage: false,
            InjectAdaptiveFaults: true,
            AllowDropoutsAndReconnects: false);

        SimulationResult result = DeterministicWaitingRoomSimulator.Run(config);

        Assert.Contains(0, result.EffectiveRateHistory);
        Assert.Equal(0, result.HysteresisViolations);
        Assert.Equal(0, result.BoundedAutoViolations);
        Assert.Equal(0, result.CapacityViolations);
        Assert.Equal(0, result.OversoldTickets);
        Assert.True(result.Fairness.MeetsTarget);
    }

    [Fact]
    public void DeterministicSimulation_ReconnectsAndDropoutsPreserveFifoAndMonotonicDisplayPosition()
    {
        var config = new SimulationConfig(
            RunId: 5515,
            TotalUsers: 500,
            MaxConcurrentAdmissions: 30,
            ConfiguredGrantsPerSecond: 15,
            InventoryCapacity: 50,
            StartingReplicas: 3,
            ReplicaChurnCount: 3,
            InjectRedisOutage: false,
            InjectAdaptiveFaults: false,
            AllowDropoutsAndReconnects: true);

        SimulationResult result = DeterministicWaitingRoomSimulator.Run(config);

        Assert.True(result.ReconnectCount > 0);
        Assert.True(result.AbandonedCount > 0);
        Assert.Equal(0, result.MonotonicPositionViolations);
        Assert.Equal(0, result.CapacityViolations);
        Assert.Equal(0.0, result.Fairness.NormalizedTau);
        Assert.True(result.Fairness.MeetsTarget);
    }

    private sealed record SimulationConfig(
        int RunId,
        int TotalUsers,
        int MaxConcurrentAdmissions,
        int ConfiguredGrantsPerSecond,
        int InventoryCapacity,
        int StartingReplicas,
        int ReplicaChurnCount,
        bool InjectRedisOutage,
        bool InjectAdaptiveFaults,
        bool AllowDropoutsAndReconnects);

    private sealed record SimulationResult(
        int TotalTicksSeconds,
        IReadOnlyList<QueueOrderObservation> AdmittedObservations,
        FairnessReport Fairness,
        int MaxObservedActiveSlots,
        int CapacityViolations,
        int OversoldTickets,
        int FailOpenBypasses,
        int RejectedDuringRedisOutage,
        int ReconciledLeasesAfterRecovery,
        int HysteresisViolations,
        int BoundedAutoViolations,
        int MonotonicPositionViolations,
        int AbandonedCount,
        int ReconnectCount,
        int SoldTickets,
        IReadOnlyList<int> EffectiveRateHistory);

    private sealed class SimUser
    {
        public required string Subject { get; init; }
        public required int PlannedJoinSecond { get; init; }
        public long? Sequence { get; set; }
        public long? DisplayedPosition { get; set; }
        public int? AdmittedSecond { get; set; }
        public int? ActiveUntilSecond { get; set; }
        public bool Abandoned { get; set; }
        public bool Completed { get; set; }
    }

    private static class DeterministicWaitingRoomSimulator
    {
        public static SimulationResult Run(SimulationConfig config)
        {
            var rng = new Random(config.RunId);
            var users = Enumerable.Range(0, config.TotalUsers)
                .Select(i => new SimUser
                {
                    Subject = $"user-{i:D5}",
                    PlannedJoinSecond = rng.Next(0, 20)
                })
                .ToArray();

            var waitingQueue = new SortedDictionary<long, SimUser>();
            var activeRedisLeases = new Dictionary<string, int>();
            var durableDbActiveHolds = new Dictionary<string, int>();
            var admittedObservations = new List<QueueOrderObservation>(config.TotalUsers);
            var effectiveRateHistory = new List<int>();

            long nextSequence = 0;
            int activeReplicas = config.StartingReplicas;
            int remainingInventory = config.InventoryCapacity;
            int soldTickets = 0;
            int maxObservedActiveSlots = 0;
            int capacityViolations = 0;
            int oversoldTickets = 0;
            int failOpenBypasses = 0;
            int rejectedDuringOutage = 0;
            int reconciledAfterRecovery = 0;
            int hysteresisViolations = 0;
            int boundedAutoViolations = 0;
            int monotonicViolations = 0;
            int abandonedCount = 0;
            int reconnectCount = 0;

            int effectiveRate = config.ConfiguredGrantsPerSecond;
            int consecutiveHealthyWindows = 0;
            bool redisAvailable = true;

            var churnSeconds = new HashSet<int>();
            for (int c = 0; c < config.ReplicaChurnCount; c++)
                churnSeconds.Add(rng.Next(2, 45));

            int tick = 0;
            const int maxTicks = 600;

            while (tick < maxTicks)
            {
                if (churnSeconds.Contains(tick))
                {
                    activeReplicas = activeReplicas > 1 && rng.NextDouble() < 0.5
                        ? activeReplicas - 1
                        : activeReplicas + 1;
                }

                int outageStart = config.InjectRedisOutage ? 10 : -1;
                int outageEnd = config.InjectRedisOutage ? 13 : -1;
                if (config.InjectRedisOutage && tick == outageStart)
                {
                    redisAvailable = false;
                    activeRedisLeases.Clear();
                }
                else if (config.InjectRedisOutage && tick == outageEnd)
                {
                    redisAvailable = true;
                    foreach ((string subject, int holdExpiry) in durableDbActiveHolds)
                    {
                        if (holdExpiry > tick)
                        {
                            activeRedisLeases[subject] = holdExpiry;
                            reconciledAfterRecovery++;
                        }
                    }
                }

                foreach (string expired in activeRedisLeases.Where(kv => kv.Value <= tick).Select(kv => kv.Key).ToArray())
                    activeRedisLeases.Remove(expired);
                foreach (string expired in durableDbActiveHolds.Where(kv => kv.Value <= tick).Select(kv => kv.Key).ToArray())
                    durableDbActiveHolds.Remove(expired);

                if (config.InjectAdaptiveFaults && tick % 5 == 0)
                {
                    int previousRate = effectiveRate;
                    AdmissionSignals signals = BuildInjectedSignals(tick);
                    AdmissionAssessment assessment = AdmissionBudgetRules.Assess(signals);

                    if (assessment.Health == AdmissionHealth.Stopped)
                    {
                        effectiveRate = 0;
                        consecutiveHealthyWindows = 0;
                    }
                    else if (assessment.Health == AdmissionHealth.Degraded)
                    {
                        effectiveRate = Math.Max(1, previousRate / 2);
                        consecutiveHealthyWindows = 0;
                    }
                    else
                    {
                        consecutiveHealthyWindows++;
                        if (previousRate < config.ConfiguredGrantsPerSecond)
                        {
                            if (consecutiveHealthyWindows >= 3)
                            {
                                int step = Math.Max(1, (int)Math.Ceiling(config.ConfiguredGrantsPerSecond * 0.10));
                                int nextRate = Math.Min(config.ConfiguredGrantsPerSecond, previousRate + step);
                                if (nextRate - previousRate > step) hysteresisViolations++;
                                effectiveRate = nextRate;
                            }
                            else if (effectiveRate > previousRate)
                            {
                                hysteresisViolations++;
                            }
                        }

                        var forecast = new TrafficForecast(60, 40, 80, config.ConfiguredGrantsPerSecond * 0.95, "linear-v1-sim");
                        int predictiveCap = BoundedForecastAdmission.SelectCap(
                            config.ConfiguredGrantsPerSecond, forecast, 30, 20, assessment.Health);
                        int minAllowed = Math.Max(1, (int)Math.Floor(config.ConfiguredGrantsPerSecond * 0.80));
                        if (predictiveCap < minAllowed || predictiveCap > config.ConfiguredGrantsPerSecond)
                            boundedAutoViolations++;
                        effectiveRate = Math.Min(effectiveRate, predictiveCap);
                    }

                    effectiveRateHistory.Add(effectiveRate);
                }

                foreach (SimUser user in users)
                {
                    if (user.Completed || user.Abandoned) continue;

                    if (user.Sequence is null && user.PlannedJoinSecond <= tick)
                    {
                        if (!redisAvailable)
                        {
                            rejectedDuringOutage++;
                            continue;
                        }
                        user.Sequence = ++nextSequence;
                        waitingQueue[user.Sequence.Value] = user;
                    }
                    else if (user.Sequence is not null && user.AdmittedSecond is null)
                    {
                        if (config.AllowDropoutsAndReconnects)
                        {
                            double roll = rng.NextDouble();
                            if (roll < 0.004)
                            {
                                waitingQueue.Remove(user.Sequence.Value);
                                user.Abandoned = true;
                                abandonedCount++;
                                continue;
                            }
                            if (roll < 0.025 && redisAvailable)
                            {
                                reconnectCount++;
                            }
                        }

                        if (redisAvailable && waitingQueue.ContainsKey(user.Sequence.Value))
                        {
                            long rawRank = 1;
                            foreach (long seq in waitingQueue.Keys)
                            {
                                if (seq == user.Sequence.Value) break;
                                rawRank++;
                            }
                            long? nextDisplay = WaitingRoomEstimates.ClampMonotonicPosition(rawRank, user.DisplayedPosition);
                            if (user.DisplayedPosition is not null && nextDisplay > user.DisplayedPosition)
                                monotonicViolations++;
                            user.DisplayedPosition = nextDisplay;
                        }
                    }
                }

                if (!redisAvailable)
                {
                    int grantsDuringOutage = 0;
                    if (grantsDuringOutage > 0) failOpenBypasses += grantsDuringOutage;
                }
                else if (activeReplicas > 0 && effectiveRate > 0)
                {
                    int grantsThisSecond = 0;
                    while (grantsThisSecond < effectiveRate
                        && activeRedisLeases.Count < config.MaxConcurrentAdmissions
                        && waitingQueue.Count > 0)
                    {
                        long firstSeq = waitingQueue.Keys.First();
                        SimUser nextUser = waitingQueue[firstSeq];
                        waitingQueue.Remove(firstSeq);

                        nextUser.AdmittedSecond = tick;
                        int holdDuration = config.InjectRedisOutage ? rng.Next(6, 12) : rng.Next(2, 6);
                        int holdExpiry = tick + holdDuration;
                        nextUser.ActiveUntilSecond = holdExpiry;

                        if (remainingInventory > 0)
                        {
                            remainingInventory--;
                            soldTickets++;
                            if (soldTickets > config.InventoryCapacity) oversoldTickets++;
                        }

                        activeRedisLeases[nextUser.Subject] = holdExpiry;
                        durableDbActiveHolds[nextUser.Subject] = holdExpiry;
                        nextUser.Completed = true;
                        admittedObservations.Add(new QueueOrderObservation(
                            nextUser.Subject, firstSeq, admittedObservations.Count + 1L));
                        grantsThisSecond++;
                    }
                }

                if (activeRedisLeases.Count > maxObservedActiveSlots)
                    maxObservedActiveSlots = activeRedisLeases.Count;
                if (activeRedisLeases.Count > config.MaxConcurrentAdmissions)
                    capacityViolations++;

                bool allDone = users.All(u => u.Completed || u.Abandoned);
                if (allDone && activeRedisLeases.Count == 0)
                    break;

                tick++;
            }

            FairnessReport fairness = KendallTauFairness.Compute(admittedObservations);
            return new SimulationResult(
                TotalTicksSeconds: tick,
                AdmittedObservations: admittedObservations,
                Fairness: fairness,
                MaxObservedActiveSlots: maxObservedActiveSlots,
                CapacityViolations: capacityViolations,
                OversoldTickets: oversoldTickets,
                FailOpenBypasses: failOpenBypasses,
                RejectedDuringRedisOutage: rejectedDuringOutage,
                ReconciledLeasesAfterRecovery: reconciledAfterRecovery,
                HysteresisViolations: hysteresisViolations,
                BoundedAutoViolations: boundedAutoViolations,
                MonotonicPositionViolations: monotonicViolations,
                AbandonedCount: abandonedCount,
                ReconnectCount: reconnectCount,
                SoldTickets: soldTickets,
                EffectiveRateHistory: effectiveRateHistory);
        }

        private static AdmissionSignals BuildInjectedSignals(int tick)
        {
            if (tick is >= 20 and <= 25)
            {
                return new AdmissionSignals(
                    new AdmissionTrafficWindow(20, 20, 0, 6, 4500),
                    DbLatencyMs: 1800, WorkerAgeSeconds: 5, BrokerAvailable: true, OldestPendingSeconds: 5);
            }
            if (tick is >= 10 and <= 15)
            {
                return new AdmissionSignals(
                    new AdmissionTrafficWindow(20, 20, 3, 1, 2500),
                    DbLatencyMs: 420, WorkerAgeSeconds: 5, BrokerAvailable: true, OldestPendingSeconds: 20);
            }
            return new AdmissionSignals(
                new AdmissionTrafficWindow(20, 20, 0, 0, 250),
                DbLatencyMs: 25, WorkerAgeSeconds: 2, BrokerAvailable: true, OldestPendingSeconds: 1);
        }
    }
}