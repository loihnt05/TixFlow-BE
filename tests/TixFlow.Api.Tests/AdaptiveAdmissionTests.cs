using Microsoft.AspNetCore.Mvc.Testing;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using TixFlow.Application.WaitingRoom;

namespace TixFlow.Api.Tests;

[Collection("Integration")]
public sealed class AdaptiveAdmissionTests(AuthApiFactory factory)
{
    private static readonly Guid SessionId = Guid.Parse("40000000-0000-0000-0000-000000000001");
    [Theory]
    [InlineData(31, true, 0, 0, 0, AdmissionHealth.Stopped, "WORKER_STALE")]
    [InlineData(1, false, 0, 0, 0, AdmissionHealth.Stopped, "BROKER_UNAVAILABLE")]
    [InlineData(1, true, 60, 0, 0, AdmissionHealth.Stopped, "OUTBOX_BACKLOG")]
    [InlineData(1, true, 0, 1600, 0, AdmissionHealth.Stopped, "DB_SLOW")]
    [InlineData(1, true, 0, 400, 0, AdmissionHealth.Degraded, "DB_SLOW")]
    [InlineData(1, true, 0, 10, 0, AdmissionHealth.Healthy, "HEALTHY")]
    public void HealthRulesReactToInfrastructureSignals(double age, bool broker, double backlog,
        double dbMs, int errors, AdmissionHealth expected, string reason)
    {
        var traffic = new AdmissionTrafficWindow(10, 10, 0, errors, 250);
        Assert.Equal(new AdmissionAssessment(expected, reason),
            AdmissionBudgetRules.Assess(new(traffic, dbMs, age, broker, backlog)));
    }

    [Fact]
    public void HealthRulesReactToHoldLatencyAndErrorRatios()
    {
        Assert.Equal(new AdmissionAssessment(AdmissionHealth.Degraded, "THROTTLED"),
            AdmissionBudgetRules.Assess(new(new(10, 10, 2, 0, 250), 10, 1, true, 0)));
        Assert.Equal(new AdmissionAssessment(AdmissionHealth.Degraded, "HOLD_LATENCY"),
            AdmissionBudgetRules.Assess(new(new(10, 10, 0, 0, 2000), 10, 1, true, 0)));
        Assert.Equal(new AdmissionAssessment(AdmissionHealth.Stopped, "HOLD_LATENCY"),
            AdmissionBudgetRules.Assess(new(new(10, 10, 0, 0, 4000), 10, 1, true, 0)));
        Assert.Equal(new AdmissionAssessment(AdmissionHealth.Stopped, "HOLD_ERRORS"),
            AdmissionBudgetRules.Assess(new(new(10, 10, 0, 2, 250), 10, 1, true, 0)));
    }

