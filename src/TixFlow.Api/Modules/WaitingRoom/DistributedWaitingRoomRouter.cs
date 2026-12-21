using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Protocol;
using TixFlow.WaitingRoom.Core.Tokens;

namespace TixFlow.Api.Modules.WaitingRoom;

public sealed class DistributedClusterUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);

public sealed record DistributedJoinResult(
    uint NodeId,
    Guid QueueId,
    Guid EventSessionId,
    string Status,
    bool FastPathGranted,
    string? SignedTicket,
    string? SignedPass,
    int? PositionEstimate,
    long JoinTimeMs,
    long NextRefreshTimeMs,
    long ExpiresAtUnixMs,
    int? EstimatedWaitSeconds = null,
    TrafficRegime TrafficRegime = TrafficRegime.Normal);

public sealed record DistributedCheckInResult(
    uint NodeId,
    Guid QueueId,
    Guid EventSessionId,
    string Status,
    string SignedTicket,
    int? PositionEstimate,
    long NextRefreshTimeMs,
    long ExpiresAtUnixMs,
    bool CanLeave,
    bool RequeuedOnFailover,
    string? AdmissionPass,
    long? PassExpiresAtUnixMs,
    int? EstimatedWaitSeconds = null,
    TrafficRegime TrafficRegime = TrafficRegime.Normal);

public sealed record DistributedClusterSessionSnapshot(
    int QueueDepth,
    int ActiveOnSiteCount,
    int AvailableFastPathSlots,
    double ObservedEvictionRatePerSecond,
    int RespondingNodes);

public sealed record DistributedLeaveResult(
    uint NodeId,
    Guid TicketId,
    Guid EventSessionId,
    string SignedPass,
    long QueueJoinTimeMs,
    long EvictionTimeMs,
    long PassCreationTimeMs,
    long ExpiresAtUnixMs);

public interface IDistributedWaitingRoomRouter
{
    TokenVerificationResult<WaitingRoomTicket> VerifyTicket(
        string signedTicket,
        Guid? expectedEventSessionId,
        string expectedSubject);

    TokenVerificationResult<WaitingRoomPass> VerifyPass(
        string signedPass,
        Guid expectedEventSessionId,
        string expectedSubject);

    Task<DistributedJoinResult> JoinAsync(
        Guid eventSessionId,
        string subject,
        int desiredUserCount,
        CancellationToken ct);

    Task<(DistributedCheckInResult? Result, TokenVerificationError TokenError)> CheckInAsync(
        string signedTicket,
        Guid? expectedEventSessionId,
        string subject,
        bool autoExchangeForPass,
        CancellationToken ct);

    Task<(DistributedLeaveResult? Result, TokenVerificationError TokenError, bool NotEvicted)> LeaveAsync(
        string signedTicket,
        Guid eventSessionId,
        string subject,
        CancellationToken ct);

    Task<(bool Removed, TokenVerificationError TokenError)> AbandonAsync(
        string signedTicket,
        Guid? expectedEventSessionId,
        string subject,
        CancellationToken ct);

    Task ReleasePassAsync(Guid ticketId, Guid eventSessionId, uint? preferredNodeId, CancellationToken ct);

    Task SyncPolicyAsync(
        Guid eventSessionId,
        int desiredUserCount,
        CancellationToken ct,
        int fastPathSlotBudget = 0,
        int? refreshIntervalMs = null,
        TrafficRegime? trafficRegime = null);

    Task<DistributedClusterSessionSnapshot?> GetClusterSessionSnapshotAsync(
        Guid eventSessionId,
        CancellationToken ct);
}

