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

        group.MapPost("/peers/register", (PeerRegisterRequestDto request, ClusterSessionManager sessions) =>
        {
            if (request.NodeId == 0 || string.IsNullOrWhiteSpace(request.PublicUrl))
            {
                return Results.BadRequest(new { error = "INVALID_PEER_REGISTRATION" });
            }

            var response = sessions.RegisterPeer(new NodeId(request.NodeId), request.PublicUrl);
            return Results.Ok(response);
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
