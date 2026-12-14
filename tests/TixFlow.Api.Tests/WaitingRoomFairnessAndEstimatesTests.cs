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
}