/// <summary>
/// Interface-layer sticky router and failover coordinator connecting <c>TixFlow.Api</c>
/// to a multi-node <c>TixFlow.WaitingRoom.Node</c> cluster (Koopmans 2024, Sec. 4.1 &amp; 4.2).
/// Routes Joins to random healthy nodes, sticky-routes CheckIns to <c>ticket.NodeId</c>, and
/// transparently fails over to a healthy peer preserving the signed <c>JoinTimeMs</c> on node crash.
/// </summary>
public sealed class DistributedWaitingRoomRouter : IDistributedWaitingRoomRouter
{
    public const string HttpClientName = "DvwrNodes";
    private const string ClusterSecretHeader = "X-Cluster-Secret";

    private static readonly JsonSerializerOptions WireJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly DistributedWaitingRoomOptions _options;
    private readonly HmacTokenSigner _signer;
    private readonly TimeProvider _clock;
    private readonly ILogger<DistributedWaitingRoomRouter> _logger;
    private readonly Dictionary<uint, Uri> _nodes;
    private readonly ConcurrentDictionary<uint, long> _unhealthyUntilMs = new();

    public DistributedWaitingRoomRouter(
        IHttpClientFactory httpClientFactory,
        IOptions<WaitingRoomEngineOptions> engineOptions,
        TimeProvider clock,
        ILogger<DistributedWaitingRoomRouter> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = engineOptions.Value.Distributed;
        _clock = clock;
        _logger = logger;
        _signer = _options.CreateTokenSigner();
        _nodes = _options.Nodes.ToDictionary(
            kv => kv.Key,
            kv => new Uri(kv.Value.Trim().TrimEnd('/') + "/", UriKind.Absolute));
    }

    public TokenVerificationResult<WaitingRoomTicket> VerifyTicket(
        string signedTicket,
        Guid? expectedEventSessionId,
        string expectedSubject)
    {
        var nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        EventSessionKey? sessionKey = expectedEventSessionId.HasValue && expectedEventSessionId.Value != Guid.Empty
            ? new EventSessionKey(expectedEventSessionId.Value)
            : null;
        return _signer.VerifyTicket(signedTicket, nowMs, sessionKey, expectedSubject);
    }

    public TokenVerificationResult<WaitingRoomPass> VerifyPass(
        string signedPass,
        Guid expectedEventSessionId,
        string expectedSubject)
    {
        var nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        return _signer.VerifyPass(
            signedPass,
            nowMs,
            new EventSessionKey(expectedEventSessionId),
            expectedSubject);
    }

    public async Task<DistributedJoinResult> JoinAsync(
        Guid eventSessionId,
        string subject,
        int desiredUserCount,
        CancellationToken ct)
    {
        var payload = new NodeJoinWireRequest(eventSessionId, subject, desiredUserCount);
        var candidates = GetOrderedCandidates(preferredNodeId: null);
        Exception? lastFailure = null;

        foreach (var nodeId in candidates)
        {
            try
            {
                var response = await PostJsonAsync<NodeJoinWireRequest, NodeJoinWireResponse>(
                    nodeId, "cluster/join", payload, ct);
                if (response is not null)
                {
                    MarkHealthy(nodeId);
                    return new DistributedJoinResult(
                        response.NodeId,
                        response.QueueId,
                        response.EventSessionId,
                        response.Status,
                        response.FastPathGranted,
                        response.SignedTicket,
                        response.SignedPass,
                        response.PositionEstimate,
                        response.JoinTimeMs,
                        response.NextRefreshTimeMs,
                        response.ExpiresAtUnixMs,
                        response.EstimatedWaitSeconds,
                        response.TrafficRegime);
                }
            }
            catch (Exception ex) when (IsTransientNodeFailure(ex, ct))
            {
                MarkUnhealthy(nodeId);
                lastFailure = ex;
                _logger.LogWarning("DVWR Join failed on node {NodeId}, failing over: {Reason}", nodeId, ex.Message);
            }
        }

        throw new DistributedClusterUnavailableException("All DVWR waiting room nodes are unreachable.", lastFailure);
    }

