using TixFlow.WaitingRoom.Core.Eviction;
using TixFlow.WaitingRoom.Core.Membership;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Protocol;
using TixFlow.WaitingRoom.Core.Qpid;
using TixFlow.WaitingRoom.Core.Queue;

namespace TixFlow.WaitingRoom.Node.Contracts;

public sealed record QueueWeightDto(long JoinTimeMs, Guid TicketId, uint NodeId)
{
    public static QueueWeightDto? FromCore(QueueWeight? weight)
        => weight.HasValue
            ? new QueueWeightDto(weight.Value.JoinTimeMs, weight.Value.TicketId.Value, weight.Value.NodeId.Value)
            : null;

    public QueueWeight ToCore()
        => new(JoinTimeMs, new TicketIdentifier(TicketId), new NodeId(NodeId));
}

public sealed record QpidUpdateDto(
    Guid EventSessionId,
    uint SenderNodeId,
    QueueWeightDto? MinWeight,
    ulong SequenceNumber)
{
    public QpidUpdateMessage ToCore()
        => new(new NodeId(SenderNodeId), MinWeight?.ToCore(), SequenceNumber);
}

public sealed record QpidFindRootDto(
    Guid EventSessionId,
    uint SenderNodeId,
    QueueWeightDto? SenderBranchWeight,
    ulong SequenceNumber,
    long TimestampMs)
{
    public QpidFindRootMessage ToCore()
        => new(new NodeId(SenderNodeId), SenderBranchWeight?.ToCore(), SequenceNumber, TimestampMs);
}

public sealed record QpidDeleteMinDto(
    Guid EventSessionId,
    uint SenderNodeId,
    ulong RequiredSequence)
{
    public QpidDeleteMinMessage ToCore()
        => new(new NodeId(SenderNodeId), RequiredSequence);
}

public sealed record TagAggregateRequestDto(
    Guid EventSessionId,
    uint SenderNodeId,
    long Iteration,
    uint InitiatorRootNodeId)
{
    public TagAggregateRequestMessage ToCore()
        => new(new NodeId(SenderNodeId), Iteration, new NodeId(InitiatorRootNodeId));
}

public sealed record JoinTimeHistogramDto(
    long MinJoinTimeMs,
    long MaxJoinTimeMs,
    int TotalCount,
    int[] Buckets,
    long[] HeadJoinTimesMs)
{
    public static JoinTimeHistogramDto FromCore(JoinTimeHistogram? histogram)
    {
        if (histogram is null || histogram.IsEmpty)
        {
            return new JoinTimeHistogramDto(0, 0, 0, Array.Empty<int>(), Array.Empty<long>());
        }

        return new JoinTimeHistogramDto(
            histogram.MinJoinTimeMs,
            histogram.MaxJoinTimeMs,
            histogram.TotalCount,
            histogram.Buckets.ToArray(),
            histogram.HeadJoinTimesMs.ToArray());
    }

    public JoinTimeHistogram ToCore()
        => TotalCount <= 0
            ? JoinTimeHistogram.Empty
            : new JoinTimeHistogram(MinJoinTimeMs, MaxJoinTimeMs, TotalCount, Buckets, HeadJoinTimesMs);
}

public sealed record TagAggregateResponseDto(
    Guid EventSessionId,
    uint SenderNodeId,
    long Iteration,
    int ActiveOnSiteCount,
    int WaitingQueueCount,
    int UnclaimedEvictedCount,
    JoinTimeHistogramDto? Histogram = null,
    long DispatchedDeleteMins = 0,
    long CompletedDeleteMins = 0)
{
    public TagAggregateResponseMessage ToCore()
        => new(
            new NodeId(SenderNodeId),
            Iteration,
            new TagAggregateCounts(ActiveOnSiteCount, WaitingQueueCount, UnclaimedEvictedCount, DispatchedDeleteMins, CompletedDeleteMins),
            Histogram?.ToCore());
}

public sealed record TagDisseminationDto(
    Guid EventSessionId,
    uint SenderNodeId,
    long Iteration,
    int ActiveOnSiteCount,
    int WaitingQueueCount,
    int UnclaimedEvictedCount,
    JoinTimeHistogramDto? Histogram,
    double ObservedEvictionRatePerSecond,
    int TotalFastPathSlots,
    Dictionary<uint, int>? FastPathSlotAllocations,
    int EffectiveRefreshIntervalMs,
    TrafficRegime TrafficRegime)
{
    public TagDisseminationMessage ToCore()
    {
        var allocations = new Dictionary<NodeId, int>();
        if (FastPathSlotAllocations is not null)
        {
            foreach (var (nodeId, slots) in FastPathSlotAllocations)
            {
                if (nodeId > 0 && slots > 0)
                {
                    allocations[new NodeId(nodeId)] = slots;
                }
            }
        }

        return new TagDisseminationMessage(
            new NodeId(SenderNodeId),
            Iteration,
            new TagAggregateCounts(ActiveOnSiteCount, WaitingQueueCount, UnclaimedEvictedCount),
            Histogram?.ToCore() ?? JoinTimeHistogram.Empty,
            ObservedEvictionRatePerSecond,
            TotalFastPathSlots,
            allocations,
            EffectiveRefreshIntervalMs,
            TrafficRegime);
    }
}

