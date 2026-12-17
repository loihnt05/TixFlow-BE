using System.Buffers.Binary;
using TixFlow.WaitingRoom.Core.Primitives;

namespace TixFlow.WaitingRoom.Core.Runtime;

/// <summary>
/// Monotonic millisecond clock abstraction shared by live nodes and the 1ms-tick
/// Deterministic Simulation Testing (DST) harness (Koopmans 2024, Sec. 2.3 & 6.1.3).
/// </summary>
public interface ISimulationClock
{
    long NowUnixMs { get; }
}

/// <summary>
/// Production wall-clock implementation backed by UTC Unix time milliseconds.
/// </summary>
public sealed class SystemSimulationClock : ISimulationClock
{
    private long _lastObservedMs;

    public long NowUnixMs
    {
        get
        {
            var current = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            while (true)
            {
                var previous = Volatile.Read(ref _lastObservedMs);
                var monotonic = current >= previous ? current : previous;
                if (Interlocked.CompareExchange(ref _lastObservedMs, monotonic, previous) == previous)
                {
                    return monotonic;
                }
            }
        }
    }
}

/// <summary>
/// Deterministic controllable clock for unit tests and FoundationDB-style DST loops.
/// </summary>
public sealed class ManualSimulationClock : ISimulationClock
{
    private long _nowUnixMs;

    public ManualSimulationClock(long initialUnixMs = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialUnixMs);
        _nowUnixMs = initialUnixMs;
    }

    public long NowUnixMs => _nowUnixMs;

    public long AdvanceBy(long deltaMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(deltaMs);
        _nowUnixMs = checked(_nowUnixMs + deltaMs);
        return _nowUnixMs;
    }

    public void AdvanceTo(long targetUnixMs)
    {
        if (targetUnixMs < _nowUnixMs)
        {
            throw new ArgumentOutOfRangeException(
                nameof(targetUnixMs),
                targetUnixMs,
                $"Simulated clock must increase monotonically (current={_nowUnixMs}).");
        }

        _nowUnixMs = targetUnixMs;
    }
}

/// <summary>
/// Deterministic pseudo-random source seeded by simulation run ID so every DST run
/// is bit-for-bit reproducible regardless of runtime or OS (Koopmans 2024, Sec. 6.1.3).
/// </summary>
public interface IDeterministicRandom
{
    ulong NextUInt64();

    uint NextUInt32();

    int NextInt(int minInclusive, int maxExclusive);

    TicketIdentifier NextTicketIdentifier();

    void Shuffle<T>(Span<T> items);
}

/// <summary>
/// Explicit SplitMix64 PRNG implementation independent of BCL System.Random internals.
/// </summary>
public sealed class SeededRandom : IDeterministicRandom
{
    private ulong _state;

    public SeededRandom(ulong seed)
    {
        _state = seed;
    }

    public ulong NextUInt64()
    {
        _state = unchecked(_state + 0x9E3779B97F4A7C15UL);
        var z = _state;
        z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        return z ^ (z >> 31);
    }

    public uint NextUInt32() => (uint)(NextUInt64() >> 32);

    public int NextInt(int minInclusive, int maxExclusive)
    {
        if (minInclusive >= maxExclusive)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxExclusive),
                maxExclusive,
                $"maxExclusive ({maxExclusive}) must be greater than minInclusive ({minInclusive}).");
        }

        var range = (ulong)((long)maxExclusive - minInclusive);
        var threshold = unchecked(0UL - range) % range;

        while (true)
        {
            var sample = NextUInt64();
            if (sample >= threshold)
            {
                return (int)(minInclusive + (long)(sample % range));
            }
        }
    }

    public TicketIdentifier NextTicketIdentifier()
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(bytes[..8], NextUInt64());
        BinaryPrimitives.WriteUInt64BigEndian(bytes[8..], NextUInt64());

        // Set RFC 4122 version 4 and variant bits for valid non-empty UUIDs.
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);

        return new TicketIdentifier(new Guid(bytes, bigEndian: true));
    }

    public void Shuffle<T>(Span<T> items)
    {
        for (var i = items.Length - 1; i > 0; i--)
        {
            var j = NextInt(0, i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }
}

/// <summary>
/// Marker interface for inter-node protocol messages (QPID, TAG, SWIM, Membership).
/// </summary>
public interface INodeMessage;

/// <summary>
/// Abstract message delivery bus between DVWR cluster nodes.
/// Backed by an in-memory delayed queue in DST and HTTP/gRPC clients in live deployments.
/// </summary>
public interface INodeTransport
{
    void Send(NodeId from, NodeId to, INodeMessage message);

    void Broadcast(NodeId from, IReadOnlyCollection<NodeId> recipients, INodeMessage message);
}
