using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Queue;
using TixFlow.WaitingRoom.Core.Runtime;

namespace TixFlow.WaitingRoom.Core.Qpid;

/// <summary>
/// Lazy weight-table propagation message sent along spanning tree edges (Koopmans 2024, Sec. 3.3.1).
/// Carries a per-peer monotonic <see cref="SequenceNumber"/> for the non-FIFO channel workaround (Sec. 4.3.2).
/// </summary>
public sealed record QpidUpdateMessage(
    NodeId Sender,
    QueueWeight? MinWeight,
    ulong SequenceNumber) : INodeMessage;

/// <summary>
/// Root hand-off message initiated by the departing QPID root to realign parent pointers
/// toward the node holding the global minimum weight (Koopmans 2024, Sec. 3.3.1, 4.3.2 &amp; 4.3.3).
/// Carries the departing node's branch weight (excluding the target), a per-peer monotonic
/// <see cref="SequenceNumber"/>, and an explicit <see cref="TimestampMs"/>.
/// </summary>
public sealed record QpidFindRootMessage(
    NodeId Sender,
    QueueWeight? SenderBranchWeight,
    ulong SequenceNumber,
    long TimestampMs) : INodeMessage;

/// <summary>
/// Dequeue request forwarded along QPID parent pointers to the current root (Koopmans 2024, Sec. 4.3.1).
/// Unlike traditional QPID, no return message is sent back to the initiator because eviction
/// is recorded locally at the root holding the dequeued ticket.
/// <see cref="RequiredSequence"/> carries the sender's last outgoing sequence number to the target
/// so the receiver can distinguish a non-FIFO overtake of an in-flight <c>findRoot</c> from a
/// sequential burst arriving after the receiver already transferred rootship.
/// </summary>
public sealed record QpidDeleteMinMessage(NodeId Sender, ulong RequiredSequence = 0UL) : INodeMessage;
