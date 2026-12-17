using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Runtime;

namespace TixFlow.WaitingRoom.Core.Membership;

public enum MembershipChangeKind
{
    Add = 0,
    Remove = 1,
    ConflictRebuild = 2,
}

/// <summary>
/// Sent by a newly started node to an existing cluster member asking to join the waiting room
/// network (Koopmans 2024, Sec. 4.4).
/// </summary>
public sealed record MembershipJoinRequestMessage(NodeId JoiningNode) : INodeMessage;

/// <summary>
/// Broadcast to all nodes whenever a membership change modifies or deterministically rebuilds
/// the QPID spanning tree (Koopmans 2024, Sec. 4.7, 4.7.1 &amp; 4.7.4).
/// </summary>
public sealed record MembershipTreeUpdateMessage(
    NodeId Sender,
    SpanningTree Tree,
    MembershipChangeKind ChangeKind,
    NodeId ChangedNode) : INodeMessage;
