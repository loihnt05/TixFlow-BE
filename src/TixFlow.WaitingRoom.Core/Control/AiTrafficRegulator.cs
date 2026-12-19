using TixFlow.WaitingRoom.Core.Protocol;

namespace TixFlow.WaitingRoom.Core.Control;

/// <summary>
/// Deterministic AI Traffic Regime Classifier &amp; Bounded Admission Regulator (DVWR-P7C).
/// Classifies traffic into <see cref="TrafficRegime.HighSurge"/>, <see cref="TrafficRegime.Normal"/>,
/// and <see cref="TrafficRegime.Low"/> with hysteresis, proactively tightens TAG
/// <c>desired_user_count</c> &amp; revokes fast-path slots before backend degradation during spikes,
/// opens low-traffic fast-path slots when the queue is drained and healthy, and enforces the hard
/// guardrail <c>effectiveTarget = min(clamp(AI_Target, C_min, C_max), deterministicSafeTarget)</c>
/// with automatic deterministic fallback on model error, staleness, low confidence, or kill switch.
/// </summary>
public sealed class AiTrafficRegulator
{
    private TrafficRegime _currentRegime = TrafficRegime.Normal;
    private int _highSurgeStreak;
    private int _lowHealthyStreak;
    private int _deterministicHealthyStreak;
    private int _aiHealthyRecoveryStreak;
    private int? _deterministicSafeTarget;
    private int? _lastAiTarget;

    public TrafficRegime CurrentRegime => _currentRegime;

    public TrafficControlDecision? LastDecision { get; private set; }

    public static (TrafficHealthStatus Health, string ReasonCode) AssessHealth(TrafficTelemetrySnapshot telemetry)
    {
        ArgumentNullException.ThrowIfNull(telemetry);

        if (telemetry.WorkerAgeSeconds is null or > 30d)
        {
            return (TrafficHealthStatus.Stopped, "HEALTH_WORKER_STALE");
        }

        if (!telemetry.BrokerAvailable)
        {
            return (TrafficHealthStatus.Stopped, "HEALTH_BROKER_UNAVAILABLE");
        }

        if (telemetry.OutboxLagSeconds >= 60d)
        {
            return (TrafficHealthStatus.Stopped, "HEALTH_OUTBOX_BACKLOG");
        }

        if (telemetry.DbProbeMs >= 1500d)
        {
            return (TrafficHealthStatus.Stopped, "HEALTH_DB_SLOW");
        }

        if (telemetry.TrafficRequests >= 5 && telemetry.Error5xxRate >= 0.20d)
        {
            return (TrafficHealthStatus.Stopped, "HEALTH_HOLD_ERRORS");
        }

        if (telemetry.ObservedHoldSamples >= 5 && telemetry.HoldP95Ms >= 4000d)
        {
            return (TrafficHealthStatus.Stopped, "HEALTH_HOLD_LATENCY");
        }

        if (telemetry.OutboxLagSeconds >= 15d)
        {
            return (TrafficHealthStatus.Degraded, "HEALTH_OUTBOX_BACKLOG");
        }

        if (telemetry.DbProbeMs >= 300d)
        {
            return (TrafficHealthStatus.Degraded, "HEALTH_DB_SLOW");
        }

        if (telemetry.TrafficRequests >= 5 && telemetry.Error5xxRate >= 0.05d)
        {
            return (TrafficHealthStatus.Degraded, "HEALTH_HOLD_ERRORS");
        }

        if (telemetry.TrafficRequests >= 5 && telemetry.Throttle429Rate >= 0.10d)
        {
            return (TrafficHealthStatus.Degraded, "HEALTH_THROTTLED");
        }

        if (telemetry.ObservedHoldSamples >= 5 && telemetry.HoldP95Ms >= 2000d)
        {
            return (TrafficHealthStatus.Degraded, "HEALTH_HOLD_LATENCY");
        }

        return (TrafficHealthStatus.Healthy, "HEALTH_OK");
    }

