using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Queue;
using TixFlow.WaitingRoom.Core.Runtime;

namespace TixFlow.Api.Tests.Dvwr;

public sealed class DvwrPrimitivesAndWeightTests
{
    [Fact]
    public void NodeId_OrdersNumericallyForLowestIdTieBreaking()
    {
        var ids = new[] { new NodeId(10), new NodeId(2), new NodeId(100), new NodeId(1) };
        Array.Sort(ids);

        Assert.Equal([new NodeId(1), new NodeId(2), new NodeId(10), new NodeId(100)], ids);
        Assert.True(new NodeId(1) < new NodeId(2));
        Assert.True(new NodeId(2) <= new NodeId(2));
        Assert.True(new NodeId(10) > new NodeId(2));
        Assert.True(new NodeId(10) >= new NodeId(10));
    }

    [Fact]
    public void TicketIdentifier_ComparesDeterministicallyInBigEndianOrder()
    {
        var lower = TicketIdentifier.Parse("00000001-0000-4000-8000-000000000000");
        var higher = TicketIdentifier.Parse("00000002-0000-4000-8000-000000000000");

        Assert.True(lower < higher);
        Assert.True(higher > lower);
        Assert.Equal(0, lower.CompareTo(lower));
        Assert.False(TicketIdentifier.TryParse(Guid.Empty.ToString(), out _));
        Assert.True(TicketIdentifier.TryParse(lower.ToString(), out var parsed));
        Assert.Equal(lower, parsed);
    }

    [Fact]
    public void ManualSimulationClock_EnforcesMonotonicProgression()
    {
        var clock = new ManualSimulationClock(1_000);

        Assert.Equal(1_000, clock.NowUnixMs);
        Assert.Equal(1_001, clock.AdvanceBy(1));
        clock.AdvanceTo(5_000);
        Assert.Equal(5_000, clock.NowUnixMs);

        Assert.Throws<ArgumentOutOfRangeException>(() => clock.AdvanceBy(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => clock.AdvanceTo(4_999));
    }

    [Fact]
    public void SeededRandom_IsBitForBitReproducibleAndDivergesAcrossSeeds()
    {
        var runA = new SeededRandom(42UL);
        var runB = new SeededRandom(42UL);
        var runOther = new SeededRandom(43UL);

        for (var i = 0; i < 64; i++)
        {
            var valA = runA.NextUInt64();
            var valB = runB.NextUInt64();
            Assert.Equal(valA, valB);

            Assert.Equal(runA.NextInt(10, 21), runB.NextInt(10, 21));
            Assert.Equal(runA.NextTicketIdentifier(), runB.NextTicketIdentifier());
        }

        var seqA = Enumerable.Range(0, 8).Select(_ => runA.NextUInt64()).ToArray();
        var seqOther = Enumerable.Range(0, 8).Select(_ => runOther.NextUInt64()).ToArray();
        Assert.NotEqual(seqA, seqOther);

        int[] shuffleA = [1, 2, 3, 4, 5, 6, 7, 8];
        int[] shuffleB = [1, 2, 3, 4, 5, 6, 7, 8];
        new SeededRandom(99UL).Shuffle(shuffleA.AsSpan());
        new SeededRandom(99UL).Shuffle(shuffleB.AsSpan());
        Assert.Equal(shuffleA, shuffleB);
    }

    [Fact]
    public void QueueWeight_OrdersByJoinTimeThenTicketIdThenNodeId()
    {
        var ticketLow = TicketIdentifier.Parse("00000001-0000-4000-8000-000000000001");
        var ticketHigh = TicketIdentifier.Parse("00000001-0000-4000-8000-000000000002");

        var earlier = new QueueWeight(1_000, ticketHigh, new NodeId(9));
        var sameTimeLowTicket = new QueueWeight(2_000, ticketLow, new NodeId(5));
        var sameTimeLowTicketRejoin = new QueueWeight(2_000, ticketLow, new NodeId(7));
        var sameTimeHighTicket = new QueueWeight(2_000, ticketHigh, new NodeId(1));

        QueueWeight[] unsorted =
        [
            sameTimeHighTicket,
            sameTimeLowTicketRejoin,
            earlier,
            sameTimeLowTicket,
        ];

        Array.Sort(unsorted);

        Assert.Equal(
            [earlier, sameTimeLowTicket, sameTimeLowTicketRejoin, sameTimeHighTicket],
            unsorted);

        // Strict total order sanity: anti-symmetry & transitivity
        for (var i = 0; i < unsorted.Length; i++)
        {
            Assert.Equal(0, unsorted[i].CompareTo(unsorted[i]));
            for (var j = i + 1; j < unsorted.Length; j++)
            {
                Assert.True(unsorted[i] < unsorted[j]);
                Assert.True(unsorted[j] > unsorted[i]);
            }
        }
    }

    [Fact]
    public void QueueWeight_CompareNullable_TreatsNullAsLowestPriorityEmptyBranch()
    {
        var w1 = new QueueWeight(1_000, TicketIdentifier.Parse("00000001-0000-4000-8000-000000000001"), new NodeId(1));
        var w2 = new QueueWeight(2_000, TicketIdentifier.Parse("00000001-0000-4000-8000-000000000001"), new NodeId(1));

        Assert.Equal(0, QueueWeight.CompareNullable(null, null));
        Assert.True(QueueWeight.CompareNullable(w1, null) < 0);
        Assert.True(QueueWeight.CompareNullable(null, w1) > 0);
        Assert.Equal(w1, QueueWeight.MinNullable(w1, null));
        Assert.Equal(w1, QueueWeight.MinNullable(null, w1));
        Assert.Equal(w1, QueueWeight.MinNullable(w2, w1));
        Assert.Null(QueueWeight.MinNullable(null, null));
    }
}
