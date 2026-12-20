using System.Net.Http.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using TixFlow.WaitingRoom.Core.Eviction;
using TixFlow.WaitingRoom.Core.Membership;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Qpid;
using TixFlow.WaitingRoom.Core.Runtime;
using TixFlow.WaitingRoom.Node.Configuration;
using TixFlow.WaitingRoom.Node.Contracts;

namespace TixFlow.WaitingRoom.Node.Cluster;

public sealed record OutboundClusterMessage(
    Guid EventSessionId,
    NodeId From,
    NodeId To,
    INodeMessage Message);

/// <summary>
/// Non-blocking asynchronous HTTP dispatcher for inter-node DVWR protocol messages
/// (QPID, TAG, SWIM, and Dynamic Membership). Decouples synchronous core state transitions
/// from network I/O via an in-memory channel drained by concurrent HTTP worker tasks.
/// </summary>
public sealed class HttpClusterDispatcher : BackgroundService
{
    public const string HttpClientName = "DvwrCluster";
    public const string ClusterSecretHeader = "X-Cluster-Secret";

    private readonly Channel<OutboundClusterMessage> _channel =
        Channel.CreateUnbounded<OutboundClusterMessage>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false,
        });

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly NodePeerDirectory _peers;
    private readonly NodeRuntimeOptions _options;
    private readonly ILogger<HttpClusterDispatcher> _logger;

    public HttpClusterDispatcher(
        IHttpClientFactory httpClientFactory,
        NodePeerDirectory peers,
        IOptions<NodeRuntimeOptions> options,
        ILogger<HttpClusterDispatcher> logger)
    {
        _httpClientFactory = httpClientFactory;
        _peers = peers;
        _options = options.Value;
        _logger = logger;
    }

    public INodeTransport CreateSessionTransport(EventSessionKey sessionId)
        => new SessionScopedTransport(sessionId.Value, this);

    public void Enqueue(Guid eventSessionId, NodeId from, NodeId to, INodeMessage message)
    {
        if (to == from)
        {
            return;
        }

        _channel.Writer.TryWrite(new OutboundClusterMessage(eventSessionId, from, to, message));
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workerCount = Math.Clamp(_options.ClusterDispatcherWorkers, 1, 64);
        var workers = new Task[workerCount];
        for (var i = 0; i < workerCount; i++)
        {
            workers[i] = RunWorkerAsync(stoppingToken);
        }

        return Task.WhenAll(workers);
    }

    private async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);

        await foreach (var envelope in _channel.Reader.ReadAllAsync(stoppingToken))
        {
            if (!_peers.TryGetUri(envelope.To, out var baseUri) || baseUri is null)
            {
                continue;
            }

            try
            {
                await SendEnvelopeAsync(client, baseUri, envelope, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException)
            {
                // Under the crash-stop model, unreachable peers are expected and detected by SWIM.
                _logger.LogDebug(
                    "Cluster send {MessageType} from {From} to {To} failed: {Reason}",
                    envelope.Message.GetType().Name,
                    envelope.From,
                    envelope.To,
                    ex.Message);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Unexpected error sending {MessageType} from {From} to {To}",
                    envelope.Message.GetType().Name,
                    envelope.From,
                    envelope.To);
            }
        }
    }

    private async Task SendEnvelopeAsync(
        HttpClient client,
        Uri baseUri,
        OutboundClusterMessage envelope,
        CancellationToken stoppingToken)
    {
        var (path, payload) = MapToWire(envelope);
        var targetUri = new Uri(baseUri, path);

        using var request = new HttpRequestMessage(HttpMethod.Post, targetUri)
        {
            Content = JsonContent.Create(payload, payload.GetType()),
        };

        if (!string.IsNullOrEmpty(_options.ClusterSecret))
        {
            request.Headers.Add(ClusterSecretHeader, _options.ClusterSecret);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeoutCts.CancelAfter(_options.HttpTimeoutMs);

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
        _ = response.StatusCode;
    }

    private (string Path, object Payload) MapToWire(OutboundClusterMessage envelope)
    {
        var sessionId = envelope.EventSessionId;
        return envelope.Message switch
        {
            QpidUpdateMessage msg => (
                "internal/qpid/update",
                new QpidUpdateDto(sessionId, msg.Sender.Value, QueueWeightDto.FromCore(msg.MinWeight), msg.SequenceNumber)),
            QpidFindRootMessage msg => (
                "internal/qpid/find-root",
                new QpidFindRootDto(sessionId, msg.Sender.Value, QueueWeightDto.FromCore(msg.SenderBranchWeight), msg.SequenceNumber, msg.TimestampMs)),
            QpidDeleteMinMessage msg => (
                "internal/qpid/delete-min",
                new QpidDeleteMinDto(sessionId, msg.Sender.Value, msg.RequiredSequence)),
            TagAggregateRequestMessage msg => (
                "internal/tag/aggregate-request",
                new TagAggregateRequestDto(sessionId, msg.Sender.Value, msg.Iteration, msg.InitiatorRoot.Value)),
            TagAggregateResponseMessage msg => (
                "internal/tag/aggregate-response",
                new TagAggregateResponseDto(
                    sessionId,
                    msg.Sender.Value,
                    msg.Iteration,
                    msg.Counts.ActiveOnSiteCount,
                    msg.Counts.WaitingQueueCount,
                    msg.Counts.UnclaimedEvictedCount,
                    JoinTimeHistogramDto.FromCore(msg.Histogram),
                    msg.Counts.DispatchedDeleteMins,
                    msg.Counts.CompletedDeleteMins)),
            TagDisseminationMessage msg => (
                "internal/tag/disseminate",
                new TagDisseminationDto(
                    sessionId,
                    msg.Sender.Value,
                    msg.Iteration,
                    msg.GlobalCounts.ActiveOnSiteCount,
                    msg.GlobalCounts.WaitingQueueCount,
                    msg.GlobalCounts.UnclaimedEvictedCount,
                    JoinTimeHistogramDto.FromCore(msg.GlobalHistogram),
                    msg.ObservedEvictionRatePerSecond,
                    msg.TotalFastPathSlots,
                    msg.FastPathSlotAllocations.ToDictionary(kv => kv.Key.Value, kv => kv.Value),
                    msg.EffectiveRefreshIntervalMs,
                    msg.TrafficRegime)),
            SwimPingMessage msg => (
                "internal/swim/ping",
                new SwimPingDto(sessionId, msg.Sender.Value, msg.ProbeId)),
            SwimAckMessage msg => (
                "internal/swim/ack",
                new SwimAckDto(sessionId, msg.Sender.Value, msg.ProbeId)),
            MembershipJoinRequestMessage msg => (
                "internal/membership/join",
                new MembershipJoinDto(sessionId, msg.JoiningNode.Value, _peers.SelfUri.ToString().TrimEnd('/'))),
            MembershipTreeUpdateMessage msg => (
                "internal/membership/tree-update",
                new MembershipTreeUpdateDto(
                    sessionId,
                    msg.Sender.Value,
                    SpanningTreeDto.FromCore(msg.Tree),
                    msg.ChangeKind,
                    msg.ChangedNode.Value,
                    _peers.SnapshotMap())),
            _ => throw new NotSupportedException($"Unsupported cluster message type '{envelope.Message.GetType().Name}'."),
        };
    }

    private sealed class SessionScopedTransport(Guid sessionId, HttpClusterDispatcher dispatcher) : INodeTransport
    {
        public void Send(NodeId from, NodeId to, INodeMessage message)
        {
            ArgumentNullException.ThrowIfNull(message);
            dispatcher.Enqueue(sessionId, from, to, message);
        }

        public void Broadcast(NodeId from, IReadOnlyCollection<NodeId> recipients, INodeMessage message)
        {
            ArgumentNullException.ThrowIfNull(recipients);
            ArgumentNullException.ThrowIfNull(message);

            foreach (var recipient in recipients)
            {
                if (recipient != from)
                {
                    dispatcher.Enqueue(sessionId, from, recipient, message);
                }
            }
        }
    }
}
