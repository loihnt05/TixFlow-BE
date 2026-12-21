using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using TixFlow.Api.Performance;
using TixFlow.Domain.Events;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Events.PublicEventMapper;

namespace TixFlow.Api.Modules.Events;

public static partial class EventsModule
{
    private static readonly Expression<Func<Event, DateTimeOffset?>> NextSessionExpression = item => item.Sessions
        .Where(session => session.Status == SessionStatus.Scheduled
            || session.Status == SessionStatus.OnSale
            || session.Status == SessionStatus.SoldOut)
        .Select(session => (DateTimeOffset?)session.StartsAtUtc)
        .Min();

    public static IEndpointRouteBuilder MapEventsModule(this IEndpointRouteBuilder endpoints)
    {
        RouteGroupBuilder group = endpoints.MapGroup("/events").WithTags("Events");
        group.AddEndpointFilter(async (context, next) =>
        {
            var db = context.HttpContext.RequestServices.GetRequiredService<TixFlowDbContext>();
            var cache = context.HttpContext.RequestServices.GetRequiredService<CatalogCache>();
            object? result = await cache.GetAsync(context.HttpContext, db, () => next(context));
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await RefreshInventoryAsync(result, db, context.HttpContext.RequestAborted);
        });

        group.MapGet("/", GetEventsAsync)
            .WithSummary("List published events")
            .WithDescription("Returns a stable, paged public catalog. Draft, cancelled and completed events are never exposed.")
            .Produces<PublicEventPage>(StatusCodes.Status200OK)
            .ProducesValidationProblem(StatusCodes.Status400BadRequest);
        group.MapGet("/{identifier}", GetEventAsync)
            .WithSummary("Get a published event by slug or id")
            .Produces<PublicEventResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return endpoints;
    }

