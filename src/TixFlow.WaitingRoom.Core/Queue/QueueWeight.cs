using TixFlow.WaitingRoom.Core.Primitives;

namespace TixFlow.WaitingRoom.Core.Queue;

/// <summary>
/// QPID priority weight made of three ordered components (Koopmans 2024, Sec. 4.3.3):
/// 1. <see cref="JoinTimeMs"/>: earlier join timestamp has higher priority (smaller value).
/// 2. <see cref="TicketId"/>: random, consistent tie-breaker for simultaneous joins.
/// 3. <see cref="NodeId"/>: ensures re-joined users after node crash occupy a distinct
///    position from their old entry because QPID forbids duplicate weights.
/// </summary>
public readonly record struct QueueWeight(
    long JoinTimeMs,
    TicketIdentifier TicketId,
    NodeId NodeId) : IComparable<QueueWeight>
{
    public int CompareTo(QueueWeight other)
    {
        var joinComparison = JoinTimeMs.CompareTo(other.JoinTimeMs);
        if (joinComparison != 0)
        {
            return joinComparison;
        }

        var ticketComparison = TicketId.CompareTo(other.TicketId);
        if (ticketComparison != 0)
        {
            return ticketComparison;
        }

        return NodeId.CompareTo(other.NodeId);
    }

    /// <summary>
    /// Compares two nullable weights where <c>null</c> represents an empty queue/branch
    /// (lowest priority, greater than any non-empty weight per Koopmans Sec. 3.3.1 &amp; 4.7.3).
    /// </summary>
    public static int CompareNullable(QueueWeight? left, QueueWeight? right)
    {
        if (left is null && right is null)
        {
            return 0;
        }

        if (left is null)
        {
            return 1;
        }

        if (right is null)
        {
            return -1;
        }

        return left.Value.CompareTo(right.Value);
    }

    /// <summary>
    /// Returns the higher-priority (smaller) of two nullable weights, treating <c>null</c> as empty.
    /// </summary>
    public static QueueWeight? MinNullable(QueueWeight? left, QueueWeight? right)
        => CompareNullable(left, right) <= 0 ? left : right;

    public static bool operator <(QueueWeight left, QueueWeight right) => left.CompareTo(right) < 0;

    public static bool operator <=(QueueWeight left, QueueWeight right) => left.CompareTo(right) <= 0;

    public static bool operator >(QueueWeight left, QueueWeight right) => left.CompareTo(right) > 0;

    public static bool operator >=(QueueWeight left, QueueWeight right) => left.CompareTo(right) >= 0;
}
