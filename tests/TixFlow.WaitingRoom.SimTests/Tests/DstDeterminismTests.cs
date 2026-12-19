using TixFlow.WaitingRoom.SimTests.Simulation;

namespace TixFlow.WaitingRoom.SimTests.Tests;

public sealed class DstDeterminismTests
{
    [Fact]
    public void DstSimulationEngine_SameRunIdProducesBitForBitIdenticalResultsUnderChurn()
    {
        var config = new SimulationConfig
        {
            RunId = 20261219UL,
            ScenarioName = "determinism-churn5",
            StartingNodeCount = 8,
            TargetUserCount = 100,
            TotalUserCount = 500,
            NodesAddedRemoved = 5,
            InterlaceMessages = true,
            UserDropoutRate = 0.05,
        };

        var engine = new DstSimulationEngine();
        var runA = engine.Run(config);
        var runB = engine.Run(config);

        Assert.True(runA.PassedAllChecks, $"Run A failed: Completed={runA.Completed}, TimedOut={runA.TimedOut}, Tau={runA.EvictionFairness.NormalizedTau}, Violations={string.Join(" | ", runA.InvariantViolations)}");
        Assert.Equal(runA.Completed, runB.Completed);
        Assert.Equal(runA.TimedOut, runB.TimedOut);
        Assert.Equal(runA.DrainTimeMs, runB.DrainTimeMs);
        Assert.Equal(runA.TotalUsersJoined, runB.TotalUsersJoined);
        Assert.Equal(runA.TotalUsersCompleted, runB.TotalUsersCompleted);
        Assert.Equal(runA.TotalUsersDroppedOut, runB.TotalUsersDroppedOut);
        Assert.Equal(runA.TotalFailoverRequeues, runB.TotalFailoverRequeues);
        Assert.Equal(runA.FinalLiveNodeCount, runB.FinalLiveNodeCount);
        Assert.Equal(runA.ConflictRebuildCount, runB.ConflictRebuildCount);
        Assert.Equal(runA.TotalClusterMessagesSent, runB.TotalClusterMessagesSent);
        Assert.Equal(runA.TotalClusterMessagesDelivered, runB.TotalClusterMessagesDelivered);
        Assert.Equal(runA.TotalClusterMessagesDropped, runB.TotalClusterMessagesDropped);
        Assert.Equal(runA.EvictionFairness, runB.EvictionFairness);
        Assert.Equal(runA.LeaveFairness, runB.LeaveFairness);
        Assert.Equal(runA.InvariantViolations, runB.InvariantViolations);
    }

    [Fact]
    public void DstSimulationEngine_BaselineEightNodeClusterWithZeroAndFiveChurnMeetsKendallTauTarget()
    {
        var engine = new DstSimulationEngine();

        var steadyResult = engine.Run(new SimulationConfig
        {
            RunId = 10001UL,
            ScenarioName = "steady-8node",
            StartingNodeCount = 8,
            TargetUserCount = 100,
            TotalUserCount = 500,
            NodesAddedRemoved = 0,
        });

        Assert.True(steadyResult.PassedAllChecks, $"Steady failed: Tau={steadyResult.EvictionFairness.NormalizedTau}, Violations={string.Join(" | ", steadyResult.InvariantViolations)}");
        Assert.Equal(500, steadyResult.TotalUsersCompleted);
        Assert.Equal(8, steadyResult.FinalLiveNodeCount);
        Assert.True(steadyResult.EvictionFairness.NormalizedTau <= 0.005);

        var churnResult = engine.Run(new SimulationConfig
        {
            RunId = 10002UL,
            ScenarioName = "churn5-8node",
            StartingNodeCount = 8,
            TargetUserCount = 100,
            TotalUserCount = 500,
            NodesAddedRemoved = 5,
        });

        Assert.True(churnResult.PassedAllChecks, $"Churn failed: Completed={churnResult.Completed}, TimedOut={churnResult.TimedOut}, Tau={churnResult.EvictionFairness.NormalizedTau}, Violations={string.Join(" | ", churnResult.InvariantViolations)}");
        Assert.Equal(500, churnResult.TotalUsersCompleted);
        Assert.Equal(0, churnResult.TotalMonotonicPositionViolations);
        Assert.True(churnResult.EvictionFairness.NormalizedTau <= 0.005);
    }
}
