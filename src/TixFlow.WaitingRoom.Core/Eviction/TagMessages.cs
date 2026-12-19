using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Protocol;
using TixFlow.WaitingRoom.Core.Runtime;

namespace TixFlow.WaitingRoom.Core.Eviction;

/// <summary>
/// Aggregated counts collected across the QPID spanning tree via TAG (Koopmans 2024, Sec. 4.5.2).
/// </summary>
public readonly record struct TagAggregateCounts(
    int ActiveOnSiteCount,
    int WaitingQueueCount,
    int UnclaimedEvictedCount,
    long DispatchedDeleteMins = 0,
    long CompletedDeleteMins = 0)
{
    public static TagAggregateCounts Zero => new(0, 0, 0, 0, 0);

    public int InFlightDeleteMinCount =>
        (int)Math.Clamp(DispatchedDeleteMins - CompletedDeleteMins, 0L, int.MaxValue);

    public static TagAggregateCounts Add(TagAggregateCounts left, TagAggregateCounts right)
        => new(
            checked(left.ActiveOnSiteCount + right.ActiveOnSiteCount),
            checked(left.WaitingQueueCount + right.WaitingQueueCount),
            checked(left.UnclaimedEvictedCount + right.UnclaimedEvictedCount),
            checked(left.DispatchedDeleteMins + right.DispatchedDeleteMins),
            checked(left.CompletedDeleteMins + right.CompletedDeleteMins));

    public static TagAggregateCounts operator +(TagAggregateCounts left, TagAggregateCounts right)
        => Add(left, right);
}

/// <summary>
/// TAG fan-out request initiated by the current QPID root and forwarded down the spanning tree
/// (Koopmans 2024, Sec. 4.5.2 &amp; 5.2). Higher <see cref="Iteration"/> strictly supersedes older rounds.
/// </summary>
public sealed record TagAggregateRequestMessage(
    NodeId Sender,
    long Iteration,
    NodeId InitiatorRoot) : INodeMessage;

/// <summary>
/// TAG fan-in response carrying subtree summed counts and merged join-time histogram back toward
/// the initiating QPID root (Koopmans 2024, Sec. 4.5.2 &amp; 9.1).
/// </summary>
public sealed record TagAggregateResponseMessage(
    NodeId Sender,
    long Iteration,
    TagAggregateCounts Counts,
    JoinTimeHistogram? Histogram = null) : INodeMessage;

/// <summary>
/// TAG fan-out dissemination sent by the QPID root down the spanning tree after completing an
/// aggregation round (DVWR-P7 / Koopmans Sec. 9.1 &amp; 9.2). Distributes the cluster-wide
/// join-time histogram (for accurate position/ETA estimation), per-node fast-path user slots
/// (for low-traffic frictionless entry), and AI-controlled refresh interval / traffic regime.
/// </summary>
public sealed record TagDisseminationMessage(
    NodeId Sender,
    long Iteration,
    TagAggregateCounts GlobalCounts,
    JoinTimeHistogram GlobalHistogram,
    double ObservedEvictionRatePerSecond,
    int TotalFastPathSlots,
    IReadOnlyDictionary<NodeId, int> FastPathSlotAllocations,
    int EffectiveRefreshIntervalMs,
    TrafficRegime TrafficRegime) : INodeMessage;

/// <summary>
/// Latest cluster-wide TAG summary cached on a node for O(1) position estimation,
/// dynamic ETA computation, and fast-path slot accounting.
/// </summary>
public sealed record TagClusterSnapshot(
    long Iteration,
    long ReceivedAtUnixMs,
    TagAggregateCounts GlobalCounts,
    JoinTimeHistogram GlobalHistogram,
    double ObservedEvictionRatePerSecond,
    int AllocatedFastPathSlots,
    int EffectiveRefreshIntervalMs,
    TrafficRegime TrafficRegime);

/// <summary>
/// Summary of a completed root-level TAG aggregation and the number of QPID <c>deleteMin</c>
/// evictions and fast-path slots dispatched from it.
/// </summary>
public sealed record TagEvictionSummary(
    long Iteration,
    long CompletedAtUnixMs,
    TagAggregateCounts Counts,
    int DesiredUserCount,
    int EvictedCount,
    int DispatchedFastPathSlots = 0,
    double ObservedEvictionRatePerSecond = 0d);

/// <summary>
/// Summary of expired entries purged during a periodic cleanup cycle.
/// </summary>
public sealed record NodeCleanupSummary(
    int ExpiredWaitingTickets,
    int ExpiredEvictedTickets,
    int ExpiredActivePasses);
