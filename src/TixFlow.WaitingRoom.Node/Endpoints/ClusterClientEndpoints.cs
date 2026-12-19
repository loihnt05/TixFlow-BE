using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Protocol;
using TixFlow.WaitingRoom.Node.Cluster;
using TixFlow.WaitingRoom.Node.Contracts;

namespace TixFlow.WaitingRoom.Node.Endpoints;

/// <summary>
/// Maps Interface-facing cluster endpoints (<c>/cluster/*</c>) invoked by <c>TixFlow.Api</c>'s
/// sticky router and operational monitoring probes (Koopmans 2024, Sec. 4.1 &amp; 4.2).
/// </summary>
public static class ClusterClientEndpoints
{
    public static IEndpointRouteBuilder MapClusterClientEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/cluster")
            .AddEndpointFilter<ClusterSecretEndpointFilter>();

        group.MapPost("/join", (ClusterJoinRequestDto request, ClusterSessionManager sessions) =>
        {
            if (request.EventSessionId == Guid.Empty || string.IsNullOrWhiteSpace(request.Subject))
            {
                return Results.BadRequest(new { error = "INVALID_JOIN_REQUEST" });
            }

            var session = sessions.GetOrCreateSession(request.EventSessionId, request.DesiredUserCount);
            var response = session.HandleJoin(request.Subject, request.DesiredUserCount);
            return Results.Ok(response);
        });

        group.MapPost("/checkin", (ClusterCheckInRequestDto request, ClusterSessionManager sessions) =>
        {
            if (request.EventSessionId == Guid.Empty
                || string.IsNullOrWhiteSpace(request.SignedTicket)
                || string.IsNullOrWhiteSpace(request.Subject))
            {
                return Results.BadRequest(new { error = "INVALID_CHECKIN_REQUEST" });
            }

            var session = sessions.GetOrCreateSession(request.EventSessionId);
            var (response, error) = session.HandleCheckIn(request.SignedTicket, request.Subject);
            if (error != TokenVerificationError.None || response is null)
            {
                return MapTokenError(error);
            }

            return Results.Ok(response);
        });

        group.MapPost("/leave", (ClusterLeaveRequestDto request, ClusterSessionManager sessions) =>
        {
            if (request.EventSessionId == Guid.Empty
                || string.IsNullOrWhiteSpace(request.SignedTicket)
                || string.IsNullOrWhiteSpace(request.Subject))
            {
                return Results.BadRequest(new { error = "INVALID_LEAVE_REQUEST" });
            }

            var session = sessions.GetOrCreateSession(request.EventSessionId);
            var (response, tokenError, notEvicted) = session.HandleLeave(request.SignedTicket, request.Subject);
            if (tokenError != TokenVerificationError.None)
            {
                return MapTokenError(tokenError);
            }

            if (notEvicted || response is null)
            {
                return Results.Conflict(new { error = "TICKET_NOT_EVICTED" });
            }

            return Results.Ok(response);
        });

        group.MapPost("/abandon", (ClusterAbandonRequestDto request, ClusterSessionManager sessions) =>
        {
            if (request.EventSessionId == Guid.Empty
                || string.IsNullOrWhiteSpace(request.SignedTicket)
                || string.IsNullOrWhiteSpace(request.Subject))
            {
                return Results.BadRequest(new { error = "INVALID_ABANDON_REQUEST" });
            }

            if (!sessions.TryGetSession(request.EventSessionId, out var session) || session is null)
            {
                return Results.Ok(new ClusterAbandonResponseDto(Removed: false));
            }

            var (removed, error) = session.HandleAbandon(request.SignedTicket, request.Subject);
            return error != TokenVerificationError.None
                ? MapTokenError(error)
                : Results.Ok(new ClusterAbandonResponseDto(removed));
        });

        group.MapPost("/pass/refresh", (ClusterPassRefreshRequestDto request, ClusterSessionManager sessions) =>
        {
            if (request.EventSessionId == Guid.Empty
                || string.IsNullOrWhiteSpace(request.SignedPass)
                || string.IsNullOrWhiteSpace(request.Subject))
            {
                return Results.BadRequest(new { error = "INVALID_PASS_REFRESH_REQUEST" });
            }

            var session = sessions.GetOrCreateSession(request.EventSessionId);
            var (response, error) = session.HandlePassRefresh(request.SignedPass, request.Subject);
            return error != TokenVerificationError.None || response is null
                ? MapTokenError(error)
                : Results.Ok(response);
        });

        group.MapPost("/pass/release", (ClusterPassReleaseRequestDto request, ClusterSessionManager sessions) =>
        {
            if (request.EventSessionId == Guid.Empty || request.TicketId == Guid.Empty)
            {
                return Results.BadRequest(new { error = "INVALID_PASS_RELEASE_REQUEST" });
            }

            if (!sessions.TryGetSession(request.EventSessionId, out var session) || session is null)
            {
                return Results.Ok(new ClusterPassReleaseResponseDto(Released: false));
            }

            var released = session.HandlePassRelease(new TicketIdentifier(request.TicketId));
            return Results.Ok(new ClusterPassReleaseResponseDto(released));
        });

        group.MapPost("/sessions/{sessionId:guid}/policy", (Guid sessionId, ClusterPolicyUpdateRequestDto request, ClusterSessionManager sessions) =>
        {
            if (sessionId == Guid.Empty
                || request.DesiredUserCount < 0
                || request.FastPathSlotBudget is < 0
                || request.RefreshIntervalMs is < 100)
            {
                return Results.BadRequest(new { error = "INVALID_POLICY_UPDATE" });
            }

            var session = sessions.GetOrCreateSession(sessionId, request.DesiredUserCount);
            if (request.FastPathSlotBudget.HasValue
                || request.RefreshIntervalMs.HasValue
                || request.TrafficRegime.HasValue)
            {
                session.UpdateControlPolicy(
                    request.DesiredUserCount,
                    request.FastPathSlotBudget ?? 0,
                    request.RefreshIntervalMs,
                    request.TrafficRegime);
            }
            else
            {
                session.UpdateDesiredUserCount(request.DesiredUserCount);
            }

            return Results.Ok(session.GetStatusSnapshot());
        });

        group.MapGet("/sessions/{sessionId:guid}/status", (Guid sessionId, ClusterSessionManager sessions) =>
        {
            if (!sessions.TryGetSession(sessionId, out var session) || session is null)
            {
                return Results.NotFound(new { error = "SESSION_NOT_FOUND" });
            }

            return Results.Ok(session.GetStatusSnapshot());
        });

        group.MapGet("/status", (ClusterSessionManager sessions) => Results.Ok(sessions.GetNodeStatus()));

        return endpoints;
    }

    private static IResult MapTokenError(TokenVerificationError error)
    {
        var status = error == TokenVerificationError.Expired
            ? StatusCodes.Status410Gone
            : StatusCodes.Status401Unauthorized;

        return Results.Json(new { error = error.ToString() }, statusCode: status);
    }
}
