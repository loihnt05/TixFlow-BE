using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using TixFlow.WaitingRoom.Node.Configuration;
using TixFlow.WaitingRoom.Node.Contracts;

namespace TixFlow.WaitingRoom.Node.Cluster;

/// <summary>
/// Registers this node with <see cref="NodeRuntimeOptions.BootstrapPeerUrl"/> upon startup
/// so it discovers existing cluster peers and dynamically joins all active session spanning trees
/// (Koopmans 2024, Sec. 4.4).
/// </summary>
public sealed class NodeBootstrapHostedService : BackgroundService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ClusterSessionManager _sessions;
    private readonly NodeRuntimeOptions _options;
    private readonly ILogger<NodeBootstrapHostedService> _logger;

    public NodeBootstrapHostedService(
        IHttpClientFactory httpClientFactory,
        ClusterSessionManager sessions,
        IOptions<NodeRuntimeOptions> options,
        ILogger<NodeBootstrapHostedService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _sessions = sessions;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(_options.BootstrapPeerUrl))
        {
            return;
        }

        var bootstrapBase = new Uri(_options.BootstrapPeerUrl.Trim().TrimEnd('/') + "/", UriKind.Absolute);
        var registerUri = new Uri(bootstrapBase, "internal/peers/register");
        var client = _httpClientFactory.CreateClient(HttpClusterDispatcher.HttpClientName);

        for (var attempt = 1; attempt <= 20 && !stoppingToken.IsCancellationRequested; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, registerUri)
                {
                    Content = JsonContent.Create(new PeerRegisterRequestDto(
                        _options.NodeId,
                        _sessions.Peers.SelfUri.ToString().TrimEnd('/'))),
                };

                if (!string.IsNullOrEmpty(_options.ClusterSecret))
                {
                    request.Headers.Add(HttpClusterDispatcher.ClusterSecretHeader, _options.ClusterSecret);
                }

                using var response = await client.SendAsync(request, stoppingToken);
                if (response.IsSuccessStatusCode)
                {
                    var payload = await response.Content.ReadFromJsonAsync<PeerRegisterResponseDto>(stoppingToken);
                    if (payload is not null)
                    {
                        _sessions.ApplyBootstrapResponse(payload);
                        _logger.LogInformation(
                            "Node {NodeId} joined DVWR cluster via {BootstrapUrl} (knownPeers={PeerCount}, activeSessions={SessionCount})",
                            _options.NodeId,
                            _options.BootstrapPeerUrl,
                            payload.KnownPeers.Count,
                            payload.ActiveSessionIds.Length);
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException)
            {
                _logger.LogDebug(
                    "Bootstrap registration attempt {Attempt} to {BootstrapUrl} failed: {Reason}",
                    attempt,
                    _options.BootstrapPeerUrl,
                    ex.Message);
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(1000, attempt * 100)), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
