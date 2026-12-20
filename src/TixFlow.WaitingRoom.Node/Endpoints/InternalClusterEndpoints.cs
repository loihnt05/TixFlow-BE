using TixFlow.WaitingRoom.Core.Membership;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Node.Cluster;
using TixFlow.WaitingRoom.Node.Contracts;

namespace TixFlow.WaitingRoom.Node.Endpoints;

/// <summary>
/// Maps inter-node HTTP protocol endpoints for QPID, TAG, Simplified SWIM, Dynamic Membership,
/// and dynamic peer directory registration (Koopmans 2024, Sec. 4.3–4.7).
/// </summary>
public static class InternalClusterEndpoints
{
    public static IEndpointRouteBuilder MapInternalClusterEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/internal")
            .AddEndpointFilter<ClusterSecretEndpointFilter>();

        group.MapPost("/peers/register", (
            PeerRegisterRequestDto request,
            ClusterSessionManager sessions,
            IHttpClientFactory httpClientFactory,
            Microsoft.Extensions.Options.IOptions<Configuration.NodeRuntimeOptions> options,
            IHostApplicationLifetime lifetime) =>
        {
            if (request.NodeId == 0 || string.IsNullOrWhiteSpace(request.PublicUrl))
            {
                return Results.BadRequest(new { error = "INVALID_PEER_REGISTRATION" });
            }

            var response = sessions.RegisterPeer(new NodeId(request.NodeId), request.PublicUrl);

            // Propagate the full peer directory to all other existing peers so every node
            // converges to an identical KnownPeers map before any session is initialized.
            var snapshot = response.KnownPeers;
            var secret = options.Value.ClusterSecret;
            var selfId = sessions.SelfId.Value;
            var stopping = lifetime.ApplicationStopping;
            foreach (var (peerId, peerUrl) in snapshot)
            {
                if (peerId == selfId || peerId == request.NodeId)
                {
                    continue;
                }

                if (!Uri.TryCreate(peerUrl.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var baseUri))
                {
                    continue;
                }

                var syncUri = new Uri(baseUri, "internal/peers/sync");
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var client = httpClientFactory.CreateClient(HttpClusterDispatcher.HttpClientName);
                        using var msg = new HttpRequestMessage(HttpMethod.Post, syncUri)
                        {
                            Content = System.Net.Http.Json.JsonContent.Create(snapshot),
                        };
                        if (!string.IsNullOrEmpty(secret))
                        {
                            msg.Headers.Add(HttpClusterDispatcher.ClusterSecretHeader, secret);
                        }

                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                        cts.CancelAfter(TimeSpan.FromSeconds(2));
                        using var res = await client.SendAsync(msg, cts.Token);
                    }
                    catch
                    {
                        // Best-effort peer directory propagation; SWIM/TreeUpdate also carries endpoints.
                    }
                }, stopping);
            }

            return Results.Ok(response);
        });

        group.MapPost("/peers/sync", (Dictionary<uint, string>? peers, ClusterSessionManager sessions) =>
        {
            sessions.Peers.Merge(peers);
            return Results.NoContent();
        });

        group.MapPost("/qpid/update", (QpidUpdateDto dto, ClusterSessionManager sessions) =>
        {
            var session = sessions.GetOrCreateSession(dto.EventSessionId);
            session.HandleClusterMessage(dto.ToCore());
            return Results.NoContent();
        });

        group.MapPost("/qpid/find-root", (QpidFindRootDto dto, ClusterSessionManager sessions) =>
        {
            var session = sessions.GetOrCreateSession(dto.EventSessionId);
            session.HandleClusterMessage(dto.ToCore());
            return Results.NoContent();
        });

        group.MapPost("/qpid/delete-min", (QpidDeleteMinDto dto, ClusterSessionManager sessions) =>
        {
            var session = sessions.GetOrCreateSession(dto.EventSessionId);
            session.HandleClusterMessage(dto.ToCore());
            return Results.NoContent();
        });

        group.MapPost("/tag/aggregate-request", (TagAggregateRequestDto dto, ClusterSessionManager sessions) =>
        {
            var session = sessions.GetOrCreateSession(dto.EventSessionId);
            session.HandleClusterMessage(dto.ToCore());
            return Results.NoContent();
        });

        group.MapPost("/tag/aggregate-response", (TagAggregateResponseDto dto, ClusterSessionManager sessions) =>
        {
            var session = sessions.GetOrCreateSession(dto.EventSessionId);
            session.HandleClusterMessage(dto.ToCore());
            return Results.NoContent();
        });

        group.MapPost("/tag/disseminate", (TagDisseminationDto dto, ClusterSessionManager sessions) =>
        {
            var session = sessions.GetOrCreateSession(dto.EventSessionId);
            session.HandleClusterMessage(dto.ToCore());
            return Results.NoContent();
        });

        group.MapPost("/swim/ping", (SwimPingDto dto, ClusterSessionManager sessions) =>
        {
            var session = sessions.GetOrCreateSession(dto.EventSessionId);
            session.HandleClusterMessage(dto.ToCore());
            return Results.NoContent();
        });

        group.MapPost("/swim/ack", (SwimAckDto dto, ClusterSessionManager sessions) =>
        {
            var session = sessions.GetOrCreateSession(dto.EventSessionId);
            session.HandleClusterMessage(dto.ToCore());
            return Results.NoContent();
        });

        group.MapPost("/membership/join", (MembershipJoinDto dto, ClusterSessionManager sessions) =>
        {
            if (dto.JoiningNodeId == 0)
            {
                return Results.BadRequest(new { error = "INVALID_JOINING_NODE" });
            }

            var joiningId = new NodeId(dto.JoiningNodeId);
            if (!string.IsNullOrWhiteSpace(dto.JoiningNodeUrl))
            {
                sessions.Peers.RegisterOrUpdate(joiningId, dto.JoiningNodeUrl);
            }

            var session = sessions.GetOrCreateSession(dto.EventSessionId);
            session.HandleClusterMessage(new MembershipJoinRequestMessage(joiningId));
            return Results.NoContent();
        });

        group.MapPost("/membership/tree-update", (MembershipTreeUpdateDto dto, ClusterSessionManager sessions) =>
        {
            sessions.Peers.Merge(dto.PeerEndpoints);
            var session = sessions.GetOrCreateForTreeUpdate(dto.EventSessionId);
            var message = new MembershipTreeUpdateMessage(
                new NodeId(dto.SenderNodeId),
                dto.Tree.ToCore(),
                dto.ChangeKind,
                new NodeId(dto.ChangedNodeId));
            session.HandleClusterMessage(message);
            return Results.NoContent();
        });

        return endpoints;
    }
}
