using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TixFlow.Api.Modules.WaitingRoom;
using TixFlow.Application.WaitingRoom;
using TixFlow.WaitingRoom.Node.Contracts;

namespace TixFlow.Api.Tests.Dvwr;

/// <summary>
/// Live multi-node HTTP integration tests spinning up 3 real Kestrel <c>TixFlow.WaitingRoom.Node</c>
/// hosts on localhost TCP ports connected through <see cref="DistributedWaitingRoomRouter"/>.
/// Verifies cluster secret auth, multi-node Join load distribution, live hot-kill failover
/// (SWIM detection + spanning-tree healing + transparent re-queue preserving signed JoinTimeMs),
/// and FIFO eviction fairness (DVWR-P6 exit gate).
/// </summary>
[Collection("DvwrLiveClusters")]
public sealed class DvwrLiveThreeNodeClusterTests
{
    private const string ClusterSecret = "dvwr-live-test-cluster-secret-2026";
    private const string SigningKey = "dvwr-live-test-hmac-key-at-least-32-bytes!";

    [Fact]
    public async Task LiveThreeNodeCluster_ClusterSecretAuthRejectsUnauthorizedAndValidSecretSucceeds()
    {
        await using var cluster = await LiveClusterFixture.StartAsync(nodeCount: 3);
        using var http = new HttpClient { BaseAddress = new Uri(cluster.NodeUrls[1]) };

        var noHeader = await http.GetAsync("/cluster/status");
        Assert.Equal(HttpStatusCode.Unauthorized, noHeader.StatusCode);

        using var wrongReq = new HttpRequestMessage(HttpMethod.Get, "/cluster/status");
        wrongReq.Headers.Add("X-Cluster-Secret", "wrong-secret");
        var wrongResp = await http.SendAsync(wrongReq);
        Assert.Equal(HttpStatusCode.Forbidden, wrongResp.StatusCode);

        using var validReq = new HttpRequestMessage(HttpMethod.Get, "/cluster/status");
        validReq.Headers.Add("X-Cluster-Secret", ClusterSecret);
        var validResp = await http.SendAsync(validReq);
        Assert.Equal(HttpStatusCode.OK, validResp.StatusCode);

        var status = await validResp.Content.ReadFromJsonAsync<NodeClusterStatusDto>();
        Assert.NotNull(status);
        Assert.Equal(1U, status!.NodeId);
        Assert.Equal(3, status.KnownPeers.Count);
    }

