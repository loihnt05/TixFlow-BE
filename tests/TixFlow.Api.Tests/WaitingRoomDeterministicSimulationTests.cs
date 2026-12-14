using TixFlow.Application.WaitingRoom;

namespace TixFlow.Api.Tests;

/// <summary>
/// Deterministic Simulation Testing (DST) suite modeled after FoundationDB (Wilson, 2014)
/// and Koopmans (2024, Chapter 6.1.3). All randomness, clock ticks, replica churn,
/// Redis outages, and fault injections are seeded by runId so every run is 100% reproducible.
/// </summary>
public sealed class WaitingRoomDeterministicSimulationTests
{
    private sealed record SimulationConfig(
        int RunId,
        int TotalUsers,
        int MaxConcurrentAdmissions,
        int ConfiguredGrantsPerSecond,
        int InventoryCapacity,
        int StartingReplicas,
        int ReplicaChurnCount,
        bool InjectRedisOutage,
        bool InjectAdaptiveFaults,
        bool AllowDropoutsAndReconnects);

    private sealed record SimulationResult(
        int TotalTicksSeconds,
        IReadOnlyList<QueueOrderObservation> AdmittedObservations,
        FairnessReport Fairness,
        int MaxObservedActiveSlots,
        int CapacityViolations,
        int OversoldTickets,
        int FailOpenBypasses,
        int RejectedDuringRedisOutage,
        int ReconciledLeasesAfterRecovery,
        int HysteresisViolations,
        int BoundedAutoViolations,
        int MonotonicPositionViolations,
        int AbandonedCount,
        int ReconnectCount,
        int SoldTickets,
        IReadOnlyList<int> EffectiveRateHistory);

    private sealed class SimUser
    {
        public required string Subject { get; init; }
        public required int PlannedJoinSecond { get; init; }
        public long? Sequence { get; set; }
        public long? DisplayedPosition { get; set; }
        public int? AdmittedSecond { get; set; }
        public int? ActiveUntilSecond { get; set; }
        public bool Abandoned { get; set; }
        public bool Completed { get; set; }
    }
}