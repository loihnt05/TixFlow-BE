using TixFlow.WaitingRoom.Core.Runtime;

namespace TixFlow.WaitingRoom.SimTests.Simulation;

public enum ClusterChurnKind
{
    NodeCrash = 0,
    NodeJoin = 1,
}

public sealed record ScheduledUserArrival(
    int UserId,
    string Subject,
    long JoinTickMs,
    bool WillDropOut,
    long? DropoutTickMs);

public sealed record ScheduledClusterChurn(
    int ChurnIndex,
    long TriggerTickMs,
    ClusterChurnKind Kind);

/// <summary>
/// Pre-computed, seed-deterministic workload and fault-injection schedule for a DST run
/// (Koopmans 2024, Sec. 6.1.3 &amp; 9.4). Separates schedule generation from 1ms execution
/// so schedules can be inspected, logged, and replayed bit-for-bit.
/// </summary>
public sealed class SimulationEventSchedule
{
    private readonly Dictionary<long, List<ScheduledUserArrival>> _arrivalsByTick;
    private readonly Dictionary<long, List<ScheduledClusterChurn>> _churnByTick;

    private SimulationEventSchedule(
        IReadOnlyList<ScheduledUserArrival> arrivals,
        IReadOnlyList<ScheduledClusterChurn> churnEvents,
        Dictionary<long, List<ScheduledUserArrival>> arrivalsByTick,
        Dictionary<long, List<ScheduledClusterChurn>> churnByTick)
    {
        Arrivals = arrivals;
        ChurnEvents = churnEvents;
        _arrivalsByTick = arrivalsByTick;
        _churnByTick = churnByTick;
    }

    public IReadOnlyList<ScheduledUserArrival> Arrivals { get; }

    public IReadOnlyList<ScheduledClusterChurn> ChurnEvents { get; }

    public long LastScheduledEventTickMs { get; private set; }

    public IReadOnlyList<ScheduledUserArrival> GetArrivalsAtTick(long tickMs)
        => _arrivalsByTick.TryGetValue(tickMs, out var list) ? list : [];

    public IReadOnlyList<ScheduledClusterChurn> GetChurnAtTick(long tickMs)
        => _churnByTick.TryGetValue(tickMs, out var list) ? list : [];

    public static SimulationEventSchedule Generate(SimulationConfig config, IDeterministicRandom random)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(random);
        config.Validate();

        var arrivals = new List<ScheduledUserArrival>(config.TotalUserCount);
        var arrivalsByTick = new Dictionary<long, List<ScheduledUserArrival>>();
        var maxTick = 0L;

        // 1. User join arrivals distributed across [1, UserArrivalWindowMs]
        var arrivalWindowEnd = (int)Math.Min(int.MaxValue - 1, config.UserArrivalWindowMs);
        var dropoutThreshold = (ulong)(config.UserDropoutRate * ulong.MaxValue);

        for (var userId = 1; userId <= config.TotalUserCount; userId++)
        {
            var joinTick = (long)random.NextInt(1, Math.Max(2, arrivalWindowEnd + 1));
            var willDropOut = config.UserDropoutRate > 0.0 && random.NextUInt64() < dropoutThreshold;
            long? dropoutTick = willDropOut
                ? joinTick + random.NextInt(100, 3_001)
                : null;

            var arrival = new ScheduledUserArrival(
                userId,
                $"user-{userId:D6}",
                joinTick,
                willDropOut,
                dropoutTick);

            arrivals.Add(arrival);
            if (!arrivalsByTick.TryGetValue(joinTick, out var bucket))
            {
                bucket = [];
                arrivalsByTick[joinTick] = bucket;
            }

            bucket.Add(arrival);
            if (joinTick > maxTick)
            {
                maxTick = joinTick;
            }
        }

        // 2. Dynamic cluster churn events (NodeCrash / NodeJoin) within the active queue window.
        // Always guarantees at least 2 live nodes remain planned so a single node never becomes isolated.
        var churnEvents = new List<ScheduledClusterChurn>(config.NodesAddedRemoved);
        var churnByTick = new Dictionary<long, List<ScheduledClusterChurn>>();

        if (config.NodesAddedRemoved > 0)
        {
            var churnStart = (int)Math.Min(500L, Math.Max(100L, config.UserArrivalWindowMs / 10));
            var churnEnd = (int)Math.Max(churnStart + 100L, config.UserArrivalWindowMs - 300L);
            var plannedLiveCount = config.StartingNodeCount;

            for (var i = 0; i < config.NodesAddedRemoved; i++)
            {
                var tick = (long)random.NextInt(churnStart, churnEnd + 1);
                ClusterChurnKind kind;
                if (plannedLiveCount <= 2)
                {
                    kind = ClusterChurnKind.NodeJoin;
                }
                else
                {
                    // Balanced mix of crashes and joins; ensure first churn on large clusters exercises crash recovery
                    kind = random.NextInt(0, 2) == 0
                        ? ClusterChurnKind.NodeCrash
                        : ClusterChurnKind.NodeJoin;
                }

                plannedLiveCount += kind == ClusterChurnKind.NodeJoin ? 1 : -1;

                var churn = new ScheduledClusterChurn(i, tick, kind);
                churnEvents.Add(churn);

                if (!churnByTick.TryGetValue(tick, out var churnBucket))
                {
                    churnBucket = [];
                    churnByTick[tick] = churnBucket;
                }

                churnBucket.Add(churn);
                if (tick > maxTick)
                {
                    maxTick = tick;
                }
            }

            churnEvents.Sort(static (a, b) =>
            {
                var cmp = a.TriggerTickMs.CompareTo(b.TriggerTickMs);
                return cmp != 0 ? cmp : a.ChurnIndex.CompareTo(b.ChurnIndex);
            });
        }

        return new SimulationEventSchedule(arrivals, churnEvents, arrivalsByTick, churnByTick)
        {
            LastScheduledEventTickMs = maxTick,
        };
    }
}
