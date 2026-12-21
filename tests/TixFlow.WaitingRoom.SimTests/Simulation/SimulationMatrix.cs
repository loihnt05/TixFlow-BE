namespace TixFlow.WaitingRoom.SimTests.Simulation;

/// <summary>
/// Descriptor for one cell of the Koopmans (2024, Table 6.1) 27-combination parameter matrix.
/// </summary>
public sealed record MatrixCellDefinition(
    int CellIndex,
    string CellId,
    int TargetUserCount,
    int TotalUserCount,
    int NodesAddedRemoved,
    long PassExpiryMs = 0)
{
    public string TargetLabel => TargetUserCount == SimulationConfig.InfiniteTargetUserCount
        ? "INF"
        : TargetUserCount.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public SimulationConfig CreateConfig(
        ulong runId,
        double userDropoutRate = 0.0,
        bool interlaceMessages = false)
    {
        var estimatedWaves = TargetUserCount == SimulationConfig.InfiniteTargetUserCount
            ? 10L
            : (long)Math.Ceiling((double)TotalUserCount / TargetUserCount);
        var perWaveMs = Math.Max(1_000L, PassExpiryMs + 1_000L);
        var qpidHopBudgetMs = TotalUserCount * 60L;
        var maxDurationMs = Math.Max(100_000L, Math.Max(estimatedWaves * perWaveMs, qpidHopBudgetMs) + 60_000L);

        return new SimulationConfig
        {
            RunId = runId,
            ScenarioName = CellId,
            StartingNodeCount = 8,
            TargetUserCount = TargetUserCount,
            TotalUserCount = TotalUserCount,
            NodesAddedRemoved = NodesAddedRemoved,
            MinNetworkLatencyMs = 10,
            MaxNetworkLatencyMs = 20,
            TicketRefreshIntervalMs = 600,
            TicketExpiryMs = 3_600,
            PassExpiryMs = PassExpiryMs,
            FaultDetectionPeriodMs = 500,
            FaultDetectionTimeoutMs = 200,
            EvictionIntervalMs = 1_000,
            CleanupIntervalMs = 1_000,
            UserArrivalWindowMs = 5_000,
            MaxSimulationDurationMs = maxDurationMs,
            IncludeUnclaimedEvictedInActiveCount = true,
            UserDropoutRate = userDropoutRate,
            InterlaceMessages = interlaceMessages,
        };
    }
}

/// <summary>
/// Standard Koopmans (2024, Table 6.1) 27-combination DST matrix plus TixFlow realistic
/// PassExpiry=10s and Advanced DST (Sec. 9.4) presets.
/// </summary>
public static class SimulationMatrix
{
    public static readonly int[] StandardTargets =
    [
        20,
        100,
        SimulationConfig.InfiniteTargetUserCount,
    ];

    public static readonly int[] StandardUserCounts = [100, 500, 2_500];

    public static readonly int[] StandardChurnCounts = [0, 1, 5];

    /// <summary>
    /// Returns all 27 cells of Koopmans Table 6.1:
    /// TargetUserCount in {20, 100, INF} x TotalUserCount in {100, 500, 2500} x NodesAddedRemoved in {0, 1, 5}.
    /// </summary>
    public static IReadOnlyList<MatrixCellDefinition> BuildStandard27Cells(long passExpiryMs = 0)
    {
        var cells = new List<MatrixCellDefinition>(27);
        var index = 0;

        foreach (var target in StandardTargets)
        {
            var targetLabel = target == SimulationConfig.InfiniteTargetUserCount ? "INF" : target.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (var users in StandardUserCounts)
            {
                foreach (var churn in StandardChurnCounts)
                {
                    var cellId = passExpiryMs == 0
                        ? $"T{targetLabel}_U{users}_C{churn}"
                        : $"T{targetLabel}_U{users}_C{churn}_P{passExpiryMs}ms";

                    cells.Add(new MatrixCellDefinition(index++, cellId, target, users, churn, passExpiryMs));
                }
            }
        }

        return cells;
    }

    /// <summary>
    /// Derives a collision-free deterministic 64-bit seed from a matrix cell index and repetition index.
    /// </summary>
    public static ulong DeriveRunId(int cellIndex, int repetitionIndex, ulong baseSeed = 0x517CC1B727220A95UL)
    {
        unchecked
        {
            var x = baseSeed ^ ((ulong)(uint)cellIndex * 0x9E3779B97F4A7C15UL) ^ ((ulong)(uint)repetitionIndex * 0xBF58476D1CE4E5B9UL);
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
            return x ^ (x >> 31);
        }
    }
}
