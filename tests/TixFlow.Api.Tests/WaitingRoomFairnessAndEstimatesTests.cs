using TixFlow.Application.WaitingRoom;

namespace TixFlow.Api.Tests;

public sealed class WaitingRoomFairnessAndEstimatesTests
{
    [Fact]
    public void KendallTau_PerfectFifoReturnsZeroAndMeetsTarget()
    {
        var observations = Enumerable.Range(1, 250)
            .Select(i => new QueueOrderObservation($"entry-{i:D4}", i * 10L, 10_000L + i * 25L))
            .ToArray();

        FairnessReport report = KendallTauFairness.Compute(observations);

        Assert.Equal(250, report.SampleSize);
        Assert.Equal(0, report.DiscordantPairs);
        Assert.Equal(31_125, report.TotalPairs);
        Assert.Equal(0.0, report.NormalizedTau);
        Assert.Equal(0, report.MaxBackwardDisplacement);
        Assert.True(report.MeetsTarget);
    }

    [Fact]
    public void KendallTau_ReversedOrderReturnsOneAndFailsTarget()
    {
        string[] joinOrder = ["u1", "u2", "u3", "u4", "u5"];
        string[] exitOrder = ["u5", "u4", "u3", "u2", "u1"];

        FairnessReport report = KendallTauFairness.Compute(joinOrder, exitOrder);

        Assert.Equal(5, report.SampleSize);
        Assert.Equal(10, report.DiscordantPairs);
        Assert.Equal(10, report.TotalPairs);
        Assert.Equal(1.0, report.NormalizedTau, 12);
        Assert.Equal(4, report.MaxBackwardDisplacement);
        Assert.False(report.MeetsTarget);
    }

    [Fact]
    public void KendallTau_SingleAdjacentSwapOnLargeQueueStaysWellBelowTarget()
    {
        int n = 2_500;
        string[] joinOrder = Enumerable.Range(0, n).Select(i => $"u-{i}").ToArray();
        string[] exitOrder = (string[])joinOrder.Clone();
        (exitOrder[42], exitOrder[43]) = (exitOrder[43], exitOrder[42]);

        FairnessReport report = KendallTauFairness.Compute(joinOrder, exitOrder);

        Assert.Equal(n, report.SampleSize);
        Assert.Equal(1, report.DiscordantPairs);
        Assert.Equal((long)n * (n - 1) / 2, report.TotalPairs);
        Assert.True(report.NormalizedTau < 0.000001);
        Assert.Equal(1, report.MaxBackwardDisplacement);
        Assert.True(report.MeetsTarget);
    }

    [Fact]
    public void KendallTau_HandlesZeroAndSingleEntrySafely()
    {
        FairnessReport empty = KendallTauFairness.Compute(Array.Empty<string>(), Array.Empty<string>());
        FairnessReport single = KendallTauFairness.Compute(["only"], ["only"]);

        Assert.Equal(0.0, empty.NormalizedTau);
        Assert.True(empty.MeetsTarget);
        Assert.Equal(0.0, single.NormalizedTau);
        Assert.True(single.MeetsTarget);
    }

    [Fact]
    public void KendallTau_RejectsDuplicatesAndMismatchedSets()
    {
        Assert.Throws<ArgumentException>(() => KendallTauFairness.Compute(["a", "a"], ["a", "a"]));
        Assert.Throws<ArgumentException>(() => KendallTauFairness.Compute(["a", "b"], ["a", "c"]));
        Assert.Throws<ArgumentException>(() => KendallTauFairness.Compute(["a", "b"], ["a"]));
    }

    [Theory]
    [InlineData(50L, null, 50L)]
    [InlineData(40L, 50L, 40L)]
    [InlineData(55L, 50L, 50L)]
    [InlineData(null, 50L, 50L)]
    [InlineData(0L, 50L, 50L)]
    [InlineData(null, null, null)]
    public void ClampMonotonicPosition_NeverMovesPositionBackwards(long? current, long? previous, long? expected)
    {
        Assert.Equal(expected, WaitingRoomEstimates.ClampMonotonicPosition(current, previous));
    }

    [Theory]
    [InlineData(1L, 10, 1)]
    [InlineData(10L, 10, 1)]
    [InlineData(11L, 10, 2)]
    [InlineData(250L, 25, 10)]
    [InlineData(100L, 0, null)]
    [InlineData(100L, -5, null)]
    [InlineData(0L, 10, null)]
    [InlineData(null, 10, null)]
    [InlineData(5_000_000L, 1, WaitingRoomEstimates.MaxEstimatedWaitSeconds)]
    public void EstimateWaitSeconds_ComputesBoundedEtaOrNullWhenPaused(
        long? position, int effectiveRate, int? expectedSeconds)
    {
        Assert.Equal(expectedSeconds, WaitingRoomEstimates.EstimateWaitSeconds(position, effectiveRate));
    }
}