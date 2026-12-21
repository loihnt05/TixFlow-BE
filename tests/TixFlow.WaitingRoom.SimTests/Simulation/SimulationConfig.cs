namespace TixFlow.WaitingRoom.SimTests.Simulation;

/// <summary>
/// Full parameter set for a single 1ms-tick Deterministic Simulation Testing (DST) run
/// modeled after FoundationDB (Wilson, 2014) and Koopmans (2024, Sec. 6.1 &amp; 9.4).
/// </summary>
public sealed record SimulationConfig
{
    public const int InfiniteTargetUserCount = int.MaxValue;

    public required ulong RunId { get; init; }

    public string ScenarioName { get; init; } = "custom";

    public int StartingNodeCount { get; init; } = 8;

    public int TargetUserCount { get; init; } = 100;

    public int TotalUserCount { get; init; } = 500;

    /// <summary>
    /// Number of dynamic node crash/join churn events injected during the active queue window
    /// (Koopmans Table 6.1: 0, 1, or 5).
    /// </summary>
    public int NodesAddedRemoved { get; init; }

    public int MinNetworkLatencyMs { get; init; } = 10;

    public int MaxNetworkLatencyMs { get; init; } = 20;

    public long TicketRefreshIntervalMs { get; init; } = 600;

    public long TicketExpiryMs { get; init; } = 3_600;

    /// <summary>
    /// On-site stay duration before a user's Pass expires (0ms for Koopmans Table 6.1 baseline;
    /// 10,000ms for TixFlow realistic checkout stay variant).
    /// </summary>
    public long PassExpiryMs { get; init; }

    public long FaultDetectionPeriodMs { get; init; } = 500;

    public long FaultDetectionTimeoutMs { get; init; } = 200;

    public long EvictionIntervalMs { get; init; } = 1_000;

    public long CleanupIntervalMs { get; init; } = 1_000;

    /// <summary>
    /// Window over which all <see cref="TotalUserCount"/> simulated users arrive and call Join.
    /// </summary>
    public long UserArrivalWindowMs { get; init; } = 5_000;

    /// <summary>
    /// Hard safety timeout in simulated milliseconds so buggy protocols fail fast instead of hanging.
    /// </summary>
    public long MaxSimulationDurationMs { get; init; } = 300_000;

    /// <summary>
    /// Maximum allowed recovery grace window after a node crash/join before strict invariants must pass again.
    /// </summary>
    public long MaxAllowedRecoveryWindowMs { get; init; } = 15_000;

    /// <summary>
    /// Whether TAG counts unclaimed evicted tickets toward occupied on-site capacity.
    /// </summary>
    public bool IncludeUnclaimedEvictedInActiveCount { get; init; } = true;

    /// <summary>
    /// Fraction of users in [0.0, 1.0) that abandon the waiting room mid-queue (Advanced DST, Koopmans Sec. 9.4).
    /// </summary>
    public double UserDropoutRate { get; init; }

    /// <summary>
    /// When true, inter-node protocol messages and user operations within the same 1ms tick are
    /// dispatched in a seeded interleaved order (Advanced DST, Koopmans Sec. 9.4).
    /// </summary>
    public bool InterlaceMessages { get; init; }

    /// <summary>
    /// Optional Kendall-Tau target threshold (Koopmans Sec. 2.2: normalized tau &lt;= 0.005).
    /// </summary>
    public double TargetKendallTau { get; init; } = 0.005;

    public bool IsInfiniteTarget => TargetUserCount == InfiniteTargetUserCount;

    public void Validate()
    {
        if (StartingNodeCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(StartingNodeCount), StartingNodeCount, "StartingNodeCount must be at least 1.");
        }

        if (TargetUserCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(TargetUserCount), TargetUserCount, "TargetUserCount must be at least 1.");
        }

        if (TotalUserCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(TotalUserCount), TotalUserCount, "TotalUserCount must be at least 1.");
        }

        if (NodesAddedRemoved < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(NodesAddedRemoved), NodesAddedRemoved, "NodesAddedRemoved cannot be negative.");
        }

        if (MinNetworkLatencyMs < 0 || MaxNetworkLatencyMs < MinNetworkLatencyMs)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxNetworkLatencyMs), MaxNetworkLatencyMs, "Network latency bounds must satisfy 0 <= Min <= Max.");
        }

        if (TicketRefreshIntervalMs <= 0 || TicketExpiryMs <= TicketRefreshIntervalMs)
        {
            throw new ArgumentOutOfRangeException(nameof(TicketExpiryMs), TicketExpiryMs, "TicketExpiryMs must exceed TicketRefreshIntervalMs.");
        }

        if (PassExpiryMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(PassExpiryMs), PassExpiryMs, "PassExpiryMs cannot be negative.");
        }

        if (FaultDetectionPeriodMs <= 0 || FaultDetectionTimeoutMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(FaultDetectionPeriodMs), "SWIM period and timeout must be positive.");
        }

        if (EvictionIntervalMs <= 0 || CleanupIntervalMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(EvictionIntervalMs), "Eviction and cleanup intervals must be positive.");
        }

        if (UserArrivalWindowMs <= 0 || MaxSimulationDurationMs <= UserArrivalWindowMs)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxSimulationDurationMs), "MaxSimulationDurationMs must exceed UserArrivalWindowMs.");
        }

        if (MaxAllowedRecoveryWindowMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxAllowedRecoveryWindowMs), "MaxAllowedRecoveryWindowMs must be positive.");
        }

        if (UserDropoutRate is < 0.0 or >= 1.0 || double.IsNaN(UserDropoutRate))
        {
            throw new ArgumentOutOfRangeException(nameof(UserDropoutRate), UserDropoutRate, "UserDropoutRate must be in [0.0, 1.0).");
        }

        if (TargetKendallTau is < 0.0 or > 1.0 || double.IsNaN(TargetKendallTau))
        {
            throw new ArgumentOutOfRangeException(nameof(TargetKendallTau), TargetKendallTau, "TargetKendallTau must be in [0.0, 1.0].");
        }
    }
}
