using TixFlow.WaitingRoom.Core.Runtime;
using TixFlow.WaitingRoom.SimTests.Simulation;

namespace TixFlow.WaitingRoom.SimTests.Tests;

public sealed class DstConfigurationAndScheduleTests
{
    [Fact]
    public void BuildStandard27Cells_CoversFullKoopmansCartesianProductWithoutDuplicates()
    {
        var cells = SimulationMatrix.BuildStandard27Cells();

        Assert.Equal(27, cells.Count);
        Assert.Equal(27, cells.Select(c => c.CellId).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(27, cells.Select(c => (c.TargetUserCount, c.TotalUserCount, c.NodesAddedRemoved)).Distinct().Count());

        foreach (var cell in cells)
        {
            var config = cell.CreateConfig(runId: 12345UL);
            config.Validate();
            Assert.Equal(8, config.StartingNodeCount);
            Assert.Equal(10, config.MinNetworkLatencyMs);
            Assert.Equal(20, config.MaxNetworkLatencyMs);
            Assert.Equal(600, config.TicketRefreshIntervalMs);
            Assert.Equal(500, config.FaultDetectionPeriodMs);
            Assert.Equal(200, config.FaultDetectionTimeoutMs);
            Assert.Equal(1_000, config.EvictionIntervalMs);
            Assert.Equal(0.005, config.TargetKendallTau);
        }
    }

    [Fact]
    public void SimulationConfig_RejectsInvalidParameters()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulationConfig { RunId = 1, StartingNodeCount = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulationConfig { RunId = 1, TargetUserCount = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulationConfig { RunId = 1, MinNetworkLatencyMs = 25, MaxNetworkLatencyMs = 10 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulationConfig { RunId = 1, TicketRefreshIntervalMs = 600, TicketExpiryMs = 600 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulationConfig { RunId = 1, UserDropoutRate = 1.0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulationConfig { RunId = 1, TargetKendallTau = -0.01 }.Validate());
    }

    [Fact]
    public void SimulationEventSchedule_IsDeterministicAndKeepsMinimumClusterSizeUnderHeavyChurn()
    {
        var config = new SimulationConfig
        {
            RunId = 987654321UL,
            StartingNodeCount = 3,
            TotalUserCount = 500,
            NodesAddedRemoved = 10,
            UserDropoutRate = 0.2,
        };

        var scheduleA = SimulationEventSchedule.Generate(config, new SeededRandom(config.RunId));
        var scheduleB = SimulationEventSchedule.Generate(config, new SeededRandom(config.RunId));

        Assert.Equal(500, scheduleA.Arrivals.Count);
        Assert.Equal(10, scheduleA.ChurnEvents.Count);
        Assert.Equal(scheduleA.Arrivals, scheduleB.Arrivals);
        Assert.Equal(scheduleA.ChurnEvents, scheduleB.ChurnEvents);

        // Verify planned live node count never drops below 2 across all churn events
        var live = config.StartingNodeCount;
        foreach (var churn in scheduleA.ChurnEvents)
        {
            live += churn.Kind == ClusterChurnKind.NodeJoin ? 1 : -1;
            Assert.True(live >= 2, $"Planned live nodes dropped to {live} at churn index {churn.ChurnIndex}.");
        }

        // Dropouts roughly match 20% rate and always schedule strictly after join tick
        var dropoutCount = scheduleA.Arrivals.Count(a => a.WillDropOut);
        Assert.InRange(dropoutCount, 50, 160);
        Assert.All(
            scheduleA.Arrivals.Where(a => a.WillDropOut),
            a => Assert.True(a.DropoutTickMs.HasValue && a.DropoutTickMs.Value > a.JoinTickMs));
    }

    [Fact]
    public void DeriveRunId_ProducesDistinctDeterministicSeedsAcrossAll27CellsAndRepetitions()
    {
        var seeds = new HashSet<ulong>();
        for (var cell = 0; cell < 27; cell++)
        {
            for (var rep = 0; rep < 50; rep++)
            {
                var seedA = SimulationMatrix.DeriveRunId(cell, rep);
                var seedB = SimulationMatrix.DeriveRunId(cell, rep);
                Assert.Equal(seedA, seedB);
                Assert.True(seeds.Add(seedA), $"Seed collision at cell={cell}, rep={rep}.");
            }
        }

        Assert.Equal(27 * 50, seeds.Count);
    }
}