    private static async Task<IResult> GetEventsAsync(
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken,
        string? q = null,
        string? category = null,
        string? location = null,
        DateOnly? dateFrom = null,
        DateOnly? dateTo = null,
        string? status = null,
        string? sortBy = null,
        int page = 1,
        int limit = 12)
    {
        page = page <= 0 ? 1 : page;
        limit = limit <= 0 ? 12 : Math.Min(limit, 100);
        if (dateFrom.HasValue && dateTo.HasValue && dateTo < dateFrom)
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                [nameof(dateTo)] = ["dateTo must be on or after dateFrom."]
            });

        if (!string.IsNullOrWhiteSpace(status)
            && !status.Equals(nameof(EventStatus.Published), StringComparison.OrdinalIgnoreCase))
            return Results.Ok(new PublicEventPage([], 0, page, limit, 0));

        IQueryable<Event> query = ApplyFilters(
            dbContext.Events.AsNoTracking().Where(item => item.Status == EventStatus.Published),
            q, category, location, dateFrom, dateTo);

        int total = await query.CountAsync(cancellationToken);
        query = (sortBy?.ToLowerInvariant()) switch
        {
            "date_desc" => query.OrderByDescending(NextSessionExpression).ThenBy(item => item.Id),
            "newest" => query.OrderByDescending(item => item.CreatedAtUtc).ThenBy(item => item.Id),
            "name" => query.OrderBy(item => item.Name).ThenBy(item => item.Id),
            _ => query.OrderBy(NextSessionExpression).ThenBy(item => item.Id)
        };

        Event[] events = await WithPublicGraph(query)
            .Skip((page - 1) * limit)
            .Take(limit)
            .AsSplitQuery()
            .ToArrayAsync(cancellationToken);

        return Results.Ok(new PublicEventPage(
            events.Select(ToResponse).ToArray(), total, page, limit,
            total == 0 ? 0 : (int)Math.Ceiling(total / (double)limit)));
    }

    private static IQueryable<Event> ApplyFilters(
        IQueryable<Event> query,
        string? q,
        string? category,
        string? location,
        DateOnly? dateFrom,
        DateOnly? dateTo)
    {
        if (!string.IsNullOrWhiteSpace(q))
        {
            string pattern = $"%{q.Trim()}%";
            query = query.Where(item =>
                EF.Functions.ILike(item.Name, pattern)
                || EF.Functions.ILike(item.Description, pattern)
                || EF.Functions.ILike(item.Organizer.Name, pattern)
                || (item.Venue != null && EF.Functions.ILike(item.Venue.Name, pattern)));
        }

        if (!string.IsNullOrWhiteSpace(category))
            query = query.Where(item => EF.Functions.ILike(item.Category, category.Trim()));

        if (!string.IsNullOrWhiteSpace(location))
        {
            string pattern = $"%{location.Trim()}%";
            query = query.Where(item => item.Venue != null
                && (EF.Functions.ILike(item.Venue.City, pattern)
                    || EF.Functions.ILike(item.Venue.Name, pattern)
                    || EF.Functions.ILike(item.Venue.AddressLine, pattern)));
        }

        if (dateFrom.HasValue && dateTo.HasValue)
        {
            DateTimeOffset start = UtcStart(dateFrom.Value);
            DateTimeOffset endExclusive = UtcStart(dateTo.Value.AddDays(1));
            query = query.Where(item => item.Sessions.Any(session =>
                session.StartsAtUtc >= start && session.StartsAtUtc < endExclusive));
        }
        else if (dateFrom.HasValue)
        {
            DateTimeOffset start = UtcStart(dateFrom.Value);
            query = query.Where(item => item.Sessions.Any(session => session.StartsAtUtc >= start));
        }
        else if (dateTo.HasValue)
        {
            DateTimeOffset endExclusive = UtcStart(dateTo.Value.AddDays(1));
            query = query.Where(item => item.Sessions.Any(session => session.StartsAtUtc < endExclusive));
        }

        return query;
    }

    private static async Task<IResult> GetEventAsync(
        string identifier,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        IQueryable<Event> query = WithPublicSeats(WithPublicGraph(dbContext.Events.AsNoTracking()))
            .Where(item => item.Status == EventStatus.Published);

        Event? item = Guid.TryParse(identifier, out Guid id)
            ? await query.AsSplitQuery().SingleOrDefaultAsync(candidate => candidate.Id == id, cancellationToken)
            : await query.AsSplitQuery().SingleOrDefaultAsync(
                candidate => candidate.Slug == identifier.Trim().ToLower(), cancellationToken);

        return item is null
            ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "EVENT_NOT_FOUND",
                detail: "Published event was not found.",
                extensions: new Dictionary<string, object?> { ["code"] = "EVENT_NOT_FOUND" })
            : Results.Ok(ToResponse(item));
    }

    public sealed record PublicEventPage(
        PublicEventResponse[] Events, int Total, int Page, int Limit, int TotalPages);

    public sealed record PublicEventResponse(
        Guid Id, string Name, string Slug, string Description, string Category, string? ImageUrl,
        string Status, DateTimeOffset? SaleStartsAtUtc, DateTimeOffset? SaleEndsAtUtc,
        DateTimeOffset? PublishedAtUtc, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc,
        PublicOrganizerResponse Organizer, PublicVenueResponse? Venue, PublicSessionResponse[] Sessions);

    public sealed record PublicOrganizerResponse(
        Guid Id, string Name, string Slug, string Description, int EventCount,
        string? AvatarUrl = null, string? WebsiteUrl = null, bool IsVerified = false, int FollowerCount = 0);

    public sealed record PublicVenueResponse(
        Guid Id, string Name, string AddressLine, string? Ward, string? District,
        string City, string CountryCode, string TimeZone);

    public sealed record PublicSessionResponse(
        Guid Id, string Name, DateTimeOffset StartsAtUtc, DateTimeOffset EndsAtUtc,
        string Status, PublicTicketTypeResponse[] TicketTypes);

    public sealed record PublicTicketTypeResponse(
        Guid Id, string Name, string Description, decimal Price, string Currency,
        string InventoryMode, int TotalQuantity, int HeldQuantity, int SoldQuantity,
        int AvailableQuantity, long Version, DateTimeOffset UpdatedAtUtc, int MaxPerOrder,
        DateTimeOffset? SaleStartsAtUtc, DateTimeOffset? SaleEndsAtUtc, PublicSeatResponse[] Seats);

    public sealed record PublicSeatResponse(Guid Id, string Section, string RowLabel,
        string SeatNumber, bool IsAccessible, string Status);
}
