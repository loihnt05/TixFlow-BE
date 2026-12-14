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
}