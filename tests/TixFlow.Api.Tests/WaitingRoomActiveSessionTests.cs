using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using TixFlow.Application.WaitingRoom;
using TixFlow.Infrastructure.Processing;

namespace TixFlow.Api.Tests;

[Collection("Integration")]
public sealed class WaitingRoomActiveSessionTests(AuthApiFactory factory)
{
    private static readonly Guid SessionId = Guid.Parse("40000000-0000-0000-0000-000000000001");
    private static readonly Guid TicketTypeId = Guid.Parse("50000000-0000-0000-0000-000000000012");

    [Fact]
    public async Task TwoReplicasRetainCapacityFromBoundIntentThroughHoldAndReleaseOnce()
    {
        using WebApplicationFactory<Program> replica = factory.WithWebHostBuilder(_ => { });
        IWaitingRoomStore first = factory.Services.GetRequiredService<IWaitingRoomStore>();
        IWaitingRoomStore second = replica.Services.GetRequiredService<IWaitingRoomStore>();
        Guid sale = Guid.NewGuid();
        QueueEntrySnapshot[] entries = new QueueEntrySnapshot[8];
        for (int i = 0; i < entries.Length; i++)
            entries[i] = await first.JoinAsync(sale, $"active-{i}", CancellationToken.None);
        QueueEntrySnapshot?[] grants = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(i => (i % 2 == 0 ? first : second).GrantNextAsync(sale, 1000, CancellationToken.None, 2)));
        QueueEntrySnapshot[] admitted = grants.OfType<QueueEntrySnapshot>().ToArray();
        Assert.Equal(2, admitted.Length);
        QueueEntrySnapshot firstGrant = admitted.Single(entry => entry.Sequence == 1);
        Assert.Equal("OK", await second.BindIntentAsync(firstGrant.QueueId, sale, firstGrant.GrantId!.Value,
            "active-0", "same-key", "same-body", CancellationToken.None));
        Assert.Null(await first.GrantNextAsync(sale, 1000, CancellationToken.None, 2));
        Guid holdId = Guid.NewGuid();
        Assert.True(await first.ActivateAsync(firstGrant.QueueId, sale, holdId,
            DateTimeOffset.UtcNow.AddMinutes(10), CancellationToken.None));
        Assert.Null(await second.GrantNextAsync(sale, 1000, CancellationToken.None, 2));
        Assert.Equal("CONFLICT", await second.BindIntentAsync(firstGrant.QueueId, sale, firstGrant.GrantId.Value,
            "active-0", "other-key", "same-body", CancellationToken.None));
        await second.ReleaseAsync(firstGrant.QueueId, sale, Guid.NewGuid(), CancellationToken.None);
        Assert.Null(await first.GrantNextAsync(sale, 1000, CancellationToken.None, 2));
        await second.ReleaseAsync(firstGrant.QueueId, sale, holdId, CancellationToken.None);
        await first.ReleaseAsync(firstGrant.QueueId, sale, holdId, CancellationToken.None);
        Assert.Equal(3, (await first.GrantNextAsync(sale, 1000, CancellationToken.None, 2))?.Sequence);
        Assert.Equal(2, (await first.ListLeasesAsync(sale, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task HoldHeartbeatCannotExtendDeadlineAndCancellationFreesNextCustomer()
    {
        await ResetSlots();
        string suffix = Guid.NewGuid().ToString("N");
        using HttpClient owner = Client($"active-owner-{suffix}");
        using HttpClient next = Client($"active-next-{suffix}");
        Guid? holdId = null;
        Guid? nextQueueId = null;
        long holdVersion = 0;
        await factory.ExecuteSqlAsync($"""
            INSERT INTO waiting_room_policies(event_session_id, state, max_grants_per_second, max_concurrent_admissions)
            VALUES ('{SessionId}', 'Active', 100, 1)
            ON CONFLICT (event_session_id) DO UPDATE SET state = 'Active', max_concurrent_admissions = 1;
            """);
        try
        {
            Guid ownerQueueId = await Join(owner);
            string token = await AdmissionToken(owner, ownerQueueId);
            using HttpResponseMessage created = await PostHold(owner, $"active-hold-{suffix}", token);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            JsonElement hold = (await Read(created)).GetProperty("data");
            holdId = hold.GetProperty("id").GetGuid();
            holdVersion = hold.GetProperty("version").GetInt64();
            DateTimeOffset deadline = hold.GetProperty("expiresAtUtc").GetDateTimeOffset();

            using HttpResponseMessage heartbeat = await owner.PostAsync(
                $"/api/v1/waiting-room/active/{holdId}/heartbeat", null);
            Assert.Equal(HttpStatusCode.OK, heartbeat.StatusCode);
            Assert.Equal(deadline, (await Read(heartbeat)).GetProperty("data")
                .GetProperty("expiresAtUtc").GetDateTimeOffset());
            using HttpResponseMessage outsider = await next.PostAsync(
                $"/api/v1/waiting-room/active/{holdId}/heartbeat", null);
            Assert.Equal(HttpStatusCode.NotFound, outsider.StatusCode);

            nextQueueId = await Join(next);
            using HttpResponseMessage waiting = await next.GetAsync(
                $"/api/v1/waiting-room/status?queueId={nextQueueId}");
            Assert.Equal("Waiting", (await Read(waiting)).GetProperty("data").GetProperty("status").GetString());
            Assert.Equal(1, await ActiveCount());

            await Cancel(owner, holdId.Value, holdVersion, suffix);
            holdId = null;
            Assert.NotNull(await AdmissionToken(next, nextQueueId.Value));
            Assert.Equal(1, await ActiveCount());
        }
        finally
        {
            if (holdId.HasValue) await Cancel(owner, holdId.Value, holdVersion, suffix);
            if (nextQueueId.HasValue)
                using (HttpResponseMessage abandoned = await next.DeleteAsync(
                           $"/api/v1/waiting-room/{nextQueueId}"))
                    Assert.Equal(HttpStatusCode.NoContent, abandoned.StatusCode);
            await factory.ExecuteSqlAsync($"DELETE FROM waiting_room_policies WHERE event_session_id = '{SessionId}';");
        }
    }

    [Fact]
    public async Task RestartedReplicaRestoresActiveHoldBeforeGrantingAnotherCustomer()
    {
        await ResetSlots();
        string suffix = Guid.NewGuid().ToString("N");
        using HttpClient owner = Client($"restore-owner-{suffix}");
        Guid? holdId = null;
        long holdVersion = 0;
        await factory.ExecuteSqlAsync($"""
            INSERT INTO waiting_room_policies(event_session_id, state, max_grants_per_second, max_concurrent_admissions)
            VALUES ('{SessionId}', 'Active', 100, 1)
            ON CONFLICT (event_session_id) DO UPDATE SET state = 'Active', max_concurrent_admissions = 1;
            """);
        try
        {
            Guid queueId = await Join(owner);
            string token = await AdmissionToken(owner, queueId);
            using HttpResponseMessage created = await PostHold(owner, $"restore-hold-{suffix}", token);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            JsonElement hold = (await Read(created)).GetProperty("data");
            holdId = hold.GetProperty("id").GetGuid();
            holdVersion = hold.GetProperty("version").GetInt64();
            IDatabase redis = factory.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
            await redis.KeyDeleteAsync($"wr:entry:{queueId:D}");
            await redis.KeyDeleteAsync($"wr:active:{SessionId:D}");

            using WebApplicationFactory<Program> replica = factory.WithWebHostBuilder(_ => { });
            _ = replica.Services.GetRequiredService<IWaitingRoomStore>();
            for (int attempt = 0; attempt < 50 && await ActiveCount() != 1; attempt++)
                await Task.Delay(100);
            Assert.Equal(1, await ActiveCount());

            IWaitingRoomStore store = replica.Services.GetRequiredService<IWaitingRoomStore>();
            QueueEntrySnapshot next = await store.JoinAsync(SessionId, $"restore-next-{suffix}", CancellationToken.None);
            Assert.Null(await store.GrantNextAsync(SessionId, 1000, CancellationToken.None, 1));
            Assert.Equal("Waiting", (await store.GetAsync(next.QueueId, $"restore-next-{suffix}",
                CancellationToken.None))?.Status);
            Assert.Equal(holdId, (await store.ListLeasesAsync(SessionId, CancellationToken.None))
                .Single().HoldId);
            Assert.True(await store.AbandonAsync(next.QueueId, $"restore-next-{suffix}", CancellationToken.None));
        }
        finally
        {
            if (holdId.HasValue) await Cancel(owner, holdId.Value, holdVersion, suffix);
            await factory.ExecuteSqlAsync($"DELETE FROM waiting_room_policies WHERE event_session_id = '{SessionId}';");
        }
    }

    [Fact]
    public async Task PaidCheckoutAndExpiredHoldEventuallyReleaseTheirActiveSlots()
    {
        await ResetSlots();
        string suffix = Guid.NewGuid().ToString("N");
        using HttpClient customer = Client($"settle-owner-{suffix}");
        await factory.ExecuteSqlAsync($"""
            INSERT INTO waiting_room_policies(event_session_id, state, max_grants_per_second, max_concurrent_admissions)
            VALUES ('{SessionId}', 'Active', 100, 1)
            ON CONFLICT (event_session_id) DO UPDATE SET state = 'Active', max_concurrent_admissions = 1;
            """);
        try
        {
            Guid queueId = await Join(customer);
            string token = await AdmissionToken(customer, queueId);
            using HttpResponseMessage created = await PostHold(customer, $"settle-hold-{suffix}", token);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Guid holdId = (await Read(created)).GetProperty("data").GetProperty("id").GetGuid();
            using HttpResponseMessage checkout = await PostWithVersion(customer,
                $"/api/v1/holds/{holdId}/checkout", $"checkout-{suffix}", 0, null);
            Assert.Equal(HttpStatusCode.Created, checkout.StatusCode);
            Guid orderId = (await Read(checkout)).GetProperty("data").GetProperty("id").GetGuid();
            Assert.Equal(1, await ActiveCount());
            using HttpResponseMessage payment = await PostWithVersion(customer,
                $"/api/v1/orders/{orderId}/payments/mock", $"payment-{suffix}", 0,
                new { outcome = "Succeeded" });
            Assert.Equal(HttpStatusCode.Created, payment.StatusCode);
            for (int attempt = 0; attempt < 60 && await ActiveCount() != 0; attempt++)
                await Task.Delay(100);
            Assert.Equal(0, await ActiveCount());

            Guid expiryQueue = await Join(customer);
            string expiryToken = await AdmissionToken(customer, expiryQueue);
            using HttpResponseMessage expiring = await PostHold(customer, $"expire-hold-{suffix}", expiryToken);
            Assert.Equal(HttpStatusCode.Created, expiring.StatusCode);
            Guid expiringHoldId = (await Read(expiring)).GetProperty("data").GetProperty("id").GetGuid();
            await factory.ExecuteSqlAsync($"""
                UPDATE holds SET expires_at_utc = clock_timestamp() - interval '1 second'
                WHERE id = '{expiringHoldId}';
                """);
            Assert.Equal(1, await new HoldExpiry(factory.ConnectionString).RunBatchAsync());
            for (int attempt = 0; attempt < 60 && await ActiveCount() != 0; attempt++)
                await Task.Delay(100);
            Assert.Equal(0, await ActiveCount());
            using HttpResponseMessage expiredHeartbeat = await customer.PostAsync(
                $"/api/v1/waiting-room/active/{expiringHoldId}/heartbeat", null);
            Assert.Equal(HttpStatusCode.Conflict, expiredHeartbeat.StatusCode);
        }
        finally
        {
            await factory.ExecuteSqlAsync($"DELETE FROM waiting_room_policies WHERE event_session_id = '{SessionId}';");
        }
    }

    private async Task<long> ActiveCount() => await factory.Services
        .GetRequiredService<IConnectionMultiplexer>().GetDatabase()
        .SortedSetLengthAsync($"wr:active:{SessionId:D}");

    private async Task ResetSlots() => await factory.Services
        .GetRequiredService<IConnectionMultiplexer>().GetDatabase()
        .KeyDeleteAsync($"wr:active:{SessionId:D}");

    private async Task<Guid> Join(HttpClient client)
    {
        using HttpResponseMessage joined = await client.PostAsJsonAsync("/api/v1/waiting-room/join",
            new { eventSessionId = SessionId });
        Assert.Equal(HttpStatusCode.OK, joined.StatusCode);
        return (await Read(joined)).GetProperty("data").GetProperty("queueId").GetGuid();
    }

    private static async Task<string> AdmissionToken(HttpClient client, Guid queueId)
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            using HttpResponseMessage status = await client.GetAsync(
                $"/api/v1/waiting-room/status?queueId={queueId}");
            JsonElement data = (await Read(status)).GetProperty("data");
            if (data.GetProperty("status").GetString() == "Admitted")
                return data.GetProperty("admissionToken").GetString()!;
            await Task.Delay(100);
        }
        throw new TimeoutException("No admission was granted before the test deadline.");
    }

    private static async Task<HttpResponseMessage> PostHold(HttpClient client, string key, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/holds")
        {
            Content = JsonContent.Create(new { eventSessionId = SessionId,
                items = new[] { new { ticketTypeId = TicketTypeId,
                    inventoryMode = "GeneralAdmission", quantity = 1 } } })
        };
        request.Headers.Add("Idempotency-Key", key);
        request.Headers.Add("X-Admission-Token", token);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PostWithVersion(HttpClient client, string path,
        string key, long version, object? body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
            { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key);
        request.Headers.Add("X-Expected-Version", version.ToString());
        return await client.SendAsync(request);
    }

    private static async Task Cancel(HttpClient client, Guid holdId, long version, string suffix)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/api/v1/holds/{holdId}/cancellations")
            { Content = JsonContent.Create(new { reason = "Active slot test cleanup" }) };
        request.Headers.Add("Idempotency-Key", $"active-cancel-{suffix}");
        request.Headers.Add("X-Expected-Version", version.ToString());
        using HttpResponseMessage cancelled = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
    }

    private static async Task<JsonElement> Read(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private HttpClient Client(string subject)
    {
        HttpClient client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            factory.Token(subject, $"{subject}@example.test", ["Customer"]));
        return client;
    }
}
