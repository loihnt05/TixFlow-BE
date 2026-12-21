using TixFlow.WaitingRoom.Core.Protocol;

namespace TixFlow.WaitingRoom.Core.Control;

/// <summary>
/// Progressive rollout tiers for AI-controlled waiting room traffic regulation
/// (ai-predictive-admission-spec.md &amp; DVWR-P7C).
/// </summary>
public enum AiControlMode
{
    Disabled = 0,
    Shadow = 1,
    Advisory = 2,
    BoundedAuto = 3,
}

/// <summary>
/// Deterministic real-time backend health assessment that always holds veto authority over AI.
/// </summary>
public enum TrafficHealthStatus
{
    Healthy = 0,
    Degraded = 1,
    Stopped = 2,
}

/// <summary>
/// Windowed real-time telemetry fed into <see cref="AiTrafficRegulator"/> outside the request path.
/// </summary>
public sealed record TrafficTelemetrySnapshot(
    long TimestampUnixMs,
    double ObservedJoinsPerSecond,
    double ObservedStatusRps,
    double ObservedHoldRps,
    int ObservedJoinSamples,
    int ObservedHoldSamples,
    int TrafficRequests,
    int QueueDepth,
    double QueueGrowthPerSecond,
    int ActiveOnSiteCount,
    double HoldP95Ms,
    double Error5xxRate,
    double Throttle429Rate,
    double DbProbeMs,
    double OutboxLagSeconds,
    double? WorkerAgeSeconds,
    bool BrokerAvailable);

/// <summary>
/// Multi-horizon AI traffic forecast (1 / 5 / 15 min) with uncertainty bounds, confidence,
/// data quality, freshness expiry, and model provenance (SHA-256).
/// </summary>
public sealed record AiForecastSignal(
    bool IsAvailable,
    double PredictedJoinsPerSecond1m,
    double PredictedJoinsPerSecond5m,
    double PredictedJoinsPerSecond15m,
    double PredictedStatusRps1m,
    double PredictedHoldRps1m,
    double LowerBoundJoinsPerSecond,
    double UpperBoundJoinsPerSecond,
    double Confidence,
    double DataQuality,
    string ModelVersion,
    string? ModelSha256,
    long GeneratedAtUnixMs,
    long ExpiresAtUnixMs,
    string? UnavailableReason = null)
{
    public static AiForecastSignal Unavailable(
        long nowUnixMs,
        string reason,
        string modelVersion = "unavailable")
        => new(
            IsAvailable: false,
            PredictedJoinsPerSecond1m: 0d,
            PredictedJoinsPerSecond5m: 0d,
            PredictedJoinsPerSecond15m: 0d,
            PredictedStatusRps1m: 0d,
            PredictedHoldRps1m: 0d,
            LowerBoundJoinsPerSecond: 0d,
            UpperBoundJoinsPerSecond: 0d,
            Confidence: 0d,
            DataQuality: 0d,
            ModelVersion: modelVersion,
            ModelSha256: null,
            GeneratedAtUnixMs: nowUnixMs,
            ExpiresAtUnixMs: nowUnixMs,
            UnavailableReason: reason);
}

/// <summary>
/// Safety bounds, hysteresis windows, and regime thresholds for <see cref="AiTrafficRegulator"/>.
/// </summary>
public sealed record AiTrafficRegulatorConfig
{
    public AiControlMode Mode { get; init; } = AiControlMode.Shadow;

    public bool KillSwitchActive { get; init; }

    public int ConfiguredDesiredUsers { get; init; } = 500;

    public int MinDesiredUsers { get; init; } = 50;

    public double MaxAiTightenFraction { get; init; } = 0.20d;

    public double DegradedReduceFraction { get; init; } = 0.30d;

    public double RecoveryStepFraction { get; init; } = 0.10d;

    public int BaseRefreshIntervalMs { get; init; } = 3_000;

    public int SurgeRefreshIntervalMs { get; init; } = 4_500;

    public int MaxFastPathSlots { get; init; } = 25;

    public double HighSurgeJoinsPerSecondThreshold { get; init; } = 50d;

    public double HighSurgeHoldRpsThreshold { get; init; } = 40d;

    public double HighSurgeQueueGrowthThreshold { get; init; } = 10d;

    public double LowTrafficJoinsPerSecondThreshold { get; init; } = 5d;

    public double LowTrafficHoldRpsThreshold { get; init; } = 5d;

    public double MinConfidence { get; init; } = 0.60d;

    public double MinDataQuality { get; init; } = 0.60d;

    public int HighSurgeHysteresisWindows { get; init; } = 2;

    public int LowTrafficHysteresisWindows { get; init; } = 3;

    public int RecoveryHealthyHysteresisWindows { get; init; } = 3;

    public bool RequirePinnedModelForBoundedAuto { get; init; } = true;
}

/// <summary>
/// Explainable output of one evaluation cycle of <see cref="AiTrafficRegulator"/>,
/// recording both AI recommendations (for Shadow/Advisory) and safety-bounded effective controls.
/// </summary>
public sealed record TrafficControlDecision(
    long DecidedAtUnixMs,
    AiControlMode RequestedMode,
    AiControlMode EffectiveMode,
    TrafficRegime Regime,
    TrafficHealthStatus Health,
    bool FallbackToDeterministic,
    int DeterministicSafeTarget,
    int AiCandidateTarget,
    int RecommendedDesiredUsers,
    int EffectiveDesiredUsers,
    int RecommendedFastPathSlots,
    int EffectiveFastPathSlots,
    int RecommendedRefreshIntervalMs,
    int EffectiveRefreshIntervalMs,
    string RiskLevel,
    IReadOnlyList<string> ReasonCodes,
    string? ModelVersion,
    double? ForecastJoinsPerSecond1m,
    double? ForecastHoldRps1m,
    double? Confidence,
    double? DataQuality);