    public TrafficControlDecision Evaluate(
        TrafficTelemetrySnapshot telemetry,
        AiForecastSignal? forecast,
        AiTrafficRegulatorConfig config)
    {
        ArgumentNullException.ThrowIfNull(telemetry);
        ArgumentNullException.ThrowIfNull(config);

        var cMax = Math.Max(1, config.ConfiguredDesiredUsers);
        var cMin = Math.Clamp(config.MinDesiredUsers, 1, cMax);
        var baseRefreshMs = Math.Max(100, config.BaseRefreshIntervalMs);
        var surgeRefreshMs = Math.Max(baseRefreshMs, config.SurgeRefreshIntervalMs);
        var tightenFraction = Math.Clamp(config.MaxAiTightenFraction, 0d, 0.50d);
        var degradedFraction = Math.Clamp(config.DegradedReduceFraction, 0.05d, 0.90d);
        var recoveryStep = Math.Max(1, (int)Math.Ceiling(cMax * Math.Clamp(config.RecoveryStepFraction, 0.01d, 0.50d)));
        var surgeHysteresis = Math.Max(1, config.HighSurgeHysteresisWindows);
        var lowHysteresis = Math.Max(1, config.LowTrafficHysteresisWindows);
        var recoveryHysteresis = Math.Max(1, config.RecoveryHealthyHysteresisWindows);

        var reasons = new List<string>(8);

        // 1. Deterministic real-time health assessment (always holds veto over AI).
        var (health, healthReason) = AssessHealth(telemetry);
        reasons.Add(healthReason);

        var deterministicSafeTarget = UpdateDeterministicSafeTarget(
            health,
            cMin,
            cMax,
            degradedFraction,
            recoveryStep,
            recoveryHysteresis);

        if (health == TrafficHealthStatus.Stopped)
        {
            reasons.Add("HEALTH_VETO_STOPPED");
        }
        else if (health == TrafficHealthStatus.Degraded)
        {
            reasons.Add("HEALTH_VETO_DEGRADED");
        }

        // 2. Validate AI kill switch, mode, model availability, freshness, confidence, quality, and SHA-256 pin.
        var fallbackReason = ValidateAiEligibility(telemetry.TimestampUnixMs, forecast, config);
        if (fallbackReason is not null)
        {
            reasons.Add(fallbackReason);
            _currentRegime = TrafficRegime.Normal;
            _highSurgeStreak = 0;
            _lowHealthyStreak = 0;
            _aiHealthyRecoveryStreak = 0;
            _lastAiTarget = deterministicSafeTarget;

            var fallbackDecision = new TrafficControlDecision(
                DecidedAtUnixMs: telemetry.TimestampUnixMs,
                RequestedMode: config.Mode,
                EffectiveMode: AiControlMode.Disabled,
                Regime: TrafficRegime.Normal,
                Health: health,
                FallbackToDeterministic: config.Mode != AiControlMode.Disabled,
                DeterministicSafeTarget: deterministicSafeTarget,
                AiCandidateTarget: deterministicSafeTarget,
                RecommendedDesiredUsers: deterministicSafeTarget,
                EffectiveDesiredUsers: deterministicSafeTarget,
                RecommendedFastPathSlots: 0,
                EffectiveFastPathSlots: 0,
                RecommendedRefreshIntervalMs: baseRefreshMs,
                EffectiveRefreshIntervalMs: baseRefreshMs,
                RiskLevel: ResolveRiskLevel(TrafficRegime.Normal, health),
                ReasonCodes: reasons,
                ModelVersion: forecast?.ModelVersion,
                ForecastJoinsPerSecond1m: forecast is { IsAvailable: true } ? forecast.PredictedJoinsPerSecond1m : null,
                ForecastHoldRps1m: forecast is { IsAvailable: true } ? forecast.PredictedHoldRps1m : null,
                Confidence: forecast is { IsAvailable: true } ? forecast.Confidence : null,
                DataQuality: forecast is { IsAvailable: true } ? forecast.DataQuality : null);

            LastDecision = fallbackDecision;
            return fallbackDecision;
        }

        var validForecast = forecast!;

        // 3. Classify traffic regime with hysteresis to prevent oscillation.
        var isSurgeSignal =
            validForecast.PredictedJoinsPerSecond1m >= config.HighSurgeJoinsPerSecondThreshold
            || validForecast.PredictedJoinsPerSecond5m >= config.HighSurgeJoinsPerSecondThreshold
            || validForecast.PredictedHoldRps1m >= config.HighSurgeHoldRpsThreshold
            || telemetry.QueueGrowthPerSecond >= config.HighSurgeQueueGrowthThreshold;

        var isLowSignal =
            !isSurgeSignal
            && health == TrafficHealthStatus.Healthy
            && validForecast.PredictedJoinsPerSecond1m <= config.LowTrafficJoinsPerSecondThreshold
            && validForecast.PredictedJoinsPerSecond5m <= config.LowTrafficJoinsPerSecondThreshold
            && validForecast.PredictedJoinsPerSecond15m <= config.LowTrafficJoinsPerSecondThreshold
            && validForecast.PredictedHoldRps1m <= config.LowTrafficHoldRpsThreshold;

        if (isSurgeSignal)
        {
            _highSurgeStreak++;
            _lowHealthyStreak = 0;
            _aiHealthyRecoveryStreak = 0;

            if (_highSurgeStreak >= surgeHysteresis || health != TrafficHealthStatus.Healthy)
            {
                _currentRegime = TrafficRegime.HighSurge;
            }
            else if (_currentRegime == TrafficRegime.Low)
            {
                // Immediately leave Low regime on the first surge warning so fast-path never stays open into a spike.
                _currentRegime = TrafficRegime.Normal;
                reasons.Add("FAST_PATH_PREEMPTIVELY_PAUSED_SURGE_WARNING");
            }
        }
        else if (isLowSignal)
        {
            _highSurgeStreak = 0;
            _lowHealthyStreak++;
            _aiHealthyRecoveryStreak++;

            if (_lowHealthyStreak >= lowHysteresis)
            {
                _currentRegime = TrafficRegime.Low;
            }
            else if (_currentRegime == TrafficRegime.HighSurge)
            {
                _currentRegime = TrafficRegime.Normal;
            }
        }
        else
        {
            _highSurgeStreak = 0;
            _lowHealthyStreak = 0;
            if (health == TrafficHealthStatus.Healthy)
            {
                _aiHealthyRecoveryStreak++;
            }
            else
            {
                _aiHealthyRecoveryStreak = 0;
            }

            _currentRegime = TrafficRegime.Normal;
        }

        // 4. Compute AI candidate controls per regime.
        var currentAiBaseline = Math.Clamp(_lastAiTarget ?? cMax, cMin, cMax);
        int aiCandidateTarget;
        int recommendedFastPathSlots;
        int recommendedRefreshMs;

        switch (_currentRegime)
        {
            case TrafficRegime.HighSurge:
                aiCandidateTarget = Math.Max(cMin, (int)Math.Floor(cMax * (1d - tightenFraction)));
                recommendedFastPathSlots = 0;
                recommendedRefreshMs = surgeRefreshMs;
                reasons.Add("AI_PREDICTED_SURGE");
                reasons.Add("FAST_PATH_REVOKED_SURGE");
                if (surgeRefreshMs > baseRefreshMs)
                {
                    reasons.Add("POLL_BACKOFF_SURGE");
                }

                break;

            case TrafficRegime.Low:
                if (telemetry.QueueDepth > 0)
                {
                    // Drain remaining queue smoothly in +10% increments before enabling fast-path bypass.
                    aiCandidateTarget = currentAiBaseline < cMax
                        ? Math.Min(cMax, currentAiBaseline + recoveryStep)
                        : cMax;
                    recommendedFastPathSlots = 0;
                    reasons.Add("LOW_TRAFFIC_RECOVERY_STEP_UP");
                }
                else
                {
                    aiCandidateTarget = currentAiBaseline < cMax
                        ? Math.Min(cMax, currentAiBaseline + recoveryStep)
                        : cMax;

                    var headroom = Math.Max(0, Math.Min(aiCandidateTarget, deterministicSafeTarget) - telemetry.ActiveOnSiteCount);
                    recommendedFastPathSlots = Math.Min(Math.Max(0, config.MaxFastPathSlots), headroom);
                    if (recommendedFastPathSlots > 0)
                    {
                        reasons.Add("LOW_TRAFFIC_FAST_PATH_ENABLED");
                    }
                    else
                    {
                        reasons.Add("LOW_TRAFFIC_NO_HEADROOM_FOR_FAST_PATH");
                    }
                }

                recommendedRefreshMs = baseRefreshMs;
                break;

            default: // TrafficRegime.Normal
                if (currentAiBaseline < cMax && health == TrafficHealthStatus.Healthy)
                {
                    aiCandidateTarget = _aiHealthyRecoveryStreak >= recoveryHysteresis
                        ? Math.Min(cMax, currentAiBaseline + recoveryStep)
                        : currentAiBaseline;
                    if (aiCandidateTarget > currentAiBaseline)
                    {
                        reasons.Add("NORMAL_HEALTHY_STEP_UP");
                    }
                }
                else
                {
                    aiCandidateTarget = cMax;
                }

                recommendedFastPathSlots = 0;
                recommendedRefreshMs = baseRefreshMs;
                break;
        }

        // 5. Enforce hard safety guardrail: effectiveTarget = min(clamp(AI_Target, C_min, C_max), deterministicSafeTarget).
        var clampedAiTarget = Math.Clamp(aiCandidateTarget, cMin, cMax);
        var boundedTarget = Math.Min(clampedAiTarget, deterministicSafeTarget);
        var boundedFastPath = health == TrafficHealthStatus.Healthy
            && telemetry.QueueDepth == 0
            && _currentRegime == TrafficRegime.Low
            ? Math.Max(0, recommendedFastPathSlots)
            : 0;
        var boundedRefreshMs = _currentRegime == TrafficRegime.HighSurge
            ? Math.Max(baseRefreshMs, recommendedRefreshMs)
            : baseRefreshMs;

        _lastAiTarget = boundedTarget;

        // 6. Apply progressive rollout mode (Shadow -> Advisory -> BoundedAuto).
        int effectiveDesiredUsers;
        int effectiveFastPathSlots;
        int effectiveRefreshMs;

        switch (config.Mode)
        {
            case AiControlMode.BoundedAuto:
                effectiveDesiredUsers = boundedTarget;
                effectiveFastPathSlots = boundedFastPath;
                effectiveRefreshMs = boundedRefreshMs;
                reasons.Add("MODE_BOUNDED_AUTO_APPLIED");
                break;

            case AiControlMode.Advisory:
                effectiveDesiredUsers = deterministicSafeTarget;
                effectiveFastPathSlots = 0;
                effectiveRefreshMs = baseRefreshMs;
                reasons.Add("MODE_ADVISORY_AWAITING_APPROVAL");
                break;

            default: // Shadow
                effectiveDesiredUsers = deterministicSafeTarget;
                effectiveFastPathSlots = 0;
                effectiveRefreshMs = baseRefreshMs;
                reasons.Add("MODE_SHADOW_OBSERVE_ONLY");
                break;
        }

        var decision = new TrafficControlDecision(
            DecidedAtUnixMs: telemetry.TimestampUnixMs,
            RequestedMode: config.Mode,
            EffectiveMode: config.Mode,
            Regime: _currentRegime,
            Health: health,
            FallbackToDeterministic: false,
            DeterministicSafeTarget: deterministicSafeTarget,
            AiCandidateTarget: aiCandidateTarget,
            RecommendedDesiredUsers: boundedTarget,
            EffectiveDesiredUsers: effectiveDesiredUsers,
            RecommendedFastPathSlots: boundedFastPath,
            EffectiveFastPathSlots: effectiveFastPathSlots,
            RecommendedRefreshIntervalMs: boundedRefreshMs,
            EffectiveRefreshIntervalMs: effectiveRefreshMs,
            RiskLevel: ResolveRiskLevel(_currentRegime, health),
            ReasonCodes: reasons,
            ModelVersion: validForecast.ModelVersion,
            ForecastJoinsPerSecond1m: validForecast.PredictedJoinsPerSecond1m,
            ForecastHoldRps1m: validForecast.PredictedHoldRps1m,
            Confidence: validForecast.Confidence,
            DataQuality: validForecast.DataQuality);

        LastDecision = decision;
        return decision;
    }