    [Fact]
    public async Task SharedRedisBudgetStopsGrantsAndRecoversWithHysteresis()
    {
        using WebApplicationFactory<Program> replica = factory.WithWebHostBuilder(_ => { });
        IAdmissionBudgetStore first = factory.Services.GetRequiredService<IAdmissionBudgetStore>();
        IAdmissionBudgetStore second = replica.Services.GetRequiredService<IAdmissionBudgetStore>();
        IWaitingRoomStore queue = replica.Services.GetRequiredService<IWaitingRoomStore>();
        IDatabase redis = factory.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        Guid sale = Guid.NewGuid();
        for (int i = 0; i < 10; i++)
            await first.RecordOutcomeAsync(sale, 503, 3200, CancellationToken.None);
        AdmissionTrafficWindow window = await second.ReadWindowAsync(sale, CancellationToken.None);
        Assert.Equal(10, window.Requests);
        Assert.Equal(1, window.Rate5xx);
        Assert.Equal(4000, window.HoldP95UpperBoundMs);
        var badSignals = new AdmissionSignals(window, 20, 1, true, 0);
        AdmissionAssessment stopped = AdmissionBudgetRules.Assess(badSignals);
        Assert.Equal(AdmissionHealth.Stopped, stopped.Health);
        AdmissionBudgetDecision stoppedDecision = await first.DecideAsync(sale, 10, stopped, badSignals,
            CancellationToken.None);
        Assert.Equal(0, stoppedDecision.EffectiveRate);
        Assert.True(stoppedDecision.Changed);
        Assert.False((await second.DecideAsync(sale, 10, stopped, badSignals,
            CancellationToken.None)).Changed);

        await queue.JoinAsync(sale, "budget-test", CancellationToken.None);
        Assert.Null(await queue.GrantNextAsync(sale, 10, CancellationToken.None, 2, true));
        var healthySignals = new AdmissionSignals(new(0, 0, 0, 0, 0), 10, 1, true, 0);
        var healthy = AdmissionBudgetRules.Assess(healthySignals);
        for (int i = 0; i < 2; i++)
        {
            await redis.HashSetAsync($"wr:adaptive:{sale:D}", "updatedAt",
                DateTimeOffset.UtcNow.AddSeconds(-6).ToUnixTimeMilliseconds());
            Assert.Equal(0, (await second.DecideAsync(sale, 10, healthy, healthySignals,
                CancellationToken.None)).EffectiveRate);
        }
        await redis.HashSetAsync($"wr:adaptive:{sale:D}", "updatedAt",
            DateTimeOffset.UtcNow.AddSeconds(-6).ToUnixTimeMilliseconds());
        Assert.Equal(1, (await first.DecideAsync(sale, 10, healthy, healthySignals,
            CancellationToken.None)).EffectiveRate);
        Assert.NotNull(await queue.GrantNextAsync(sale, 10, CancellationToken.None, 2, true));
        await redis.HashSetAsync($"wr:adaptive:{sale:D}",
            [new HashEntry("budget", 8),
                new HashEntry("updatedAt", DateTimeOffset.UtcNow.AddSeconds(-6).ToUnixTimeMilliseconds())]);
        AdmissionBudgetDecision reduced = await second.DecideAsync(sale, 10,
            new(AdmissionHealth.Degraded, "THROTTLED"), healthySignals, CancellationToken.None);
        Assert.Equal(4, reduced.EffectiveRate);
        AdmissionBudgetDecision halted = await first.DecideAsync(sale, 10, stopped, badSignals,
            CancellationToken.None);
        Assert.Equal(0, halted.EffectiveRate);
        await redis.HashSetAsync($"wr:adaptive:{sale:D}", "updatedAt", 0);
        await queue.JoinAsync(sale, "budget-stale", CancellationToken.None);
        Assert.Null(await queue.GrantNextAsync(sale, 10, CancellationToken.None, 2, true));
    }

    [Fact]
    public async Task PredictiveCapKeepsConfiguredRateAndNeverOverridesStoppedHealth()
    {
        IAdmissionBudgetStore budgets = factory.Services.GetRequiredService<IAdmissionBudgetStore>();
        IDatabase redis = factory.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        Guid sale = Guid.NewGuid();
        var signals = new AdmissionSignals(new(20, 20, 0, 0, 250), 10, 1, true, 0)
        {
            PredictiveCap = 8, ForecastModelVersion = "linear-v1-reviewed",
            ForecastHoldsPerSecond = 9
        };
        await redis.HashSetAsync($"wr:adaptive:{sale:D}",
            [new HashEntry("budget", 10),
                new HashEntry("updatedAt", DateTimeOffset.UtcNow.AddSeconds(-6).ToUnixTimeMilliseconds())]);
        AdmissionBudgetDecision capped = await budgets.DecideAsync(sale, 10,
            new(AdmissionHealth.Healthy, "HEALTHY"), signals, CancellationToken.None, 8);
        Assert.Equal(10, capped.ConfiguredRate);
        Assert.Equal(8, capped.EffectiveRate);
        Assert.Contains("PREDICTIVE_CAP", capped.Reason);
        Assert.Contains("linear-v1-reviewed", capped.SignalsJson);
        Assert.Equal(8, (int)await redis.HashGetAsync($"wr:adaptive:{sale:D}", "predictiveCap"));
        AdmissionBudgetDecision stopped = await budgets.DecideAsync(sale, 10,
            new(AdmissionHealth.Stopped, "BROKER_UNAVAILABLE"), signals, CancellationToken.None, 8);
        Assert.Equal(0, stopped.EffectiveRate);
        await redis.HashSetAsync($"wr:adaptive:{sale:D}", "updatedAt",
            DateTimeOffset.UtcNow.AddSeconds(-6).ToUnixTimeMilliseconds());
        AdmissionBudgetDecision rolledBack = await budgets.DecideAsync(sale, 10,
            new(AdmissionHealth.Healthy, "HEALTHY"), signals, CancellationToken.None);
        Assert.Equal(10, rolledBack.ConfiguredRate);
        Assert.Equal(10, (int)await redis.HashGetAsync($"wr:adaptive:{sale:D}", "predictiveCap"));
    }

