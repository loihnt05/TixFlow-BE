using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Runtime;

namespace TixFlow.WaitingRoom.Core.Eviction;

/// <summary>
/// Aggregated counts collected across the QPID spanning tree via TAG (Koopmans 2024, Sec. 4.5.2).
/// </summary>
public readonly record struct TagAggregateCounts(
    int ActiveOnSiteCount,
    int WaitingQueueCount,
    int UnclaimedEvictedCount)
{
    public static TagAggregateCounts Zero => new(0, 0, 0);

    public static TagAggregateCounts Add(TagAggregateCounts left, TagAggregateCounts right)
        => new(
            checked(left.ActiveOnSiteCount + right.ActiveOnSiteCount),
            checked(left.WaitingQueueCount + right.WaitingQueueCount),
            checked(left.UnclaimedEvictedCount + right.UnclaimedEvictedCount));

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
/// TAG fan-in response carrying subtree summed counts back toward the initiating QPID root.
/// </summary>
public sealed record TagAggregateResponseMessage(
    NodeId Sender,
    long Iteration,
    TagAggregateCounts Counts) : INodeMessage;

/// <summary>
/// Summary of a completed root-level TAG aggregation and the number of QPID <c>deleteMin</c>
/// evictions triggered from it.
/// </summary>
public sealed record TagEvictionSummary(
    long Iteration,
    long CompletedAtUnixMs,
    TagAggregateCounts Counts,
    int DesiredUserCount,
    int EvictedCount);

/// <summary>
/// Summary of expired entries purged during a periodic cleanup cycle.
/// </summary>
public sealed record NodeCleanupSummary(
    int ExpiredWaitingTickets,
    int ExpiredEvictedTickets,
    int ExpiredActivePasses);
