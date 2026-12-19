using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using TixFlow.Application.WaitingRoom;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Events;
using TixFlow.Domain.WaitingRoom;
using TixFlow.Infrastructure.Persistence;
using TixFlow.WaitingRoom.Core.Protocol;

namespace TixFlow.Api.Modules.WaitingRoom;

// Every API replica may run this loop. Redis enforces the shared per-second budget.
public sealed class WaitingRoomController(
    IServiceScopeFactory scopes,
    ILogger<WaitingRoomController> logger,
    IOptions<PredictiveAdmissionOptions> predictiveOptions,
    IOptions<WaitingRoomEngineOptions> engineOptions,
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
                {
                    if (engineOptions.Value.IsDistributed)
                    {
                        if (sample == 0)
                        {
                            await ProcessDistributedPoliciesAsync(scope.ServiceProvider, db, active, stoppingToken);
                        }
                    }
                    else
                    {
                        await ProcessPoliciesAsync(scope.ServiceProvider, db, policies, active, sample, shadowEvaluator, stoppingToken);
                    }
                }

                if (++sample >= 20)
                {
                    sample = 0;
                    if (!engineOptions.Value.IsDistributed)
                    {
                        await WaitingRoomMetrics.SamplePoliciesAsync(
                            policies,
                            scope.ServiceProvider.GetRequiredService<IConnectionMultiplexer>(),
                            scope.ServiceProvider.GetRequiredService<IAdmissionBudgetStore>(),
                            stoppingToken);
                    }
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

    private async Task ProcessDistributedPoliciesAsync(
        IServiceProvider services,
        TixFlowDbContext db,
        WaitingRoomPolicySnapshot[] active,
        CancellationToken stoppingToken)
    {
        var router = services.GetRequiredService<IDistributedWaitingRoomRouter>();
        var regulator = services.GetRequiredService<DistributedTrafficRegulatorService>();
        regulator.PruneInactive(active.Select(p => p.EventSessionId).ToHashSet());

        if (active.Length == 0)
        {
            WaitingRoomMetrics.DvwrEffectiveDesiredUsers.Set(0);
            WaitingRoomMetrics.DvwrRecommendedDesiredUsers.Set(0);
            WaitingRoomMetrics.DvwrFastPathSlots.Set(0);
            WaitingRoomMetrics.DvwrHighSurgeSessions.Set(0);
            return;
        }

        WorkerHealth? worker = null;
        double dbProbeMs = 0;
        if (active.Any(policy => policy.AdaptiveEnabled))
        {
            var timer = Stopwatch.StartNew();
            worker = await AdmissionWorkerProbe.ReadAsync(db, stoppingToken);
            dbProbeMs = timer.Elapsed.TotalMilliseconds;
        }

        var sumEffective = 0;
        var sumRecommended = 0;
        var sumFastPath = 0;
        var surgeCount = 0;

        foreach (WaitingRoomPolicySnapshot policy in active)
        {
            var decision = await regulator.EvaluateAndSyncAsync(
                policy,
                router,
                services,
                worker,
                dbProbeMs,
                predictiveOptions.Value,
                stoppingToken);

            sumEffective += decision.EffectiveDesiredUsers;
            sumRecommended += decision.RecommendedDesiredUsers;
            sumFastPath += decision.EffectiveFastPathSlots;
            if (decision.Regime == TrafficRegime.HighSurge)
            {
                surgeCount++;
            }
        }

        WaitingRoomMetrics.DvwrEffectiveDesiredUsers.Set(sumEffective);
        WaitingRoomMetrics.DvwrRecommendedDesiredUsers.Set(sumRecommended);
        WaitingRoomMetrics.DvwrFastPathSlots.Set(sumFastPath);
        WaitingRoomMetrics.DvwrHighSurgeSessions.Set(surgeCount);
    }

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
            await PolicyLeaseReconciler.ReconcileAsync(db, store, policy.EventSessionId, sample == 0, stoppingToken);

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
                appliedRate = await AdaptiveBudgetUpdater.UpdateAsync(
                    services, db, budgets, policy, worker!, dbProbeMs,
                    predictiveOptions.Value, forecaster, logger, stoppingToken);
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
}