    [Fact]
    public async Task ManagementPolicyPersistsAdaptiveOptInAndKeepsItWhenPaused()
    {
        Guid sale = Guid.NewGuid();
        using HttpClient admin = Client($"adaptive-policy-{sale:N}", "Admin");
        using HttpClient customer = Client($"adaptive-reader-{sale:N}", "Customer");
        await factory.ExecuteSqlAsync($"""
            INSERT INTO event_sessions(id, event_id, name, starts_at_utc, ends_at_utc, status)
            SELECT '{sale}', event_id, 'Adaptive policy test',
                starts_at_utc + interval '300 days', ends_at_utc + interval '300 days', 'OnSale'
            FROM event_sessions WHERE id = '{SessionId}';
            """);
        string path = $"/api/v1/management/event-sessions/{sale}/waiting-room-policy";
        try
        {
            using HttpResponseMessage initial = await admin.GetAsync(path);
            Assert.False((await Read(initial)).GetProperty("data").GetProperty("adaptiveEnabled").GetBoolean());
            using HttpResponseMessage active = await admin.PutAsJsonAsync(path,
                new { state = "Active", maxGrantsPerSecond = 5, maxConcurrentAdmissions = 3,
                    adaptiveEnabled = true, expectedVersion = 0, reason = "Enable adaptive admission for test" });
            Assert.Equal(HttpStatusCode.OK, active.StatusCode);
            Assert.True((await Read(active)).GetProperty("data").GetProperty("adaptiveEnabled").GetBoolean());
            using HttpResponseMessage paused = await admin.PutAsJsonAsync(path,
                new { state = "Paused", maxGrantsPerSecond = 5, expectedVersion = 1,
                    reason = "Pause adaptive admission for review" });
            Assert.Equal(HttpStatusCode.OK, paused.StatusCode);
            Assert.True((await Read(paused)).GetProperty("data").GetProperty("adaptiveEnabled").GetBoolean());
            using HttpResponseMessage forbidden = await customer.GetAsync(path + "/decisions");
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        }
        finally
        {
            await factory.ExecuteSqlAsync($"DELETE FROM event_sessions WHERE id = '{sale}';");
        }
    }

