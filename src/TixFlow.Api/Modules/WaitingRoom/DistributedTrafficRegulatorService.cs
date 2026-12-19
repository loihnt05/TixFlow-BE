using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using TixFlow.Application.WaitingRoom;
using TixFlow.WaitingRoom.Core.Control;
using TixFlow.WaitingRoom.Core.Protocol;

namespace TixFlow.Api.Modules.WaitingRoom;

/// <summary>
/// Control-plane service bridging TixFlow telemetry, <see cref="ITrafficForecaster"/> (1/5/15m),
/// real-time health signals, and <see cref="AiTrafficRegulator"/> into live DVWR cluster
/// directives (<c>desired_user_count</c>, <c>fastPathSlots</c>, <c>next_refresh_time</c>,
/// and <see cref="TrafficRegime"/>) via <see cref="IDistributedWaitingRoomRouter"/> (DVWR-P7C).
/// </summary>
public sealed class DistributedTrafficRegulatorService
{
    private readonly ConcurrentDictionary<Guid, SessionControlState> _sessions = new();
    private readonly ITrafficForecaster _forecaster;
    private readonly TimeProvider _clock;
    private readonly ILogger<DistributedTrafficRegulatorService> _logger;

    public DistributedTrafficRegulatorService(
        ITrafficForecaster forecaster,
        TimeProvider clock,
        ILogger<DistributedTrafficRegulatorService> logger)
    {
        _forecaster = forecaster;
        _clock = clock;
        _logger = logger;
    }

    public TrafficControlDecision? GetLatestDecision(Guid eventSessionId)
        => _sessions.TryGetValue(eventSessionId, out var state) ? state.LastDecision : null;

    public void PruneInactive(IReadOnlyCollection<Guid> activeSessionIds)
    {
        var active = activeSessionIds as HashSet<Guid> ?? activeSessionIds.ToHashSet();
        foreach (var id in _sessions.Keys)
        {
            if (!active.Contains(id))
            {
                _sessions.TryRemove(id, out _);
            }
        }
    }

    public TrafficControlDecision EvaluateSession(
        Guid eventSessionId,
        int configuredMaxConcurrentAdmissions,
        int configuredMaxGrantsPerSecond,
        bool adaptiveEnabled,
        TrafficTelemetrySnapshot telemetry,
        TrafficCounts? previous30s,
        TrafficCounts? latest30s,
        PredictiveAdmissionOptions options,
        AiForecastSignal? explicitForecastOverride = null)
    {
        var state = _sessions.GetOrAdd(eventSessionId, _ => new SessionControlState());

        lock (state.Gate)
        {
            var queueGrowthPerSecond = telemetry.QueueGrowthPerSecond;
            if (queueGrowthPerSecond == 0d && state.LastSampleUnixMs.HasValue)
            {
                var elapsedSec = (telemetry.TimestampUnixMs - state.LastSampleUnixMs.Value) / 1000.0d;
                if (elapsedSec >= 0.5d)
                {
                    queueGrowthPerSecond = (telemetry.QueueDepth - state.LastQueueDepth) / elapsedSec;
                }
            }

            state.LastQueueDepth = telemetry.QueueDepth;
            state.LastSampleUnixMs = telemetry.TimestampUnixMs;

            var enrichedTelemetry = telemetry with { QueueGrowthPerSecond = queueGrowthPerSecond };
            var resolvedMode = ResolveEffectiveMode(eventSessionId, adaptiveEnabled, options);
            var forecastSignal = explicitForecastOverride ?? BuildForecastSignal(
                enrichedTelemetry.TimestampUnixMs,
                previous30s,
                latest30s,
                options);

            var config = new AiTrafficRegulatorConfig
            {
                Mode = resolvedMode,
                KillSwitchActive = options.KillSwitchActive,
                ConfiguredDesiredUsers = Math.Max(1, configuredMaxConcurrentAdmissions),
                MinDesiredUsers = Math.Max(1, (int)Math.Floor(Math.Max(1, configuredMaxConcurrentAdmissions) * 0.20d)),
                MaxAiTightenFraction = 0.20d,
                DegradedReduceFraction = 0.30d,
                RecoveryStepFraction = 0.10d,
                BaseRefreshIntervalMs = Math.Clamp(options.BaseRefreshIntervalMs, 500, 10_000),
                SurgeRefreshIntervalMs = Math.Clamp(options.SurgeRefreshIntervalMs, Math.Max(500, options.BaseRefreshIntervalMs), 10_000),
                MaxFastPathSlots = Math.Max(0, options.MaxFastPathSlots),
                HighSurgeJoinsPerSecondThreshold = Math.Max(1d, options.AlertJoinsPerSecond),
                HighSurgeHoldRpsThreshold = Math.Max(1d, configuredMaxGrantsPerSecond * 0.80d),
                HighSurgeQueueGrowthThreshold = Math.Max(2d, configuredMaxGrantsPerSecond * 0.50d),
                LowTrafficJoinsPerSecondThreshold = Math.Max(0.1d, options.LowTrafficJoinsPerSecond),
                LowTrafficHoldRpsThreshold = Math.Max(0.5d, configuredMaxGrantsPerSecond * 0.20d),
                MinConfidence = Math.Clamp(options.MinForecastConfidence, 0d, 1d),
                MinDataQuality = Math.Clamp(options.MinDataQuality, 0d, 1d),
                RequirePinnedModelForBoundedAuto = true,
            };

            var decision = state.Regulator.Evaluate(enrichedTelemetry, forecastSignal, config);
            state.LastDecision = decision;

            if (decision.FallbackToDeterministic)
            {
                WaitingRoomMetrics.DvwrAiFallbacks.Inc();
            }

            return decision;
        }
    }

