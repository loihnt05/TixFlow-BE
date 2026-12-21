using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TixFlow.Application.WaitingRoom;
using TixFlow.Api.Modules.WaitingRoom;

namespace TixFlow.Api.Tests;

[Collection("Integration")]
public sealed class WaitingRoomAbuseTests(AuthApiFactory factory)
{
    private static readonly Guid SessionId = Guid.Parse("40000000-0000-0000-0000-000000000001");

    [Fact]
    public async Task QuotasAndMultiAccountChallengeAreSharedAcrossReplicas()
    {
        using WebApplicationFactory<Program> replica = factory.WithWebHostBuilder(_ => { });
        IWaitingRoomAbuseStore first = factory.Services.GetRequiredService<IWaitingRoomAbuseStore>();
        IWaitingRoomAbuseStore second = replica.Services.GetRequiredService<IWaitingRoomAbuseStore>();
        Guid sale = Guid.NewGuid();
        var limits = new WaitingRoomAbuseLimits(3, 20, 2, 2);
        Assert.Equal(WaitingRoomJoinAccess.Allowed, await first.CheckJoinAsync(sale, "one", "203.0.113.1",
            limits, true, CancellationToken.None));
        Assert.Equal(WaitingRoomJoinAccess.Allowed, await second.CheckJoinAsync(sale, "two", "203.0.113.1",
            limits, true, CancellationToken.None));
        Assert.Equal(WaitingRoomJoinAccess.ChallengeRequired, await first.CheckJoinAsync(sale, "three",
            "203.0.113.1", limits, true, CancellationToken.None));
        await second.MarkChallengePassedAsync(sale, "three", "203.0.113.1", CancellationToken.None);
        Assert.Equal(WaitingRoomJoinAccess.Allowed, await first.CheckJoinAsync(sale, "three", "203.0.113.1",
            limits, true, CancellationToken.None));
        Assert.Equal(WaitingRoomJoinAccess.Allowed, await second.CheckJoinAsync(sale, "three", "203.0.113.1",
            limits, true, CancellationToken.None));
        Assert.Equal(WaitingRoomJoinAccess.RateLimited, await first.CheckJoinAsync(sale, "three",
            "203.0.113.1", limits, true, CancellationToken.None));
        Assert.True(await first.CheckStatusAsync("one", 2, CancellationToken.None));
        Assert.True(await second.CheckStatusAsync("one", 2, CancellationToken.None));
        Assert.False(await first.CheckStatusAsync("one", 2, CancellationToken.None));
    }

    [Fact]
    public async Task ChallengeNeedsServerValidationBeforeDirectJoin()
    {
        Guid sale = Guid.NewGuid();
        var verifier = new FakeVerifier();
        using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IOptions<WaitingRoomAbuseOptions>>();
                services.AddSingleton(Options.Create(new WaitingRoomAbuseOptions
                {
                    SubjectJoinsPerMinute = 20, IpJoinsPerMinute = 100,
                    DistinctSubjectsBeforeChallenge = 1, StatusReadsPerMinute = 100
                }));
                services.RemoveAll<IOptions<TurnstileOptions>>();
                services.AddSingleton(Options.Create(new TurnstileOptions
                {
                    Enabled = true, SiteKey = "public-test-site-key", Secret = "server-test-secret"
                }));
                services.RemoveAll<ITurnstileVerifier>();
                services.AddSingleton<ITurnstileVerifier>(verifier);
            }));
        using HttpClient first = Client(host, "challenge-first");
        using HttpClient second = Client(host, "challenge-second");
        await factory.ExecuteSqlAsync($"""
            INSERT INTO event_sessions(id, event_id, name, starts_at_utc, ends_at_utc, status)
            SELECT '{sale}', event_id, 'Challenge test',
                starts_at_utc + interval '200 days', ends_at_utc + interval '200 days', 'OnSale'
            FROM event_sessions WHERE id = '{SessionId}';
            INSERT INTO waiting_room_policies(event_session_id, state, max_grants_per_second)
            VALUES ('{sale}', 'Paused', 5);
            """);
        Guid? firstQueue = null;
        Guid? secondQueue = null;
        try
        {
            using HttpResponseMessage firstJoin = await Join(first, sale);
            Assert.Equal(HttpStatusCode.OK, firstJoin.StatusCode);
            firstQueue = (await Read(firstJoin)).GetProperty("data").GetProperty("queueId").GetGuid();

            using HttpResponseMessage challenge = await Join(second, sale);
            Assert.Equal(HttpStatusCode.Forbidden, challenge.StatusCode);
            JsonElement challengeBody = await Read(challenge);
            Assert.Equal("WAITING_ROOM_CHALLENGE_REQUIRED", challengeBody.GetProperty("code").GetString());
            Assert.Equal("public-test-site-key", challengeBody.GetProperty("siteKey").GetString());
            Assert.Equal(0, verifier.Calls);
            using HttpResponseMessage invalid = await Join(second, sale, "invalid");
            Assert.Equal(HttpStatusCode.Forbidden, invalid.StatusCode);
            Assert.Equal(1, verifier.Calls);
            using HttpResponseMessage verified = await Join(second, sale, "valid");
            Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
            secondQueue = (await Read(verified)).GetProperty("data").GetProperty("queueId").GetGuid();
            using HttpResponseMessage repeated = await Join(second, sale);
            Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
            Assert.Equal(2, verifier.Calls);
        }
        finally
        {
            if (firstQueue.HasValue) using (HttpResponseMessage _ = await first.DeleteAsync(
                $"/api/v1/waiting-room/{firstQueue}")) { }
            if (secondQueue.HasValue) using (HttpResponseMessage _ = await second.DeleteAsync(
                $"/api/v1/waiting-room/{secondQueue}")) { }
            await factory.ExecuteSqlAsync($"DELETE FROM event_sessions WHERE id = '{sale}';");
        }
    }

    private static async Task<HttpResponseMessage> Join(HttpClient client, Guid sale, string? token = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/waiting-room/join")
            { Content = JsonContent.Create(new { eventSessionId = sale }) };
        if (token is not null) request.Headers.Add("X-Turnstile-Token", token);
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> Read(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private HttpClient Client(WebApplicationFactory<Program> host, string subject)
    {
        HttpClient client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            factory.Token(subject, $"{subject}@example.test", ["Customer"]));
        return client;
    }

    private sealed class FakeVerifier : ITurnstileVerifier
    {
        public int Calls { get; private set; }
        public Task<bool> VerifyAsync(string token, string ip, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(token == "valid");
        }
    }
}
