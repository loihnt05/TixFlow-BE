using System.Globalization;

namespace TixFlow.WaitingRoom.Core.Primitives;

/// <summary>
/// Uniquely identifies a node in the Distributed Virtual Waiting Room cluster.
/// Ordered numerically to support deterministic lowest-ID tie-breaking (Koopmans 2024, Sec. 4.7.3)
/// and deterministic spanning tree reconstruction on conflicting updates (Sec. 4.7.4).
/// </summary>
public readonly record struct NodeId(uint Value) : IComparable<NodeId>
{
    public int CompareTo(NodeId other) => Value.CompareTo(other.Value);

    public static bool operator <(NodeId left, NodeId right) => left.Value < right.Value;

    public static bool operator <=(NodeId left, NodeId right) => left.Value <= right.Value;

    public static bool operator >(NodeId left, NodeId right) => left.Value > right.Value;

    public static bool operator >=(NodeId left, NodeId right) => left.Value >= right.Value;

    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Random, globally unique identifier assigned to a waiting room ticket and preserved
/// on the pass issued when the user leaves the queue (Koopmans 2024, Appendix A.1).
/// Uses unsigned big-endian byte comparison so tie-breaking is deterministic across platforms.
/// </summary>
public readonly record struct TicketIdentifier(Guid Value) : IComparable<TicketIdentifier>
{
    public bool IsEmpty => Value == Guid.Empty;

    public static TicketIdentifier Parse(string input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);
        return new TicketIdentifier(Guid.Parse(input));
    }

    public static bool TryParse(string? input, out TicketIdentifier identifier)
    {
        if (Guid.TryParse(input, out var parsed) && parsed != Guid.Empty)
        {
            identifier = new TicketIdentifier(parsed);
            return true;
        }

        identifier = default;
        return false;
    }

    public int CompareTo(TicketIdentifier other)
    {
        Span<byte> leftBytes = stackalloc byte[16];
        Span<byte> rightBytes = stackalloc byte[16];
        Value.TryWriteBytes(leftBytes, bigEndian: true, out _);
        other.Value.TryWriteBytes(rightBytes, bigEndian: true, out _);
        return leftBytes.SequenceCompareTo(rightBytes);
    }

    public static bool operator <(TicketIdentifier left, TicketIdentifier right) => left.CompareTo(right) < 0;

    public static bool operator <=(TicketIdentifier left, TicketIdentifier right) => left.CompareTo(right) <= 0;

    public static bool operator >(TicketIdentifier left, TicketIdentifier right) => left.CompareTo(right) > 0;

    public static bool operator >=(TicketIdentifier left, TicketIdentifier right) => left.CompareTo(right) >= 0;

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
}

/// <summary>
/// Identifies the TixFlow event session scope for an isolated waiting room instance.
/// </summary>
public readonly record struct EventSessionKey(Guid Value) : IComparable<EventSessionKey>
{
    public bool IsEmpty => Value == Guid.Empty;

    public int CompareTo(EventSessionKey other)
    {
        Span<byte> leftBytes = stackalloc byte[16];
        Span<byte> rightBytes = stackalloc byte[16];
        Value.TryWriteBytes(leftBytes, bigEndian: true, out _);
        other.Value.TryWriteBytes(rightBytes, bigEndian: true, out _);
        return leftBytes.SequenceCompareTo(rightBytes);
    }

    public static bool operator <(EventSessionKey left, EventSessionKey right) => left.CompareTo(right) < 0;

    public static bool operator <=(EventSessionKey left, EventSessionKey right) => left.CompareTo(right) <= 0;

    public static bool operator >(EventSessionKey left, EventSessionKey right) => left.CompareTo(right) > 0;

    public static bool operator >=(EventSessionKey left, EventSessionKey right) => left.CompareTo(right) >= 0;

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
}