    public async Task<(DistributedCheckInResult? Result, TokenVerificationError TokenError)> CheckInAsync(
        string signedTicket,
        Guid? expectedEventSessionId,
        string subject,
        bool autoExchangeForPass,
        CancellationToken ct)
    {
        var verified = VerifyTicket(signedTicket, expectedEventSessionId, subject);
        if (!verified.IsValid || verified.Value is null)
        {
            return (null, verified.Error);
        }

        var ticket = verified.Value;
        var sessionId = ticket.EventSessionId.Value;
        var payload = new NodeCheckInWireRequest(signedTicket, sessionId, subject);
        var candidates = GetOrderedCandidates(preferredNodeId: ticket.NodeId.Value);
        Exception? lastFailure = null;

        foreach (var nodeId in candidates)
        {
            try
            {
                var checkIn = await PostJsonAsync<NodeCheckInWireRequest, NodeCheckInWireResponse>(
                    nodeId, "cluster/checkin", payload, ct);
                if (checkIn is null)
                {
                    continue;
                }

                MarkHealthy(nodeId);

                string? admissionPass = null;
                long? passExpiry = null;
                var status = checkIn.Status;

                if (checkIn.CanLeave && autoExchangeForPass)
                {
                    var leave = await PostJsonAsync<NodeLeaveWireRequest, NodeLeaveWireResponse>(
                        nodeId,
                        "cluster/leave",
                        new NodeLeaveWireRequest(checkIn.SignedTicket, sessionId, subject),
                        ct);
                    if (leave is not null)
                    {
                        admissionPass = leave.SignedPass;
                        passExpiry = leave.ExpiresAtUnixMs;
                        status = "Admitted";
                    }
                }

                return (new DistributedCheckInResult(
                    checkIn.NodeId,
                    checkIn.QueueId,
                    checkIn.EventSessionId,
                    status,
                    checkIn.SignedTicket,
                    checkIn.PositionEstimate,
                    checkIn.NextRefreshTimeMs,
                    passExpiry ?? checkIn.ExpiresAtUnixMs,
                    checkIn.CanLeave,
                    checkIn.RequeuedOnFailover,
                    admissionPass,
                    passExpiry,
                    checkIn.EstimatedWaitSeconds,
                    checkIn.TrafficRegime), TokenVerificationError.None);
            }
            catch (Exception ex) when (IsTransientNodeFailure(ex, ct))
            {
                MarkUnhealthy(nodeId);
                lastFailure = ex;
                _logger.LogWarning(
                    "DVWR CheckIn failed on sticky node {NodeId} for ticket {TicketId}, attempting failover re-queue: {Reason}",
                    nodeId,
                    ticket.Identifier,
                    ex.Message);
            }
        }

        throw new DistributedClusterUnavailableException("All DVWR waiting room nodes failed CheckIn.", lastFailure);
    }

    public async Task<(DistributedLeaveResult? Result, TokenVerificationError TokenError, bool NotEvicted)> LeaveAsync(
        string signedTicket,
        Guid eventSessionId,
        string subject,
        CancellationToken ct)
    {
        var verified = VerifyTicket(signedTicket, eventSessionId, subject);
        if (!verified.IsValid || verified.Value is null)
        {
            return (null, verified.Error, false);
        }

        var ticket = verified.Value;
        var preferredNodeId = ticket.NodeId.Value;
        if (!_nodes.ContainsKey(preferredNodeId))
        {
            return (null, TokenVerificationError.None, true);
        }

        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            var uri = new Uri(_nodes[preferredNodeId], "cluster/leave");
            using var request = CreateJsonPost(uri, new NodeLeaveWireRequest(signedTicket, eventSessionId, subject));
            using var cts = CreateNodeTimeoutCts(ct);
            using var response = await client.SendAsync(request, cts.Token);

            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                return (null, TokenVerificationError.None, true);
            }

            if (response.StatusCode == HttpStatusCode.Gone)
            {
                return (null, TokenVerificationError.Expired, false);
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                return (null, TokenVerificationError.InvalidSignature, false);
            }

