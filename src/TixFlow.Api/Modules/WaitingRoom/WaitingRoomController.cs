using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using TixFlow.Application.WaitingRoom;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Events;
using TixFlow.Domain.WaitingRoom;
using TixFlow.Infrastructure.Persistence;

namespace TixFlow.Api.Modules.WaitingRoom;

// Every API replica may run this loop. Redis enforces the shared per-second budget.
public sealed class WaitingRoomController(
    IServiceScopeFactory scopes,
    ILogger<WaitingRoomController> logger,
    IOptions<PredictiveAdmissionOptions> predictiveOptions,
    ITrafficForecaster forecaster)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int sample = 0;
        var shadowEvaluator = new ShadowForecastEvaluator(forecaster, logger);
        DateTimeOffset nextDecisionCleanup = DateTimeOffset.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TixFlowDbContext>();
                if (DateTimeOffset.UtcNow >= nextDecisionCleanup)
                {
                    await CleanupOldDecisionsAsync(db, stoppingToken);
                    nextDecisionCleanup = DateTimeOffset.UtcNow.AddHours(1);
                }

                List<WaitingRoomPolicySnapshot> policies = await LoadPoliciesAsync(db, stoppingToken);
                WaitingRoomPolicySnapshot[] active = policies
                    .Where(policy => policy.State == WaitingRoomPolicyState.Active && policy.SaleOpen)
                    .ToArray();

                if (sample == 0 && predictiveOptions.Value.ShadowEnabled)
                    shadowEvaluator.PruneInactive(active.Select(policy => policy.EventSessionId).ToHashSet());

                WaitingRoomMetrics.ActivePolicies.Set(active.Length);
                if (predictiveOptions.Value.ShadowEnabled && active.Length == 0)
                    WaitingRoomMetrics.ResetShadowMetrics();

                if (policies.Count > 0)
                    await ProcessPoliciesAsync(scope.ServiceProvider, db, policies, active, sample, shadowEvaluator, stoppingToken);

                if (++sample >= 20)
                {
                    sample = 0;
                    await WaitingRoomMetrics.SamplePoliciesAsync(
                        policies,
                        scope.ServiceProvider.GetRequiredService<IConnectionMultiplexer>(),
                        scope.ServiceProvider.GetRequiredService<IAdmissionBudgetStore>(),
                        stoppingToken);
                }

                WaitingRoomMetrics.LastSuccess.Set(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                WaitingRoomMetrics.Failures.Inc();
                logger.LogWarning("Waiting room controller paused after {FailureType}", exception.GetType().Name);
            }

            try { await Task.Delay(TimeSpan.FromMilliseconds(250), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private static async Task CleanupOldDecisionsAsync(TixFlowDbContext db, CancellationToken stoppingToken)
    {
        // Decisions are operational telemetry, not a booking ledger.
        // Every replica may attempt this; the predicate makes retries safe.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM waiting_room_admission_decisions
            WHERE decided_at_utc < {DateTimeOffset.UtcNow.AddDays(-7)}
            """, stoppingToken);
    }

    private static Task<List<WaitingRoomPolicySnapshot>> LoadPoliciesAsync(
        TixFlowDbContext db,
        CancellationToken stoppingToken) =>
        db.WaitingRoomPolicies.AsNoTracking()
            .Where(policy => policy.State != WaitingRoomPolicyState.Disabled)
            .Select(policy => new WaitingRoomPolicySnapshot(
                policy.EventSessionId,
                policy.MaxGrantsPerSecond,
                policy.MaxConcurrentAdmissions,
                policy.AdaptiveEnabled,
                policy.State,
                db.EventSessions.Any(session => session.Id == policy.EventSessionId
                    && session.Status == SessionStatus.OnSale && session.Event.Status == EventStatus.Published)))
            .ToListAsync(stoppingToken);

    private async Task ProcessPoliciesAsync(
        IServiceProvider services,
        TixFlowDbContext db,
        IReadOnlyList<WaitingRoomPolicySnapshot> policies,
        WaitingRoomPolicySnapshot[] active,
        int sample,
        ShadowForecastEvaluator shadowEvaluator,
        CancellationToken stoppingToken)
    {
        var store = services.GetRequiredService<IWaitingRoomStore>();
        var budgets = services.GetRequiredService<IAdmissionBudgetStore>();

        foreach (WaitingRoomPolicySnapshot policy in policies)
            await ReconcilePolicyLeasesAsync(db, store, policy.EventSessionId, sample == 0, stoppingToken);

        WorkerHealth? worker = null;
        double dbProbeMs = 0;
        if (sample == 0 && active.Any(policy => policy.AdaptiveEnabled))
        {
            var timer = Stopwatch.StartNew();
            worker = await AdmissionWorkerProbe.ReadAsync(db, stoppingToken);
            dbProbeMs = timer.Elapsed.TotalMilliseconds;
        }

        var shadowAggregate = new ShadowForecastAggregate();
        foreach (WaitingRoomPolicySnapshot policy in active)
        {
            int appliedRate = policy.MaxGrantsPerSecond;
            if (sample == 0 && policy.AdaptiveEnabled)
            {
                appliedRate = await UpdateAdaptiveBudgetAsync(
                    services, db, budgets, policy, worker!, dbProbeMs, stoppingToken);
            }

            for (int index = 0; index < 200; index++)
            {
                if (await store.GrantNextAsync(policy.EventSessionId, policy.MaxGrantsPerSecond,
                        stoppingToken, policy.MaxConcurrentAdmissions, policy.AdaptiveEnabled) is null)
                    break;
            }

            if (sample == 0 && predictiveOptions.Value.ShadowEnabled)
            {
                var predictiveStore = services.GetRequiredService<PredictiveTrafficStore>();
                shadowAggregate = await shadowEvaluator.EvaluatePolicyAsync(
                    policy, appliedRate, predictiveStore, predictiveOptions.Value, shadowAggregate, stoppingToken);
            }
        }

        if (sample == 0 && predictiveOptions.Value.ShadowEnabled)
        {
            WaitingRoomMetrics.ForecastJoins.Set(shadowAggregate.Joins);
            WaitingRoomMetrics.ForecastAlerts.Set(shadowAggregate.Alerts);
            WaitingRoomMetrics.ForecastRecommendedBudget.Set(shadowAggregate.RecommendedBudget);
            WaitingRoomMetrics.ForecastJoinError.Set(shadowAggregate.MaxJoinError);
        }
    }

    private static async Task ReconcilePolicyLeasesAsync(
        TixFlowDbContext db,
        IWaitingRoomStore store,
        Guid eventSessionId,
        bool pruneStaleLeases,
        CancellationToken stoppingToken)
    {
        // PostgreSQL is the durable record of a Hold. Rebuild missing Redis
        // leases before this replica can issue another admission.
        var holds = await db.Holds.AsNoTracking()
            .Where(hold => hold.EventSessionId == eventSessionId
                && hold.AdmissionQueueId != null && hold.Status == HoldStatus.Active
                && hold.ExpiresAtUtc > DateTimeOffset.UtcNow)
            .Select(hold => new { hold.Id, hold.AdmissionQueueId, hold.ExpiresAtUtc })
            .ToListAsync(stoppingToken);
        foreach (var hold in holds)
            await store.RestoreAsync(hold.AdmissionQueueId!.Value, eventSessionId,
                hold.Id, hold.ExpiresAtUtc, stoppingToken);

        if (!pruneStaleLeases) return;

        IReadOnlyList<WaitingRoomLease> leases = await store.ListLeasesAsync(eventSessionId, stoppingToken);
        foreach (WaitingRoomLease lease in leases.Where(lease => lease.Status == "Active" && lease.HoldId.HasValue))
        {
            bool stillActive = await db.Holds.AsNoTracking().AnyAsync(hold =>
                hold.Id == lease.HoldId && hold.AdmissionQueueId == lease.QueueId
                && hold.Status == HoldStatus.Active && hold.ExpiresAtUtc > DateTimeOffset.UtcNow,
                stoppingToken);
            if (!stillActive)
                await store.ReleaseAsync(lease.QueueId, eventSessionId, lease.HoldId!.Value, stoppingToken);
        }
    }

    private async Task<int> UpdateAdaptiveBudgetAsync(
        IServiceProvider services,
        TixFlowDbContext db,
        IAdmissionBudgetStore budgets,
        WaitingRoomPolicySnapshot policy,
        WorkerHealth worker,
        double dbProbeMs,
        CancellationToken stoppingToken)
    {
        AdmissionTrafficWindow traffic = await budgets.ReadWindowAsync(policy.EventSessionId, stoppingToken);
        var signals = new AdmissionSignals(traffic, dbProbeMs,
            worker.AgeSeconds, worker.BrokerAvailable, worker.OldestPendingSeconds);
        AdmissionAssessment assessment = AdmissionBudgetRules.Assess(signals);
        int? predictiveCap = null;

        if (predictiveOptions.Value.BoundedAutoEnabled
            && predictiveOptions.Value.CanarySessionIds.Contains(policy.EventSessionId))
        {
            try
            {
                var predictiveStore = services.GetRequiredService<PredictiveTrafficStore>();
                var windows = await predictiveStore.ReadAsync(policy.EventSessionId, stoppingToken);
                TrafficForecast forecast = forecaster.Predict(windows.Previous, windows.Latest)[0];
                predictiveCap = BoundedForecastAdmission.SelectCap(policy.MaxGrantsPerSecond,
                    forecast, windows.Previous.Holds + windows.Latest.Holds,
                    predictiveOptions.Value.MinimumObservedHolds, assessment.Health);
                signals = signals with
                {
                    PredictiveCap = predictiveCap,
                    ForecastModelVersion = forecast.ModelVersion,
                    ForecastHoldsPerSecond = forecast.HoldsPerSecond
                };
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                WaitingRoomMetrics.ForecastFailures.Inc();
                logger.LogWarning("Predictive cap unavailable after {FailureType}; using adaptive budget",
                    exception.GetType().Name);
            }
        }

        AdmissionBudgetDecision decision = await budgets.DecideAsync(policy.EventSessionId,
            policy.MaxGrantsPerSecond, assessment, signals, stoppingToken, predictiveCap);
        if (decision.Changed)
        {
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

        return decision.EffectiveRate;
    }
}
