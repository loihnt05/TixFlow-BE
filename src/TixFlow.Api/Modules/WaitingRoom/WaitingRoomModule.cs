using StackExchange.Redis;
using static TixFlow.Api.Modules.WaitingRoom.WaitingRoomHttpHelpers;

namespace TixFlow.Api.Modules.WaitingRoom;

public static class WaitingRoomModule
{
    public static IEndpointRouteBuilder MapWaitingRoomModule(this IEndpointRouteBuilder endpoints)
    {
        RouteGroupBuilder group = endpoints.MapGroup("/waiting-room")
            .WithTags("Waiting Room")
            .RequireAuthorization("Customer");

        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (Exception exception) when (exception is RedisException or TimeoutException or DistributedClusterUnavailableException)
            {
                context.HttpContext.Response.Headers.RetryAfter = "3";
                return Problem(503, "WAITING_ROOM_UNAVAILABLE", true);
            }
        });

        group.MapPost("/join", WaitingRoomJoinHandler.JoinAsync)
            .WithSummary("Join or resume the queue for an event session")
            .Produces<WaitingRoomResponse<WaitingRoomJoinData>>(200)
            .Produces<WaitingRoomProblem>(400, "application/problem+json")
            .Produces<WaitingRoomProblem>(404, "application/problem+json")
            .Produces<WaitingRoomProblem>(409, "application/problem+json")
            .Produces<WaitingRoomProblem>(403, "application/problem+json")
            .Produces<WaitingRoomProblem>(429, "application/problem+json")
            .Produces<WaitingRoomProblem>(503, "application/problem+json");

        group.MapGet("/status", WaitingRoomStatusHandlers.StatusAsync)
            .WithSummary("Read the current queue state and admission token")
            .Produces<WaitingRoomResponse<WaitingRoomStatusData>>(200)
            .Produces<WaitingRoomProblem>(400, "application/problem+json")
            .Produces<WaitingRoomProblem>(404, "application/problem+json")
            .Produces<WaitingRoomProblem>(429, "application/problem+json")
            .Produces<WaitingRoomProblem>(503, "application/problem+json");

        group.MapPost("/leave", WaitingRoomStatusHandlers.LeaveAsync)
            .WithSummary("Exchange an evicted distributed waiting room ticket for a signed admission pass")
            .Produces<WaitingRoomResponse<WaitingRoomLeaveData>>(200)
            .Produces<WaitingRoomProblem>(400, "application/problem+json")
            .Produces<WaitingRoomProblem>(401, "application/problem+json")
            .Produces<WaitingRoomProblem>(409, "application/problem+json")
            .Produces<WaitingRoomProblem>(503, "application/problem+json");

        group.MapDelete("/{queueId:guid}", WaitingRoomStatusHandlers.AbandonAsync)
            .WithSummary("Leave the queue")
            .Produces(204)
            .Produces<WaitingRoomProblem>(400, "application/problem+json")
            .Produces<WaitingRoomProblem>(404, "application/problem+json")
            .Produces<WaitingRoomProblem>(503, "application/problem+json");

        group.MapPost("/active/{holdId:guid}/heartbeat", WaitingRoomStatusHandlers.HeartbeatAsync)
            .WithSummary("Check an active booking slot without extending its Hold deadline")
            .Produces(200)
            .Produces<WaitingRoomProblem>(404, "application/problem+json")
            .Produces<WaitingRoomProblem>(409, "application/problem+json")
            .Produces<WaitingRoomProblem>(503, "application/problem+json");

        return endpoints;
    }
}