public sealed record SwimPingDto(
    Guid EventSessionId,
    uint SenderNodeId,
    ulong ProbeId)
{
    public SwimPingMessage ToCore() => new(new NodeId(SenderNodeId), ProbeId);
}

public sealed record SwimAckDto(
    Guid EventSessionId,
    uint SenderNodeId,
    ulong ProbeId)
{
    public SwimAckMessage ToCore() => new(new NodeId(SenderNodeId), ProbeId);
}

public sealed record SpanningTreeEdgeDto(uint Lower, uint Higher);

public sealed record SpanningTreeDto(
    ulong IterationNumber,
    uint[] Nodes,
    SpanningTreeEdgeDto[] Edges)
{
    public static SpanningTreeDto FromCore(SpanningTree tree)
        => new(
            tree.IterationNumber,
            tree.Nodes.Select(n => n.Value).ToArray(),
            tree.Edges.Select(e => new SpanningTreeEdgeDto(e.Lower.Value, e.Higher.Value)).ToArray());

    public SpanningTree ToCore()
        => new(
            IterationNumber,
            Nodes.Select(n => new NodeId(n)),
            Edges.Select(e => new SpanningTreeEdge(new NodeId(e.Lower), new NodeId(e.Higher))));
}

public sealed record MembershipJoinDto(
    Guid EventSessionId,
    uint JoiningNodeId,
    string? JoiningNodeUrl);

public sealed record MembershipTreeUpdateDto(
    Guid EventSessionId,
    uint SenderNodeId,
    SpanningTreeDto Tree,
    MembershipChangeKind ChangeKind,
    uint ChangedNodeId,
    Dictionary<uint, string>? PeerEndpoints);

public sealed record PeerRegisterRequestDto(
    uint NodeId,
    string PublicUrl);

public sealed record PeerRegisterResponseDto(
    uint ResponderNodeId,
    Dictionary<uint, string> KnownPeers,
    Guid[] ActiveSessionIds);

// --- Client Protocol DTOs (/cluster/*) ---

public sealed record ClusterJoinRequestDto(
    Guid EventSessionId,
    string Subject,
    int? DesiredUserCount = null);

public sealed record ClusterJoinResponseDto(
    uint NodeId,
    Guid QueueId,
    Guid EventSessionId,
    string Status,
    bool FastPathGranted,
    string? SignedTicket,
    string? SignedPass,
    int? PositionEstimate,
    long JoinTimeMs,
    long NextRefreshTimeMs,
    long ExpiresAtUnixMs,
    int? EstimatedWaitSeconds = null,
    TrafficRegime TrafficRegime = TrafficRegime.Normal);

public sealed record ClusterCheckInRequestDto(
    string SignedTicket,
    Guid EventSessionId,
    string Subject);

public sealed record ClusterCheckInResponseDto(
    uint NodeId,
    Guid QueueId,
    Guid EventSessionId,
    string Status,
    string SignedTicket,
    int? PositionEstimate,
    long NextRefreshTimeMs,
    long ExpiresAtUnixMs,
    bool CanLeave,
    bool RequeuedOnFailover,
    int? EstimatedWaitSeconds = null,
    TrafficRegime TrafficRegime = TrafficRegime.Normal);

public sealed record ClusterLeaveRequestDto(
    string SignedTicket,
    Guid EventSessionId,
    string Subject);

public sealed record ClusterLeaveResponseDto(
    uint NodeId,
    Guid TicketId,
    Guid EventSessionId,
    string SignedPass,
    long QueueJoinTimeMs,
    long EvictionTimeMs,
    long PassCreationTimeMs,
    long ExpiresAtUnixMs);

public sealed record ClusterAbandonRequestDto(
    string SignedTicket,
    Guid EventSessionId,
    string Subject);

public sealed record ClusterAbandonResponseDto(
    bool Removed);

public sealed record ClusterPassRefreshRequestDto(
    string SignedPass,
    Guid EventSessionId,
    string Subject);

public sealed record ClusterPassRefreshResponseDto(
    uint NodeId,
    string SignedPass,
    long ExpiresAtUnixMs);

public sealed record ClusterPassReleaseRequestDto(
    Guid TicketId,
    Guid EventSessionId);

public sealed record ClusterPassReleaseResponseDto(
    bool Released);

public sealed record ClusterPolicyUpdateRequestDto(
    int DesiredUserCount,
    int? FastPathSlotBudget = null,
    int? RefreshIntervalMs = null,
    TrafficRegime? TrafficRegime = null);

public sealed record SessionStatusDto(
    Guid EventSessionId,
    uint NodeId,
    bool IsInitialized,
    bool IsWaitingForParentElection,
    ulong TreeIteration,
    uint[] Members,
    uint[] Neighbors,
    bool IsRoot,
    uint? ParentNodeId,
    int LocalQueueCount,
    int EvictedCount,
    int ActivePassCount,
    int DesiredUserCount,
    int ConflictRebuildCount,
    int AvailableFastPathSlots = 0,
    int FastPathSlotBudget = 0,
    int EffectiveRefreshIntervalMs = 3_000,
    TrafficRegime TrafficRegime = TrafficRegime.Normal,
    double ObservedEvictionRatePerSecond = 0d,
    int? GlobalWaitingEstimate = null,
    int? GlobalActiveEstimate = null);

public sealed record NodeClusterStatusDto(
    uint NodeId,
    string PublicUrl,
    Dictionary<uint, string> KnownPeers,
    SessionStatusDto[] Sessions);
