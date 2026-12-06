using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Diagnostics;
using StackExchange.Redis;
using Prometheus;
using TixFlow.Application.WaitingRoom;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Events;
using TixFlow.Domain.WaitingRoom;
using TixFlow.Infrastructure.Persistence;

namespace TixFlow.Api.Modules.WaitingRoom;

// Every API replica may run this loop. Redis enforces the shared per-second budget.
public sealed class WaitingRoomController(IServiceScopeFactory scopes, ILogger<WaitingRoomController> logger,
    IOptions<PredictiveAdmissionOptions> predictiveOptions, ITrafficForecaster forecaster)
    : BackgroundService
{
    private static readonly Gauge QueueDepth = Metrics.CreateGauge("tixflow_waiting_room_queue_depth",
        "Total queued entries across configured waiting rooms on this API replica.");
    private static readonly Gauge ActivePolicies = Metrics.CreateGauge("tixflow_waiting_room_active_policies",
        "Number of active, on-sale waiting room policies on this API replica.");
    private static readonly Gauge ActiveSlots = Metrics.CreateGauge("tixflow_waiting_room_active_slots",
        "Number of admitted, bound, or active booking slots in Redis on this API replica.");
    private static readonly Gauge EffectiveBudget = Metrics.CreateGauge("tixflow_waiting_room_effective_grants_per_second",
        "Sum of current effective grant budgets across active waiting rooms on this API replica.");
    private static readonly Gauge StoppedPolicies = Metrics.CreateGauge("tixflow_waiting_room_adaptive_stopped_policies",
        "Number of adaptive waiting rooms with a zero or stale admission budget on this API replica.");
    private static readonly Gauge LastSuccess = Metrics.CreateGauge("tixflow_waiting_room_controller_last_success_seconds",
        "Unix time of the last successful waiting room controller loop.");
    private static readonly Counter Failures = Metrics.CreateCounter("tixflow_waiting_room_controller_failures_total",
        "Waiting room controller loop failures.");
    private static readonly Gauge ForecastJoins = Metrics.CreateGauge("tixflow_waiting_room_forecast_joins_per_second",
        "Shadow baseline forecast of joins per second across active policies at the one-minute horizon.");
    private static readonly Gauge ForecastAlerts = Metrics.CreateGauge("tixflow_waiting_room_forecast_alert_policies",
        "Number of active policies above the configured shadow join threshold.");
    private static readonly Gauge ForecastRecommendedBudget = Metrics.CreateGauge(
        "tixflow_waiting_room_forecast_recommended_grants_per_second",
        "Shadow advisory sum of recommended grant rates; not applied to admission.");
    private static readonly Counter ForecastFailures = Metrics.CreateCounter("tixflow_waiting_room_forecast_failures_total",
        "Shadow forecast failures, including unavailable telemetry.");
    private static readonly Gauge ForecastJoinError = Metrics.CreateGauge(
        "tixflow_waiting_room_forecast_join_absolute_error_per_second",
        "Largest evaluated one-minute join-rate absolute error across active sales on this replica.");
    private static readonly Counter ForecastEvaluations = Metrics.CreateCounter(
        "tixflow_waiting_room_forecast_evaluations_total",
        "One-minute shadow forecasts compared with observed join traffic.");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int sample = 0;
        var alertStreak = new Dictionary<Guid, int>();
        var alerted = new HashSet<Guid>();
        var lastForecastLog = new Dictionary<Guid, DateTimeOffset>();
        var pendingForecasts = new Dictionary<Guid, Queue<(DateTimeOffset At, TrafficForecast Forecast)>>();
        DateTimeOffset nextDecisionCleanup = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TixFlowDbContext>();
                if (DateTimeOffset.UtcNow >= nextDecisionCleanup)
                {
                    // Decisions are operational telemetry, not a booking ledger.
                    // Every replica may attempt this; the predicate makes retries safe.
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        DELETE FROM waiting_room_admission_decisions
                        WHERE decided_at_utc < {DateTimeOffset.UtcNow.AddDays(-7)}
                        """, stoppingToken);
                    nextDecisionCleanup = DateTimeOffset.UtcNow.AddHours(1);
                }
                var policies = await db.WaitingRoomPolicies.AsNoTracking()
                    .Where(policy => policy.State != WaitingRoomPolicyState.Disabled)
                    .Select(policy => new { policy.EventSessionId, policy.MaxGrantsPerSecond,
                        policy.MaxConcurrentAdmissions, policy.AdaptiveEnabled, policy.State,
                        SaleOpen = db.EventSessions.Any(session => session.Id == policy.EventSessionId
                            && session.Status == SessionStatus.OnSale && session.Event.Status == EventStatus.Published) })
                    .ToListAsync(stoppingToken);
                var active = policies.Where(policy => policy.State == WaitingRoomPolicyState.Active
                    && policy.SaleOpen).ToArray();
                if (sample == 0 && predictiveOptions.Value.ShadowEnabled)
                {
                    var activeIds = active.Select(policy => policy.EventSessionId).ToHashSet();
                    foreach (Guid sessionId in alertStreak.Keys.Where(id => !activeIds.Contains(id)).ToArray())
                    {
                        alertStreak.Remove(sessionId);
                        alerted.Remove(sessionId);
                        lastForecastLog.Remove(sessionId);
                        pendingForecasts.Remove(sessionId);
                    }
                }
                ActivePolicies.Set(active.Length);
                if (predictiveOptions.Value.ShadowEnabled && active.Length == 0)
                {
                    ForecastJoins.Set(0);
                    ForecastAlerts.Set(0);
                    ForecastRecommendedBudget.Set(0);
                    ForecastJoinError.Set(0);
                }
                if (policies.Count > 0)
                {
                    var store = scope.ServiceProvider.GetRequiredService<IWaitingRoomStore>();
                    var budgets = scope.ServiceProvider.GetRequiredService<IAdmissionBudgetStore>();
                    foreach (var policy in policies)
                    {
                        // PostgreSQL is the durable record of a Hold. Rebuild missing Redis
                        // leases before this replica can issue another admission.
                        var holds = await db.Holds.AsNoTracking()
                            .Where(hold => hold.EventSessionId == policy.EventSessionId
                                && hold.AdmissionQueueId != null && hold.Status == HoldStatus.Active
                                && hold.ExpiresAtUtc > DateTimeOffset.UtcNow)
                            .Select(hold => new { hold.Id, hold.AdmissionQueueId, hold.ExpiresAtUtc })
                            .ToListAsync(stoppingToken);
                        foreach (var hold in holds)
                            await store.RestoreAsync(hold.AdmissionQueueId!.Value, policy.EventSessionId,
                                hold.Id, hold.ExpiresAtUtc, stoppingToken);

                        if (sample == 0)
                        {
                            IReadOnlyList<WaitingRoomLease> leases = await store.ListLeasesAsync(
                                policy.EventSessionId, stoppingToken);
                            foreach (WaitingRoomLease lease in leases.Where(lease => lease.Status == "Active"
                                         && lease.HoldId.HasValue))
                            {
                                bool stillActive = await db.Holds.AsNoTracking().AnyAsync(hold =>
                                    hold.Id == lease.HoldId && hold.AdmissionQueueId == lease.QueueId
                                    && hold.Status == HoldStatus.Active && hold.ExpiresAtUtc > DateTimeOffset.UtcNow,
                                    stoppingToken);
                                if (!stillActive)
                                    await store.ReleaseAsync(lease.QueueId, policy.EventSessionId,
                                        lease.HoldId!.Value, stoppingToken);
                            }
                        }
                    }
                    WorkerHealth? worker = null;
                    double dbProbeMs = 0;
                    if (sample == 0 && active.Any(policy => policy.AdaptiveEnabled))
                    {
                        var timer = Stopwatch.StartNew();
                        worker = await AdmissionWorkerProbe.ReadAsync(db, stoppingToken);
                        dbProbeMs = timer.Elapsed.TotalMilliseconds;
                    }
                    double shadowJoins = 0;
                    int shadowAlerts = 0;
                    int shadowRecommendedBudget = 0;
                    double shadowMaxJoinError = 0;
                    foreach (var policy in active)
                    {
                        int appliedRate = policy.MaxGrantsPerSecond;
                        if (sample == 0 && policy.AdaptiveEnabled)
                        {
                            AdmissionTrafficWindow traffic = await budgets.ReadWindowAsync(
                                policy.EventSessionId, stoppingToken);
                            var signals = new AdmissionSignals(traffic, dbProbeMs,
                                worker!.AgeSeconds, worker.BrokerAvailable, worker.OldestPendingSeconds);
                            AdmissionAssessment assessment = AdmissionBudgetRules.Assess(signals);
                            int? predictiveCap = null;
                            if (predictiveOptions.Value.BoundedAutoEnabled
                                && predictiveOptions.Value.CanarySessionIds.Contains(policy.EventSessionId))
                            {
                                try
                                {
                                    var predictiveStore = scope.ServiceProvider.GetRequiredService<PredictiveTrafficStore>();
                                    var windows = await predictiveStore.ReadAsync(policy.EventSessionId, stoppingToken);
                                    TrafficForecast forecast = forecaster.Predict(windows.Previous, windows.Latest)[0];
                                    predictiveCap = BoundedForecastAdmission.SelectCap(policy.MaxGrantsPerSecond,
                                        forecast, windows.Previous.Holds + windows.Latest.Holds,
                                        predictiveOptions.Value.MinimumObservedHolds, assessment.Health);
                                    signals = signals with { PredictiveCap = predictiveCap,
                                        ForecastModelVersion = forecast.ModelVersion,
                                        ForecastHoldsPerSecond = forecast.HoldsPerSecond };
                                }
                                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                                catch (Exception exception)
                                {
                                    ForecastFailures.Inc();
                                    logger.LogWarning("Predictive cap unavailable after {FailureType}; using adaptive budget",
                                        exception.GetType().Name);
                                }
                            }
                            AdmissionBudgetDecision decision = await budgets.DecideAsync(policy.EventSessionId,
                                policy.MaxGrantsPerSecond, assessment, signals, stoppingToken, predictiveCap);
                            appliedRate = decision.EffectiveRate;
                            if (decision.Changed)
                                await db.Database.ExecuteSqlInterpolatedAsync($"""
                                    INSERT INTO waiting_room_admission_decisions
                                        (event_session_id, decided_at_utc, configured_rate, effective_rate,
                                         classification, reason, signals_json)
                                    VALUES ({policy.EventSessionId},
                                        {DateTimeOffset.FromUnixTimeMilliseconds(decision.UpdatedAtUnixMs)},
                                        {decision.ConfiguredRate}, {decision.EffectiveRate},
                                        {decision.Health.ToString()}, {decision.Reason},
                                        CAST({decision.SignalsJson} AS jsonb))
                                    """, stoppingToken);
                        }
                        for (int index = 0; index < 200; index++)
                            if (await store.GrantNextAsync(policy.EventSessionId, policy.MaxGrantsPerSecond,
                                    stoppingToken, policy.MaxConcurrentAdmissions, policy.AdaptiveEnabled) is null)
                                break;
                        if (sample == 0 && predictiveOptions.Value.ShadowEnabled)
                        {
                            try
                            {
                                var predictiveStore = scope.ServiceProvider.GetRequiredService<PredictiveTrafficStore>();
                                var windows = await predictiveStore.ReadAsync(policy.EventSessionId, stoppingToken);
                                TrafficForecast oneMinute = forecaster.Predict(windows.Previous, windows.Latest)[0];
                                shadowJoins += oneMinute.JoinsPerSecond;
                                ForecastRecommendation recommendation = ForecastRecommendationRules.Recommend(
                                    policy.MaxGrantsPerSecond, oneMinute);
                                shadowRecommendedBudget += recommendation.TargetGrantsPerSecond;
                                DateTimeOffset forecastAt = DateTimeOffset.UtcNow;
                                if (!pendingForecasts.TryGetValue(policy.EventSessionId, out var pending))
                                    pendingForecasts[policy.EventSessionId] = pending = new();
                                while (pending.Count > 0 && forecastAt - pending.Peek().At >= TimeSpan.FromSeconds(60))
                                {
                                    var previousForecast = pending.Dequeue();
                                    ForecastError? error = ForecastErrorRules.CompareOneMinute(previousForecast.At,
                                        forecastAt, previousForecast.Forecast, windows.Previous, windows.Latest);
                                    if (error is null) continue;
                                    ForecastEvaluations.Inc();
                                    shadowMaxJoinError = Math.Max(shadowMaxJoinError, error.AbsoluteErrorPerSecond);
                                    logger.LogInformation("ShadowForecastError SessionId {SessionId} ModelVersion {ModelVersion} ActualJoinsPerSecond {ActualJoinsPerSecond} AbsoluteErrorPerSecond {AbsoluteErrorPerSecond}",
                                        policy.EventSessionId, previousForecast.Forecast.ModelVersion,
                                        error.ActualJoinsPerSecond, error.AbsoluteErrorPerSecond);
                                }
                                if (!lastForecastLog.TryGetValue(policy.EventSessionId, out DateTimeOffset lastLog)
                                    || forecastAt - lastLog >= TimeSpan.FromSeconds(30))
                                {
                                    pending.Enqueue((forecastAt, oneMinute));
                                    logger.LogInformation("ShadowForecast SessionId {SessionId} WindowEndUtc {WindowEndUtc} PreviousJoins {PreviousJoins} LatestJoins {LatestJoins} PreviousStatus {PreviousStatus} LatestStatus {LatestStatus} PreviousHolds {PreviousHolds} LatestHolds {LatestHolds} ForecastJoinsPerSecond {ForecastJoinsPerSecond} ForecastStatusPerSecond {ForecastStatusPerSecond} ForecastHoldsPerSecond {ForecastHoldsPerSecond} ModelVersion {ModelVersion} ConfiguredGrantsPerSecond {ConfiguredGrantsPerSecond} AppliedGrantsPerSecond {AppliedGrantsPerSecond} RecommendedGrantsPerSecond {RecommendedGrantsPerSecond} RecommendationReason {RecommendationReason}",
                                        policy.EventSessionId, forecastAt, windows.Previous.Joins, windows.Latest.Joins,
                                        windows.Previous.StatusReads, windows.Latest.StatusReads,
                                        windows.Previous.Holds, windows.Latest.Holds, oneMinute.JoinsPerSecond,
                                        oneMinute.StatusReadsPerSecond, oneMinute.HoldsPerSecond, oneMinute.ModelVersion,
                                        policy.MaxGrantsPerSecond, appliedRate,
                                        recommendation.TargetGrantsPerSecond, recommendation.Reason);
                                    lastForecastLog[policy.EventSessionId] = forecastAt;
                                }
                                bool risk = ForecastAlertRules.IsHighTraffic(windows.Previous,
                                    windows.Latest, oneMinute, predictiveOptions.Value.MinimumObservedJoins,
                                    predictiveOptions.Value.AlertJoinsPerSecond);
                                alertStreak[policy.EventSessionId] = risk
                                    ? alertStreak.GetValueOrDefault(policy.EventSessionId) + 1 : 0;
                                if (risk) shadowAlerts++;
                                if (alertStreak[policy.EventSessionId] >= 2 && alerted.Add(policy.EventSessionId))
                                    logger.LogWarning("Shadow forecast high join traffic for session {SessionId}: {JoinsPerSecond} joins/s",
                                        policy.EventSessionId, oneMinute.JoinsPerSecond);
                                if (!risk && alerted.Remove(policy.EventSessionId))
                                    logger.LogInformation("Shadow forecast recovered for session {SessionId}", policy.EventSessionId);
                            }
                            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                            catch (Exception exception)
                            {
                                ForecastFailures.Inc();
                                logger.LogWarning("Shadow forecast unavailable after {FailureType}", exception.GetType().Name);
                            }
                        }
                    }
                    if (sample == 0 && predictiveOptions.Value.ShadowEnabled)
                    {
                        ForecastJoins.Set(shadowJoins);
                        ForecastAlerts.Set(shadowAlerts);
                        ForecastRecommendedBudget.Set(shadowRecommendedBudget);
                        ForecastJoinError.Set(shadowMaxJoinError);
                    }
                }
                if (++sample >= 20)
                {
                    sample = 0;
                    var redis = scope.ServiceProvider.GetRequiredService<IConnectionMultiplexer>();
                    long depth = 0;
                    long slots = 0;
                    long effective = 0;
                    int stopped = 0;
                    var budgets = scope.ServiceProvider.GetRequiredService<IAdmissionBudgetStore>();
                    foreach (var policy in policies)
                    {
                        depth += await redis.GetDatabase().SortedSetLengthAsync($"wr:queue:{policy.EventSessionId:D}");
                        slots += await redis.GetDatabase().SortedSetLengthAsync($"wr:active:{policy.EventSessionId:D}");
                        if (policy.State != WaitingRoomPolicyState.Active || !policy.SaleOpen) continue;
                        if (!policy.AdaptiveEnabled) { effective += policy.MaxGrantsPerSecond; continue; }
                        AdmissionBudgetDecision? current = await budgets.CurrentAsync(policy.EventSessionId, stoppingToken);
                        if (current is null || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - current.UpdatedAtUnixMs > 15000)
                            stopped++;
                        else
                        {
                            effective += current.EffectiveRate;
                            if (current.EffectiveRate == 0) stopped++;
                        }
                    }
                    QueueDepth.Set(depth);
                    ActiveSlots.Set(slots);
                    EffectiveBudget.Set(effective);
                    StoppedPolicies.Set(stopped);
                }
                LastSuccess.Set(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                Failures.Inc();
                logger.LogWarning("Waiting room controller paused after {FailureType}", exception.GetType().Name);
            }
            try { await Task.Delay(TimeSpan.FromMilliseconds(250), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