    [Fact]
    public async Task BrokerFaultStopsControllerAndRecoveryAdmitsWithoutBypassingHoldGate()
    {
        string suffix = Guid.NewGuid().ToString("N");
        using HttpClient customer = Client($"adaptive-{suffix}", "Customer");
        using HttpClient admin = Client($"adaptive-admin-{suffix}", "Admin");
        IDatabase redis = factory.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        await redis.KeyDeleteAsync($"wr:adaptive:{SessionId:D}");
        await redis.KeyDeleteAsync($"wr:active:{SessionId:D}");
        await factory.ExecuteSqlAsync($"""
            INSERT INTO processing_metrics(worker_id, sampled_at_utc, values_json)
            VALUES ('adaptive-{suffix}', clock_timestamp() + interval '1 hour',
                jsonb_build_object('broker', 'unavailable', 'oldestPendingSeconds', 0));
            INSERT INTO waiting_room_policies(event_session_id, state, max_grants_per_second,
                max_concurrent_admissions, adaptive_enabled)
            VALUES ('{SessionId}', 'Active', 5, 1, true)
            ON CONFLICT (event_session_id) DO UPDATE SET state = 'Active',
                max_concurrent_admissions = 1, adaptive_enabled = true;
            """);
        Guid? queueId = null;
        try
        {
            using HttpResponseMessage joined = await customer.PostAsJsonAsync("/api/v1/waiting-room/join",
                new { eventSessionId = SessionId });
            Assert.Equal(HttpStatusCode.OK, joined.StatusCode);
            queueId = (await Read(joined)).GetProperty("data").GetProperty("queueId").GetGuid();
            JsonElement stopped = await WaitForDecision(admin, "BROKER_UNAVAILABLE");
            Assert.Equal(0, stopped.GetProperty("effectiveRate").GetInt32());
            using HttpResponseMessage waiting = await customer.GetAsync(
                $"/api/v1/waiting-room/status?queueId={queueId}");
            Assert.Equal("Waiting", (await Read(waiting)).GetProperty("data").GetProperty("status").GetString());

            await factory.ExecuteSqlAsync($"""
                UPDATE processing_metrics SET values_json =
                    jsonb_build_object('broker', 'available', 'oldestPendingSeconds', 0)
                WHERE worker_id = 'adaptive-{suffix}';
                """);
            await redis.HashSetAsync($"wr:adaptive:{SessionId:D}",
                [new HashEntry("updatedAt", DateTimeOffset.UtcNow.AddSeconds(-6).ToUnixTimeMilliseconds()),
                    new HashEntry("healthyStreak", 2)]);
            for (int attempt = 0; attempt < 100; attempt++)
            {
                using HttpResponseMessage status = await customer.GetAsync(
                    $"/api/v1/waiting-room/status?queueId={queueId}");
                if ((await Read(status)).GetProperty("data").GetProperty("status").GetString() == "Admitted")
                    break;
                await Task.Delay(100);
            }
            using HttpResponseMessage admitted = await customer.GetAsync(
                $"/api/v1/waiting-room/status?queueId={queueId}");
            JsonElement entry = (await Read(admitted)).GetProperty("data");
            Assert.Equal("Admitted", entry.GetProperty("status").GetString());
            JsonElement healthy = await WaitForDecision(admin, "HEALTHY");
            Assert.InRange(healthy.GetProperty("effectiveRate").GetInt32(), 1, 5);

            using var bypass = new HttpRequestMessage(HttpMethod.Post, "/api/v1/holds")
            {
                Content = JsonContent.Create(new { eventSessionId = SessionId,
                    items = new[] { new { ticketTypeId = Guid.Parse("50000000-0000-0000-0000-000000000012"),
                        inventoryMode = "GeneralAdmission", quantity = 1 } } })
            };
            bypass.Headers.Add("Idempotency-Key", $"bypass-{suffix}");
            using HttpResponseMessage rejected = await customer.SendAsync(bypass);
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
            Assert.Equal("WAITING_ROOM_REQUIRED", (await Read(rejected)).GetProperty("code").GetString());
        }
        finally
        {
            if (queueId.HasValue)
                using (HttpResponseMessage abandoned = await customer.DeleteAsync($"/api/v1/waiting-room/{queueId}"))
                    Assert.Equal(HttpStatusCode.NoContent, abandoned.StatusCode);
            await factory.ExecuteSqlAsync($"""
                DELETE FROM waiting_room_policies WHERE event_session_id = '{SessionId}';
                DELETE FROM processing_metrics WHERE worker_id = 'adaptive-{suffix}';
                """);
        }
    }

    private async Task<JsonElement> WaitForDecision(HttpClient client, string reason)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            using HttpResponseMessage response = await client.GetAsync(
                $"/api/v1/management/event-sessions/{SessionId}/waiting-room-policy/decisions?limit=1");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            JsonElement data = (await Read(response)).GetProperty("data");
            if (data.GetArrayLength() > 0 && data[0].GetProperty("reason").GetString() == reason)
                return data[0];
            await Task.Delay(100);
        }
        throw new TimeoutException($"No {reason} decision was recorded.");
    }

    private static async Task<JsonElement> Read(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private HttpClient Client(string subject, string role)
    {
        HttpClient client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            factory.Token(subject, $"{subject}@example.test", [role]));
        return client;
    }
}