    [Fact]
    public async Task LiveThreeNodeCluster_InternalMetricsEndpointExposesPrometheusQpidSwimTagSeries()
    {
        await using var cluster = await LiveClusterFixture.StartAsync(nodeCount: 3, evictionIntervalMs: 200);
        var router = cluster.CreateRouter();
        var sessionId = Guid.NewGuid();

        await router.SyncPolicyAsync(sessionId, desiredUserCount: 10, CancellationToken.None);
        await router.JoinAsync(sessionId, "metrics-customer-1", desiredUserCount: 10, CancellationToken.None);
        await Task.Delay(150);

        using var http = new HttpClient { BaseAddress = new Uri(cluster.NodeUrls[1]) };
        var response = await http.GetAsync("/internal/metrics");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("text/plain", response.Content.Headers.ContentType?.MediaType, StringComparison.OrdinalIgnoreCase);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("tixflow_dvwr_node_known_peers{node_id=\"1\"} 3", body, StringComparison.Ordinal);
        Assert.Contains("tixflow_dvwr_node_active_sessions{node_id=\"1\"} 1", body, StringComparison.Ordinal);
        Assert.Contains($"tixflow_dvwr_node_tree_members{{node_id=\"1\",event_session_id=\"{sessionId:D}\"}}", body, StringComparison.Ordinal);
        Assert.Contains($"tixflow_dvwr_node_is_root{{node_id=\"1\",event_session_id=\"{sessionId:D}\"}}", body, StringComparison.Ordinal);
        Assert.Contains($"tixflow_dvwr_node_tree_iteration{{node_id=\"1\",event_session_id=\"{sessionId:D}\"}}", body, StringComparison.Ordinal);
        Assert.Contains($"tixflow_dvwr_node_desired_user_count{{node_id=\"1\",event_session_id=\"{sessionId:D}\"}}", body, StringComparison.Ordinal);
        Assert.Contains($"tixflow_dvwr_node_traffic_regime{{node_id=\"1\",event_session_id=\"{sessionId:D}\"}}", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveThreeNodeCluster_DistributesJoinsAndEvictsAcrossThreeNodesInFairOrder()
    {
        await using var cluster = await LiveClusterFixture.StartAsync(nodeCount: 3, evictionIntervalMs: 150);
        var router = cluster.CreateRouter();
        var sessionId = Guid.NewGuid();

        // Join 24 users spaced slightly apart with desiredUserCount=0 first so all queue across 3 nodes
        var users = new List<(string Subject, string Ticket, long JoinMs, uint NodeId)>();
        for (var i = 1; i <= 24; i++)
        {
            var subject = $"live-user-{i:D2}";
            var joined = await router.JoinAsync(sessionId, subject, desiredUserCount: 0, CancellationToken.None);
            Assert.NotNull(joined.SignedTicket);
            users.Add((subject, joined.SignedTicket!, joined.JoinTimeMs, joined.NodeId));
            await Task.Delay(5);
        }

        // Verify load spread across at least 2 (typically all 3) live nodes
        var distinctNodes = users.Select(u => u.NodeId).Distinct().Count();
        Assert.True(distinctNodes >= 2, $"Expected joins distributed across multiple live nodes, got {distinctNodes}.");

        // Open TAG eviction capacity across all 3 nodes and wait for all 24 users to obtain valid Passes
        await router.SyncPolicyAsync(sessionId, desiredUserCount: 30, CancellationToken.None);

        var observations = new List<QueueOrderObservation>();
        var remaining = users.ToDictionary(u => u.Subject, u => (u.Ticket, u.JoinMs));
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        long admitSeq = 0;

        while (remaining.Count > 0 && DateTimeOffset.UtcNow < deadline)
        {
            foreach (var subject in remaining.Keys.ToList())
            {
                var (ticket, joinMs) = remaining[subject];
                var (checkIn, err) = await router.CheckInAsync(ticket, sessionId, subject, autoExchangeForPass: true, CancellationToken.None);
                Assert.Equal(TixFlow.WaitingRoom.Core.Protocol.TokenVerificationError.None, err);
                Assert.NotNull(checkIn);

                if (checkIn!.AdmissionPass is not null)
                {
                    var verifiedPass = router.VerifyPass(checkIn.AdmissionPass, sessionId, subject);
                    Assert.True(verifiedPass.IsValid, $"Issued pass failed verification: {verifiedPass.Error}");
                    observations.Add(new QueueOrderObservation(subject, joinMs, verifiedPass.Value!.EvictionTimeMs * 1000 + (++admitSeq)));
                    remaining.Remove(subject);
                }
                else
                {
                    remaining[subject] = (checkIn.SignedTicket, joinMs);
                }
            }

            if (remaining.Count > 0)
            {
                await Task.Delay(100);
            }
        }

        Assert.Empty(remaining);
        Assert.Equal(24, observations.Count);
        var fairness = KendallTauFairness.Compute(observations, targetTau: 0.05);
        Assert.True(fairness.NormalizedTau <= 0.05, $"Live 3-node Kendall-Tau {fairness.NormalizedTau:E4} was unexpectedly high.");
    }

    [Fact]
    public async Task LiveThreeNodeCluster_KillOneNodeMidQueue_SwimHealsTreeAndFailoverRequeuesPreservingJoinTime()
    {
        await using var cluster = await LiveClusterFixture.StartAsync(
            nodeCount: 3,
            evictionIntervalMs: 150,
            swimPeriodMs: 120,
            swimTimeoutMs: 100);
        var router = cluster.CreateRouter();
        var sessionId = Guid.NewGuid();

        // Enqueue 18 users with desiredUserCount=0 so every node holds waiting tickets
        var tickets = new Dictionary<string, (string Ticket, long OriginalJoinMs, uint OriginalNodeId)>();
        for (var i = 1; i <= 18; i++)
        {
            var subject = $"failover-user-{i:D2}";
            var joined = await router.JoinAsync(sessionId, subject, desiredUserCount: 0, CancellationToken.None);
            Assert.NotNull(joined.SignedTicket);
            tickets[subject] = (joined.SignedTicket!, joined.JoinTimeMs, joined.NodeId);
            await Task.Delay(4);
        }

        // Pick a node that currently holds >= 1 queued ticket and HOT-KILL it!
        var victimNodeId = tickets.Values.Select(v => v.OriginalNodeId).First();
        var affectedSubjects = tickets
            .Where(kv => kv.Value.OriginalNodeId == victimNodeId)
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(affectedSubjects);

        await cluster.KillNodeAsync(victimNodeId);

        // Wait for SWIM over live HTTP to detect the dead node and heal the spanning tree to 2 surviving nodes
        var survivingIds = cluster.NodeUrls.Keys.Where(id => id != victimNodeId).OrderBy(id => id).ToArray();
        var healed = await cluster.WaitForClusterMembersAsync(survivingIds, sessionId, expectedMemberCount: 2, timeoutMs: 8_000);
        Assert.True(healed, "Surviving nodes must detect crashed peer via SWIM and converge to a 2-node spanning tree.");

        // Check in every affected user through DistributedWaitingRoomRouter -> must failover & re-queue keeping JoinTimeMs!
        var requeuedCount = 0;
        foreach (var subject in affectedSubjects)
        {
            var (signedTicket, originalJoinMs, _) = tickets[subject];
            var (checkIn, err) = await router.CheckInAsync(signedTicket, sessionId, subject, autoExchangeForPass: true, CancellationToken.None);
            Assert.Equal(TixFlow.WaitingRoom.Core.Protocol.TokenVerificationError.None, err);
            Assert.NotNull(checkIn);
            Assert.True(checkIn!.RequeuedOnFailover, $"User {subject} must be transparently requeued after node {victimNodeId} crashed.");
            Assert.NotEqual(victimNodeId, checkIn.NodeId);

            // Verify cryptographically signed JoinTimeMs was preserved!
            var verifiedNewTicket = router.VerifyTicket(checkIn.SignedTicket, sessionId, subject);
            Assert.True(verifiedNewTicket.IsValid);
            Assert.Equal(originalJoinMs, verifiedNewTicket.Value!.JoinTimeMs);

            tickets[subject] = (checkIn.SignedTicket, originalJoinMs, checkIn.NodeId);
            requeuedCount++;
        }

        Assert.Equal(affectedSubjects.Count, requeuedCount);

        // Open eviction capacity on the healed 2-node cluster -> ALL 18 users (including requeued ones!) must get valid Passes
        await router.SyncPolicyAsync(sessionId, desiredUserCount: 30, CancellationToken.None);

        var admitted = new HashSet<string>(StringComparer.Ordinal);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (admitted.Count < tickets.Count && DateTimeOffset.UtcNow < deadline)
        {
            foreach (var subject in tickets.Keys.Where(s => !admitted.Contains(s)).ToList())
            {
                var (signedTicket, originalJoinMs, _) = tickets[subject];
                var (checkIn, err) = await router.CheckInAsync(signedTicket, sessionId, subject, autoExchangeForPass: true, CancellationToken.None);
                Assert.Equal(TixFlow.WaitingRoom.Core.Protocol.TokenVerificationError.None, err);
                Assert.NotNull(checkIn);

                if (checkIn!.AdmissionPass is not null)
                {
                    var verifiedPass = router.VerifyPass(checkIn.AdmissionPass, sessionId, subject);
                    Assert.True(verifiedPass.IsValid);
                    Assert.Equal(originalJoinMs, verifiedPass.Value!.QueueJoinTimeMs);
                    admitted.Add(subject);
                }
                else
                {
                    tickets[subject] = (checkIn.SignedTicket, originalJoinMs, checkIn.NodeId);
                }
            }

            if (admitted.Count < tickets.Count)
            {
                await Task.Delay(100);
            }
        }

        Assert.Equal(tickets.Count, admitted.Count);
    }

    [Fact]
    public async Task SequentialBootstrap_WithoutPreseededPeers_GossipsFullPeerDirectoryToAllNodes()
    {
        var apps = new List<WebApplication>();
        var urls = new Dictionary<uint, string>();
        try
        {
            for (uint id = 1; id <= 4; id++)
            {
                var port = LiveClusterFixture.AllocateFreePort();
                var url = $"http://127.0.0.1:{port}";
                urls[id] = url;
                var bootstrapUrl = id == 1 ? null : urls[1];

                var app = DvwrNodeAppFactory.Create(
                    args: [],
                    configureOptions: opts =>
                    {
                        opts.NodeId = id;
                        opts.PublicUrl = url;
                        opts.BootstrapPeerUrl = bootstrapUrl;
                        opts.Peers = new Dictionary<uint, string>();
                        opts.ClusterSecret = ClusterSecret;
                        opts.ActiveSigningKeyId = "k1";
                        opts.SigningKeys = new Dictionary<string, string> { ["k1"] = SigningKey };
                        opts.AlignEvictionToWallClock = true;
                        opts.ClusterDispatcherWorkers = 8;
                    },
                    configureBuilder: b =>
                    {
                        b.WebHost.UseUrls(url);
                        b.Logging.ClearProviders();
                    });

                await app.StartAsync();
                apps.Add(app);
            }

            using var http = new HttpClient();
            http.DefaultRequestHeaders.Add("X-Cluster-Secret", ClusterSecret);

            var converged = false;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (DateTimeOffset.UtcNow < deadline)
            {
                var allKnowAllFour = true;
                foreach (var (nodeId, baseUrl) in urls)
                {
                    var status = await http.GetFromJsonAsync<NodeClusterStatusDto>($"{baseUrl}/cluster/status");
                    if (status is null || status.KnownPeers.Count < 4)
                    {
                        allKnowAllFour = false;
                        break;
                    }
                }

                if (allKnowAllFour)
                {
                    converged = true;
                    break;
                }

                await Task.Delay(100);
            }

            Assert.True(converged, "All 4 sequentially bootstrapped nodes must converge to KnowPeers.Count == 4 via /internal/peers/sync.");
        }
        finally
        {
            foreach (var app in apps)
            {
                try { await app.StopAsync(); } catch { }
                await app.DisposeAsync();
            }
        }
    }

    [Fact]
    public void NodeRuntimeOptions_ValidatesClusterDispatcherWorkersBounds()
    {
        var opts = new TixFlow.WaitingRoom.Node.Configuration.NodeRuntimeOptions
        {
            NodeId = 1,
            PublicUrl = "http://127.0.0.1:5201",
            ActiveSigningKeyId = "k1",
            SigningKeys = new Dictionary<string, string> { ["k1"] = SigningKey },
            ClusterDispatcherWorkers = 0,
        };
        Assert.False(opts.IsValid(out _));

        opts.ClusterDispatcherWorkers = 65;
        Assert.False(opts.IsValid(out _));

        opts.ClusterDispatcherWorkers = 12;
        Assert.True(opts.IsValid(out _));
    }

    internal sealed class LiveClusterFixture : IAsyncDisposable
    {
        private readonly Dictionary<uint, WebApplication> _apps = new();
        private readonly HashSet<uint> _killed = [];

        public Dictionary<uint, string> NodeUrls { get; } = new();

        public static async Task<LiveClusterFixture> StartAsync(
            int nodeCount,
            int evictionIntervalMs = 200,
            int swimPeriodMs = 200,
            int swimTimeoutMs = 120)
        {
            var fixture = new LiveClusterFixture();
            var ports = Enumerable.Range(0, nodeCount).Select(_ => AllocateFreePort()).ToArray();
            var peerMap = new Dictionary<uint, string>();

            for (var i = 0; i < nodeCount; i++)
            {
                var nodeId = (uint)(i + 1);
                var url = $"http://127.0.0.1:{ports[i]}";
                fixture.NodeUrls[nodeId] = url;
                peerMap[nodeId] = url;
            }

            for (var i = 0; i < nodeCount; i++)
            {
                var nodeId = (uint)(i + 1);
                var url = fixture.NodeUrls[nodeId];
                var bootstrapUrl = nodeId == 1 ? null : fixture.NodeUrls[1];

                var app = DvwrNodeAppFactory.Create(
                    args: [],
                    configureOptions: opts =>
                    {
                        opts.NodeId = nodeId;
                        opts.PublicUrl = url;
                        opts.BootstrapPeerUrl = bootstrapUrl;
                        opts.Peers = new Dictionary<uint, string>(peerMap);
                        opts.ClusterSecret = ClusterSecret;
                        opts.ActiveSigningKeyId = "k1";
                        opts.SigningKeys = new Dictionary<string, string> { ["k1"] = SigningKey };
                        opts.DefaultDesiredUserCount = 50;
                        opts.EvictionIntervalMs = evictionIntervalMs;
                        opts.FaultDetectionPeriodMs = swimPeriodMs;
                        opts.FaultDetectionTimeoutMs = swimTimeoutMs;
                        opts.CleanupIntervalMs = 500;
                        opts.TicketRefreshIntervalMs = 500;
                        opts.TicketExpiryMs = 30_000;
                        opts.PassExpiryMs = 60_000;
                        opts.HttpTimeoutMs = 250;
                    },
                    configureBuilder: b =>
                    {
                        b.WebHost.UseUrls(url);
                        b.Logging.ClearProviders();
                    });

                await app.StartAsync();
                fixture._apps[nodeId] = app;
            }

            // Wait briefly for bootstrap peer registrations to settle
            await Task.Delay(250);
            return fixture;
        }

        public DistributedWaitingRoomRouter CreateRouter()
        {
            var engineOpts = Options.Create(new WaitingRoomEngineOptions
            {
                Engine = WaitingRoomEngineMode.DistributedQpid,
                Distributed = new DistributedWaitingRoomOptions
                {
                    ClusterSecret = ClusterSecret,
                    ActiveSigningKeyId = "k1",
                    SigningKeys = new Dictionary<string, string> { ["k1"] = SigningKey },
                    Nodes = new Dictionary<uint, string>(NodeUrls),
                    RequestTimeoutMs = 500,
                    NodeFailureCooldownMs = 1_000,
                },
            });

            return new DistributedWaitingRoomRouter(
                new SimpleHttpClientFactory(),
                engineOpts,
                TimeProvider.System,
                LoggerFactory.Create(_ => { }).CreateLogger<DistributedWaitingRoomRouter>());
        }

        public async Task KillNodeAsync(uint nodeId)
        {
            if (_apps.TryGetValue(nodeId, out var app) && _killed.Add(nodeId))
            {
                await app.StopAsync();
                await app.DisposeAsync();
                _apps.Remove(nodeId);
            }
        }

        public async Task<bool> WaitForClusterMembersAsync(
            uint[] survivingIds,
            Guid sessionId,
            int expectedMemberCount,
            int timeoutMs)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(400) };
            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);

            while (DateTimeOffset.UtcNow < deadline)
            {
                var allMatch = true;
                foreach (var id in survivingIds)
                {
                    try
                    {
                        using var req = new HttpRequestMessage(
                            HttpMethod.Get,
                            $"{NodeUrls[id]}/cluster/sessions/{sessionId}/status");
                        req.Headers.Add("X-Cluster-Secret", ClusterSecret);
                        using var resp = await http.SendAsync(req);
                        if (!resp.IsSuccessStatusCode)
                        {
                            allMatch = false;
                            break;
                        }

                        var status = await resp.Content.ReadFromJsonAsync<SessionStatusDto>();
                        if (status is null
                            || !status.IsInitialized
                            || status.IsWaitingForParentElection
                            || status.Members.Length != expectedMemberCount)
                        {
                            allMatch = false;
                            break;
                        }
                    }
                    catch
                    {
                        allMatch = false;
                        break;
                    }
                }

                if (allMatch)
                {
                    return true;
                }

                await Task.Delay(100);
            }

            return false;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var app in _apps.Values.ToList())
            {
                try
                {
                    await app.StopAsync();
                    await app.DisposeAsync();
                }
                catch
                {
                    // Best-effort shutdown in test teardown
                }
            }

            _apps.Clear();
        }

        internal static int AllocateFreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
    }

    private sealed class SimpleHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(5) };

        public HttpClient CreateClient(string name) => _client;
    }
}
