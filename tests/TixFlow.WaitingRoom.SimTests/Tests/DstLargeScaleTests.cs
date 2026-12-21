using TixFlow.WaitingRoom.SimTests.Simulation;

namespace TixFlow.WaitingRoom.SimTests.Tests;

/// <summary>
/// Large-scale Advanced DST suite (Koopmans 2024, Sec. 9.4) pushing beyond the original thesis's
/// 2,500-user ceiling to 5,000 and 10,000 simulated users with dynamic node churn, mid-queue
/// user dropouts, and interlaced tick dispatch.
/// </summary>
public sealed class DstLargeScaleTests
{
    [Fact]
    public void LargeScale_FiveThousandUsersWithChurnDropoutsAndInterlacing_MaintainsInvariantsAndFairness()
    {
        var config = new SimulationConfig
        {
            RunId = 805000UL,
            ScenarioName = "large-5000-U5000-T100-C5",
            StartingNodeCount = 8,
            TargetUserCount = 100,
            TotalUserCount = 5_000,
            NodesAddedRemoved = 5,
            UserDropoutRate = 0.10,
            InterlaceMessages = true,
            UserArrivalWindowMs = 10_000,
            MaxSimulationDurationMs = 600_000,
        };

        var result = new DstSimulationEngine().Run(config);

        Assert.True(
            result.Completed && !result.TimedOut,
            $"5,000-user run failed to complete. Violations: {string.Join(" | ", result.InvariantViolations)}");
        Assert.Equal(5_000, result.TotalUsersCompleted + result.TotalUsersDroppedOut);
        Assert.Empty(result.InvariantViolations);
        Assert.Equal(0, result.TotalMonotonicPositionViolations);
        Assert.True(
            result.EvictionFairness.NormalizedTau <= 0.005,
            $"5,000-user tau {result.EvictionFairness.NormalizedTau:E4} exceeded 0.005.");
    }

    [Fact]
    public void LargeScale_TenThousandUsersWithChurnAndInterlacing_MaintainsInvariantsAndFairness()
    {
        var config = new SimulationConfig
        {
            RunId = 810000UL,
            ScenarioName = "large-10000-U10000-TINF-C3",
            StartingNodeCount = 8,
            TargetUserCount = SimulationConfig.InfiniteTargetUserCount,
            TotalUserCount = 10_000,
            NodesAddedRemoved = 3,
            UserDropoutRate = 0.05,
            InterlaceMessages = true,
            UserArrivalWindowMs = 15_000,
            MaxSimulationDurationMs = 900_000,
        };

        var result = new DstSimulationEngine().Run(config);

        Assert.True(
            result.Completed && !result.TimedOut,
            $"10,000-user run failed to complete. Violations: {string.Join(" | ", result.InvariantViolations)}");
        Assert.Equal(10_000, result.TotalUsersCompleted + result.TotalUsersDroppedOut);
        Assert.Empty(result.InvariantViolations);
        Assert.Equal(0, result.TotalMonotonicPositionViolations);
        Assert.True(
            result.EvictionFairness.NormalizedTau <= 0.005,
            $"10,000-user tau {result.EvictionFairness.NormalizedTau:E4} exceeded 0.005.");
    }
}