    internal async Task<TrafficControlDecision> EvaluateAndSyncAsync(
        WaitingRoomPolicySnapshot policy,
        IDistributedWaitingRoomRouter router,
        IServiceProvider services,
        WorkerHealth? worker,
        double dbProbeMs,
        PredictiveAdmissionOptions options,
        CancellationToken ct)
    {
        var nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var clusterSnapshot = await router.GetClusterSessionSnapshotAsync(policy.EventSessionId, ct);

        AdmissionTrafficWindow trafficWindow = new(0, 0, 0, 0, 0);
        TrafficCounts? previous30s = null;
        TrafficCounts? latest30s = null;

        // Best-effort telemetry from Redis stores; DVWR remains No-SPOF even if Redis is unavailable.
        try
        {
            var budgets = services.GetService<IAdmissionBudgetStore>();
            if (budgets is not null)
            {
                trafficWindow = await budgets.ReadWindowAsync(policy.EventSessionId, ct);
            }

            if (options.ShadowEnabled || options.ControlMode != AiControlMode.Disabled)
            {
                var predictiveStore = services.GetService<PredictiveTrafficStore>();
                if (predictiveStore is not null)
                {
                    var (prev, latest) = await predictiveStore.ReadAsync(policy.EventSessionId, ct);
                    previous30s = prev;
                    latest30s = latest;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            WaitingRoomMetrics.ForecastFailures.Inc();
            _logger.LogDebug(
                "DVWR AI regulator telemetry store unavailable for session {SessionId} ({Error}); falling back safely.",
                policy.EventSessionId,
                ex.GetType().Name);
        }

        var observedJoinsPerSec = latest30s is not null ? latest30s.Joins / 30d : 0d;
        var observedStatusRps = latest30s is not null ? latest30s.StatusReads / 30d : 0d;
        var observedHoldRps = latest30s is not null ? latest30s.Holds / 30d : 0d;

        var telemetry = new TrafficTelemetrySnapshot(
            TimestampUnixMs: nowMs,
            ObservedJoinsPerSecond: observedJoinsPerSec,
            ObservedStatusRps: observedStatusRps,
            ObservedHoldRps: observedHoldRps,
            ObservedJoinSamples: (previous30s?.Joins ?? 0) + (latest30s?.Joins ?? 0),
            ObservedHoldSamples: trafficWindow.HoldLatencySamples,
            TrafficRequests: trafficWindow.Requests,
            QueueDepth: clusterSnapshot?.QueueDepth ?? 0,
            QueueGrowthPerSecond: 0d,
            ActiveOnSiteCount: clusterSnapshot?.ActiveOnSiteCount ?? 0,
            HoldP95Ms: trafficWindow.HoldP95UpperBoundMs,
            Error5xxRate: trafficWindow.Rate5xx,
            Throttle429Rate: trafficWindow.Rate429,
            DbProbeMs: dbProbeMs,
            OutboxLagSeconds: worker?.OldestPendingSeconds ?? 0d,
            WorkerAgeSeconds: worker is not null ? worker.AgeSeconds : 0d,
            BrokerAvailable: worker?.BrokerAvailable ?? true);

        var decision = EvaluateSession(
            policy.EventSessionId,
            policy.MaxConcurrentAdmissions,
            policy.MaxGrantsPerSecond,
            policy.AdaptiveEnabled,
            telemetry,
            previous30s,
            latest30s,
            options);

        await router.SyncPolicyAsync(
            policy.EventSessionId,
            decision.EffectiveDesiredUsers,
            ct,
            fastPathSlotBudget: decision.EffectiveFastPathSlots,
            refreshIntervalMs: decision.EffectiveRefreshIntervalMs,
            trafficRegime: decision.Regime);

        if (decision.Regime == TrafficRegime.HighSurge || decision.FallbackToDeterministic)
        {
            _logger.LogInformation(
                "DvwrAiControl SessionId {SessionId} Mode {EffectiveMode} Regime {Regime} Health {Health} EffectiveDesired {EffectiveDesired} RecommendedDesired {RecommendedDesired} FastPath {FastPath} RefreshMs {RefreshMs} Fallback {Fallback} Reasons {Reasons}",
                policy.EventSessionId,
                decision.EffectiveMode,
                decision.Regime,
                decision.Health,
                decision.EffectiveDesiredUsers,
                decision.RecommendedDesiredUsers,
                decision.EffectiveFastPathSlots,
                decision.EffectiveRefreshIntervalMs,
                decision.FallbackToDeterministic,
                string.Join(",", decision.ReasonCodes));
        }

        return decision;
    }

    private AiForecastSignal BuildForecastSignal(
        long nowMs,
        TrafficCounts? previous30s,
        TrafficCounts? latest30s,
        PredictiveAdmissionOptions options)
    {
        if (previous30s is null || latest30s is null)
        {
            return AiForecastSignal.Unavailable(nowMs, "TELEMETRY_UNAVAILABLE");
        }

        try
        {
            var forecasts = _forecaster.Predict(previous30s, latest30s);
            if (forecasts.Count == 0)
            {
                return AiForecastSignal.Unavailable(nowMs, "EMPTY_FORECAST");
            }

            var f1 = forecasts[0];
            var f5 = forecasts.Count > 1 ? forecasts[1] : f1;
            var f15 = forecasts.Count > 2 ? forecasts[2] : f5;

            var spread = Math.Max(0.5d, Math.Abs(f5.JoinsPerSecond - f1.JoinsPerSecond) * 0.5d + f1.JoinsPerSecond * 0.15d);
            var isTrainedModel = f1.ModelVersion.StartsWith("linear-v1-", StringComparison.Ordinal);
            var confidence = isTrainedModel ? 0.85d : 0.75d;
            var ttlMs = Math.Max(15, options.ForecastTtlSeconds) * 1000L;

            return new AiForecastSignal(
                IsAvailable: true,
                PredictedJoinsPerSecond1m: f1.JoinsPerSecond,
                PredictedJoinsPerSecond5m: f5.JoinsPerSecond,
                PredictedJoinsPerSecond15m: f15.JoinsPerSecond,
                PredictedStatusRps1m: f1.StatusReadsPerSecond,
                PredictedHoldRps1m: f1.HoldsPerSecond,
                LowerBoundJoinsPerSecond: Math.Max(0d, f1.JoinsPerSecond - spread),
                UpperBoundJoinsPerSecond: f1.JoinsPerSecond + spread,
                Confidence: confidence,
                DataQuality: 1.0d,
                ModelVersion: f1.ModelVersion,
                ModelSha256: options.ModelSha256,
                GeneratedAtUnixMs: nowMs,
                ExpiresAtUnixMs: nowMs + ttlMs);
        }
        catch (Exception ex)
        {
            WaitingRoomMetrics.ForecastFailures.Inc();
            _logger.LogWarning("DVWR AI forecaster threw {ExceptionType}; falling back deterministically.", ex.GetType().Name);
            return AiForecastSignal.Unavailable(nowMs, $"FORECASTER_{ex.GetType().Name}");
        }
    }

    private static AiControlMode ResolveEffectiveMode(
        Guid eventSessionId,
        bool adaptiveEnabled,
        PredictiveAdmissionOptions options)
    {
        if (options.KillSwitchActive)
        {
            return options.ControlMode == AiControlMode.Disabled ? AiControlMode.Shadow : options.ControlMode;
        }

        var wantsBoundedAuto = options.BoundedAutoEnabled || options.ControlMode == AiControlMode.BoundedAuto;
        if (wantsBoundedAuto)
        {
            if (adaptiveEnabled && options.CanarySessionIds.Contains(eventSessionId))
            {
                return AiControlMode.BoundedAuto;
            }

            return options.ShadowEnabled ? AiControlMode.Advisory : AiControlMode.Disabled;
        }

        if (options.ControlMode == AiControlMode.Advisory)
        {
            return AiControlMode.Advisory;
        }

        return options.ShadowEnabled || options.ControlMode == AiControlMode.Shadow
            ? AiControlMode.Shadow
            : AiControlMode.Disabled;
    }

    private sealed class SessionControlState
    {
        public object Gate { get; } = new();
        public AiTrafficRegulator Regulator { get; } = new();
        public int LastQueueDepth { get; set; }
        public long? LastSampleUnixMs { get; set; }
        public TrafficControlDecision? LastDecision { get; set; }
    }
}