            response.EnsureSuccessStatusCode();
            var leave = await response.Content.ReadFromJsonAsync<NodeLeaveWireResponse>(WireJsonOptions, cts.Token);
            if (leave is null)
            {
                throw new DistributedClusterUnavailableException("Empty Leave response from DVWR node.");
            }

            MarkHealthy(preferredNodeId);
            return (new DistributedLeaveResult(
                leave.NodeId,
                leave.TicketId,
                leave.EventSessionId,
                leave.SignedPass,
                leave.QueueJoinTimeMs,
                leave.EvictionTimeMs,
                leave.PassCreationTimeMs,
                leave.ExpiresAtUnixMs), TokenVerificationError.None, false);
        }
        catch (Exception ex) when (IsTransientNodeFailure(ex, ct))
        {
            MarkUnhealthy(preferredNodeId);
            throw new DistributedClusterUnavailableException($"Sticky DVWR node {preferredNodeId} unavailable during Leave.", ex);
        }
    }

    public async Task<(bool Removed, TokenVerificationError TokenError)> AbandonAsync(
        string signedTicket,
        Guid? expectedEventSessionId,
        string subject,
        CancellationToken ct)
    {
        var verified = VerifyTicket(signedTicket, expectedEventSessionId, subject);
        if (!verified.IsValid || verified.Value is null)
        {
            return (false, verified.Error);
        }

        var ticket = verified.Value;
        var nodeId = ticket.NodeId.Value;
        if (!_nodes.ContainsKey(nodeId))
        {
            return (false, TokenVerificationError.None);
        }

        try
        {
            var result = await PostJsonAsync<NodeAbandonWireRequest, NodeAbandonWireResponse>(
                nodeId,
                "cluster/abandon",
                new NodeAbandonWireRequest(signedTicket, ticket.EventSessionId.Value, subject),
                ct);
            return (result?.Removed ?? false, TokenVerificationError.None);
        }
        catch (Exception ex) when (IsTransientNodeFailure(ex, ct))
        {
            MarkUnhealthy(nodeId);
            return (false, TokenVerificationError.None);
        }
    }

    public async Task ReleasePassAsync(Guid ticketId, Guid eventSessionId, uint? preferredNodeId, CancellationToken ct)
    {
        var payload = new NodePassReleaseWireRequest(ticketId, eventSessionId);
        var targets = preferredNodeId.HasValue && _nodes.ContainsKey(preferredNodeId.Value)
            ? new[] { preferredNodeId.Value }
            : _nodes.Keys.ToArray();

        foreach (var nodeId in targets)
        {
            try
            {
                var response = await PostJsonAsync<NodePassReleaseWireRequest, NodePassReleaseWireResponse>(
                    nodeId, "cluster/pass/release", payload, ct);
                if (response?.Released == true)
                {
                    return;
                }
            }
            catch (Exception ex) when (IsTransientNodeFailure(ex, ct))
            {
                MarkUnhealthy(nodeId);
            }
        }
    }

    public async Task SyncPolicyAsync(
        Guid eventSessionId,
        int desiredUserCount,
        CancellationToken ct,
        int fastPathSlotBudget = 0,
        int? refreshIntervalMs = null,
        TrafficRegime? trafficRegime = null)
    {
        var payload = new NodePolicyUpdateWireRequest(
            desiredUserCount,
            fastPathSlotBudget,
            refreshIntervalMs,
            trafficRegime);
        foreach (var nodeId in _nodes.Keys)
        {
            try
            {
                using var request = CreateJsonPost(
                    new Uri(_nodes[nodeId], $"cluster/sessions/{eventSessionId}/policy"),
                    payload);
                using var cts = CreateNodeTimeoutCts(ct);
                var client = _httpClientFactory.CreateClient(HttpClientName);
                using var response = await client.SendAsync(request, cts.Token);
                if (response.IsSuccessStatusCode)
                {
                    MarkHealthy(nodeId);
                }
            }
            catch (Exception ex) when (IsTransientNodeFailure(ex, ct))
            {
                MarkUnhealthy(nodeId);
            }
        }
    }

    public async Task<DistributedClusterSessionSnapshot?> GetClusterSessionSnapshotAsync(
        Guid eventSessionId,
        CancellationToken ct)
    {
        var totalQueue = 0;
        var totalActive = 0;
        var totalFastPath = 0;
        var observedRate = 0d;
        var responding = 0;
        int? globalQueue = null;
        int? globalActive = null;

        var client = _httpClientFactory.CreateClient(HttpClientName);
        foreach (var nodeId in _nodes.Keys)
        {
            try
            {
                var uri = new Uri(_nodes[nodeId], $"cluster/sessions/{eventSessionId}/status");
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                if (!string.IsNullOrEmpty(_options.ClusterSecret))
                {
                    request.Headers.Add(ClusterSecretHeader, _options.ClusterSecret);
                }

                using var cts = CreateNodeTimeoutCts(ct);
                using var response = await client.SendAsync(request, cts.Token);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    MarkHealthy(nodeId);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                var status = await response.Content.ReadFromJsonAsync<NodeSessionStatusWireResponse>(WireJsonOptions, cts.Token);
                if (status is null)
                {
                    continue;
                }

                MarkHealthy(nodeId);
                responding++;
                totalQueue += status.LocalQueueCount;
                totalActive += status.ActivePassCount;
                totalFastPath += status.AvailableFastPathSlots;
                observedRate = Math.Max(observedRate, status.ObservedEvictionRatePerSecond);
                if (status.GlobalWaitingEstimate.HasValue)
                {
                    globalQueue = status.GlobalWaitingEstimate.Value;
                }

                if (status.GlobalActiveEstimate.HasValue)
                {
                    globalActive = status.GlobalActiveEstimate.Value;
                }
            }
            catch (Exception ex) when (IsTransientNodeFailure(ex, ct))
            {
                MarkUnhealthy(nodeId);
            }
        }

        if (responding == 0)
        {
            return null;
        }

        return new DistributedClusterSessionSnapshot(
            QueueDepth: responding == _nodes.Count ? totalQueue : (globalQueue ?? totalQueue),
            ActiveOnSiteCount: responding == _nodes.Count ? totalActive : (globalActive ?? totalActive),
            AvailableFastPathSlots: totalFastPath,
            ObservedEvictionRatePerSecond: observedRate,
            RespondingNodes: responding);
    }

    private List<uint> GetOrderedCandidates(uint? preferredNodeId)
    {
        var nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var healthy = new List<uint>(_nodes.Count);
        var coolingDown = new List<uint>(_nodes.Count);

        foreach (var nodeId in _nodes.Keys)
        {
            if (preferredNodeId.HasValue && nodeId == preferredNodeId.Value)
            {
                continue;
            }

            if (_unhealthyUntilMs.TryGetValue(nodeId, out var untilMs) && untilMs > nowMs)
            {
                coolingDown.Add(nodeId);
            }
            else
            {
                healthy.Add(nodeId);
            }
        }

        ShuffleInPlace(healthy);
        ShuffleInPlace(coolingDown);

        var ordered = new List<uint>(_nodes.Count);
        if (preferredNodeId.HasValue && _nodes.ContainsKey(preferredNodeId.Value))
        {
            ordered.Add(preferredNodeId.Value);
        }

        ordered.AddRange(healthy);
        ordered.AddRange(coolingDown);
        return ordered;
    }

    private async Task<TResponse?> PostJsonAsync<TRequest, TResponse>(
        uint nodeId,
        string relativePath,
        TRequest payload,
        CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);
        var uri = new Uri(_nodes[nodeId], relativePath);
        using var request = CreateJsonPost(uri, payload);
        using var cts = CreateNodeTimeoutCts(ct);
        using var response = await client.SendAsync(request, cts.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TResponse>(WireJsonOptions, cts.Token);
    }

    private HttpRequestMessage CreateJsonPost<TRequest>(Uri uri, TRequest payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = JsonContent.Create(payload, options: WireJsonOptions),
        };
        if (!string.IsNullOrEmpty(_options.ClusterSecret))
        {
            request.Headers.Add(ClusterSecretHeader, _options.ClusterSecret);
        }

        return request;
    }

    private CancellationTokenSource CreateNodeTimeoutCts(CancellationToken callerToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(_options.RequestTimeoutMs);
        return cts;
    }

    private void MarkHealthy(uint nodeId) => _unhealthyUntilMs.TryRemove(nodeId, out _);

    private void MarkUnhealthy(uint nodeId)
    {
        var untilMs = _clock.GetUtcNow().ToUnixTimeMilliseconds() + _options.NodeFailureCooldownMs;
        _unhealthyUntilMs[nodeId] = untilMs;
    }

    private static bool IsTransientNodeFailure(Exception ex, CancellationToken callerToken)
        => ex is HttpRequestException or TimeoutException
           || (ex is TaskCanceledException && !callerToken.IsCancellationRequested);

    private static void ShuffleInPlace(List<uint> items)
    {
        for (var i = items.Count - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    private sealed record NodeJoinWireRequest(Guid EventSessionId, string Subject, int? DesiredUserCount);

    private sealed record NodeJoinWireResponse(
        uint NodeId,
        Guid QueueId,
        Guid EventSessionId,
        string Status,
        bool FastPathGranted,
        string? SignedTicket,
        string? SignedPass,
        int? PositionEstimate,
        long JoinTimeMs,
        long NextRefreshTimeMs,
        long ExpiresAtUnixMs,
        int? EstimatedWaitSeconds = null,
        TrafficRegime TrafficRegime = TrafficRegime.Normal);

    private sealed record NodeCheckInWireRequest(string SignedTicket, Guid EventSessionId, string Subject);

    private sealed record NodeCheckInWireResponse(
        uint NodeId,
        Guid QueueId,
        Guid EventSessionId,
        string Status,
        string SignedTicket,
        int? PositionEstimate,
        long NextRefreshTimeMs,
        long ExpiresAtUnixMs,
        bool CanLeave,
        bool RequeuedOnFailover,
        int? EstimatedWaitSeconds = null,
        TrafficRegime TrafficRegime = TrafficRegime.Normal);

    private sealed record NodeLeaveWireRequest(string SignedTicket, Guid EventSessionId, string Subject);

    private sealed record NodeLeaveWireResponse(
        uint NodeId,
        Guid TicketId,
        Guid EventSessionId,
        string SignedPass,
        long QueueJoinTimeMs,
        long EvictionTimeMs,
        long PassCreationTimeMs,
        long ExpiresAtUnixMs);

    private sealed record NodeAbandonWireRequest(string SignedTicket, Guid EventSessionId, string Subject);

    private sealed record NodeAbandonWireResponse(bool Removed);

    private sealed record NodePassReleaseWireRequest(Guid TicketId, Guid EventSessionId);

    private sealed record NodePassReleaseWireResponse(bool Released);

    private sealed record NodePolicyUpdateWireRequest(
        int DesiredUserCount,
        int? FastPathSlotBudget = null,
        int? RefreshIntervalMs = null,
        TrafficRegime? TrafficRegime = null);

    private sealed record NodeSessionStatusWireResponse(
        int LocalQueueCount,
        int ActivePassCount,
        int AvailableFastPathSlots = 0,
        double ObservedEvictionRatePerSecond = 0d,
        int? GlobalWaitingEstimate = null,
        int? GlobalActiveEstimate = null);
}
