using TixFlow.Application.WaitingRoom;

namespace TixFlow.WaitingRoom.SimTests.Simulation;

/// <summary>
/// Full outcome and telemetry snapshot of a single deterministic 1ms-tick DST run.
/// </summary>
public sealed record SimulationResult(
    ulong RunId,
    SimulationConfig Config,
    bool Completed,
    bool TimedOut,
    long DrainTimeMs,
    int TotalUsersJoined,
    int TotalUsersCompleted,
    int TotalUsersDroppedOut,
    int TotalFailoverRequeues,
    int TotalMonotonicPositionViolations,
    int FinalLiveNodeCount,
    int ConflictRebuildCount,
    long TotalClusterMessagesSent,
    long TotalClusterMessagesDelivered,
    long TotalClusterMessagesDropped,
    long TotalTickInvariantChecks,
    long TotalQuiescentInvariantChecks,
    long MaxObservedRecoveryWindowMs,
    int MaxConcurrentActivePasses,
    FairnessReport EvictionFairness,
    FairnessReport LeaveFairness,
    IReadOnlyList<string> InvariantViolations)
{
    public bool PassedAllChecks =>
        Completed
        && !TimedOut
        && InvariantViolations.Count == 0
        && TotalMonotonicPositionViolations == 0
        && EvictionFairness.MeetsTarget;
}