    public static bool IsValidSha256Hex(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 64)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            var isHex = (c is >= '0' and <= '9')
                || (c is >= 'a' and <= 'f')
                || (c is >= 'A' and <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    private int UpdateDeterministicSafeTarget(
        TrafficHealthStatus health,
        int cMin,
        int cMax,
        double degradedFraction,
        int recoveryStep,
        int recoveryHysteresis)
    {
        var current = _deterministicSafeTarget ?? cMax;
        if (current > cMax)
        {
            current = cMax;
        }

        switch (health)
        {
            case TrafficHealthStatus.Stopped:
                _deterministicHealthyStreak = 0;
                _deterministicSafeTarget = 0;
                return 0;

            case TrafficHealthStatus.Degraded:
                _deterministicHealthyStreak = 0;
                var reduced = current == 0
                    ? cMin
                    : Math.Max(cMin, (int)Math.Floor(current * (1d - degradedFraction)));
                _deterministicSafeTarget = Math.Min(cMax, reduced);
                return _deterministicSafeTarget.Value;

            default: // Healthy
                if (current >= cMax)
                {
                    _deterministicSafeTarget = cMax;
                    return cMax;
                }

                _deterministicHealthyStreak++;
                if (_deterministicHealthyStreak >= recoveryHysteresis)
                {
                    var stepped = current == 0
                        ? cMin
                        : Math.Min(cMax, current + recoveryStep);
                    _deterministicSafeTarget = stepped;
                    return stepped;
                }

                _deterministicSafeTarget = current;
                return current;
        }
    }

    private static string? ValidateAiEligibility(
        long nowUnixMs,
        AiForecastSignal? forecast,
        AiTrafficRegulatorConfig config)
    {
        if (config.KillSwitchActive)
        {
            return "FALLBACK_KILL_SWITCH";
        }

        if (config.Mode == AiControlMode.Disabled)
        {
            return "MODE_DISABLED";
        }

        if (forecast is null || !forecast.IsAvailable)
        {
            return "FALLBACK_MODEL_UNAVAILABLE";
        }

        if (nowUnixMs > forecast.ExpiresAtUnixMs || forecast.GeneratedAtUnixMs > forecast.ExpiresAtUnixMs)
        {
            return "FALLBACK_FORECAST_STALE";
        }

        if (double.IsNaN(forecast.Confidence) || forecast.Confidence < config.MinConfidence)
        {
            return "FALLBACK_LOW_CONFIDENCE";
        }

        if (double.IsNaN(forecast.DataQuality) || forecast.DataQuality < config.MinDataQuality)
        {
            return "FALLBACK_LOW_DATA_QUALITY";
        }

        if (config.Mode == AiControlMode.BoundedAuto
            && config.RequirePinnedModelForBoundedAuto
            && !IsValidSha256Hex(forecast.ModelSha256))
        {
            return "FALLBACK_UNPINNED_MODEL";
        }

        return null;
    }

    private static string ResolveRiskLevel(TrafficRegime regime, TrafficHealthStatus health)
    {
        if (health == TrafficHealthStatus.Stopped)
        {
            return "Critical";
        }

        if (health == TrafficHealthStatus.Degraded || regime == TrafficRegime.HighSurge)
        {
            return "High";
        }

        return regime == TrafficRegime.Low ? "Low" : "Elevated";
    }
}
