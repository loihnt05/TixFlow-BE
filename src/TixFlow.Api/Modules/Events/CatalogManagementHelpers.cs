using Microsoft.EntityFrameworkCore;
using Npgsql;
using TixFlow.Api.Authentication;
using TixFlow.Domain.Events;
using TixFlow.Domain.Identity;
using TixFlow.Domain.Orders;
using TixFlow.Infrastructure.Persistence;

namespace TixFlow.Api.Modules.Events;

internal static class CatalogManagementHelpers
{
    public static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
    public const string VietnamTimeZoneId = "Asia/Ho_Chi_Minh";

    public static async Task<Guid?> ResolveScopedEventFilterAsync(
        Guid? eventId,
        string? eventSlug,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        if (eventId.HasValue)
        {
            return await Scope(dbContext.Events.AsNoTracking(), context)
                .Where(item => item.Id == eventId.Value)
                .Select(item => (Guid?)item.Id)
                .SingleOrDefaultAsync(cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(eventSlug))
        {
            string normalizedSlug = eventSlug.Trim().ToLowerInvariant();
            if (Guid.TryParse(normalizedSlug, out Guid parsedGuid))
            {
                return await Scope(dbContext.Events.AsNoTracking(), context)
                    .Where(item => item.Id == parsedGuid)
                    .Select(item => (Guid?)item.Id)
                    .SingleOrDefaultAsync(cancellationToken);
            }

            return await Scope(dbContext.Events.AsNoTracking(), context)
                .Where(item => item.Slug == normalizedSlug)
                .Select(item => (Guid?)item.Id)
                .SingleOrDefaultAsync(cancellationToken);
        }

        return null;
    }

    public static IQueryable<Event> ManagedEvents(TixFlowDbContext dbContext) => dbContext.Events.AsNoTracking()
        .Include(item => item.Organizer).Include(item => item.Venue)
        .Include(item => item.Sessions).ThenInclude(session => session.TicketTypes)
            .ThenInclude(ticket => ticket.Inventory)
        .AsSplitQuery();

    public static IQueryable<Event> Scope(IQueryable<Event> query, HttpContext context) =>
        IsAdmin(context) ? query : query.Where(item => item.Organizer.OwnerUserId == CurrentUser(context).Id);

    public static IQueryable<Venue> Scope(IQueryable<Venue> query, HttpContext context) =>
        IsAdmin(context) ? query : query.Where(item => item.Organizer.OwnerUserId == CurrentUser(context).Id);

    public static IQueryable<EventSession> ScopeSessions(IQueryable<EventSession> query, HttpContext context) =>
        IsAdmin(context) ? query : query.Where(item => item.Event.Organizer.OwnerUserId == CurrentUser(context).Id);

    public static IQueryable<Order> ScopeOrders(IQueryable<Order> query, HttpContext context) =>
        IsAdmin(context) ? query : query.Where(item => item.EventSession.Event.Organizer.OwnerUserId == CurrentUser(context).Id);

    public static IQueryable<Ticket> ScopeTickets(IQueryable<Ticket> query, HttpContext context) =>
        IsAdmin(context) ? query : query.Where(item => item.EventSession.Event.Organizer.OwnerUserId == CurrentUser(context).Id);

    public static async Task<Guid?> ResolveOrganizerIdAsync(
        Guid? requestedId,
        HttpContext context,
        TixFlowDbContext dbContext,
        CancellationToken cancellationToken)
    {
        if (IsAdmin(context))
            return requestedId.HasValue && await dbContext.Organizers.AnyAsync(item => item.Id == requestedId, cancellationToken)
                ? requestedId : null;
        Guid userId = CurrentUser(context).Id;
        return await dbContext.Organizers.Where(item => item.OwnerUserId == userId)
            .Select(item => (Guid?)item.Id).SingleOrDefaultAsync(cancellationToken);
    }

    public static User CurrentUser(HttpContext context) =>
        (User)context.Items[LocalUserMiddleware.UserKey]!;

    public static bool IsAdmin(HttpContext context) => CurrentUser(context).Role == UserRole.Admin;

    public static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    public static IResult VersionConflict(long currentVersion) => Results.Problem(
        statusCode: StatusCodes.Status409Conflict,
        title: "Version conflict",
        detail: $"The current resource version is {currentVersion}.",
        extensions: new Dictionary<string, object?> { ["code"] = "VERSION_CONFLICT", ["currentVersion"] = currentVersion });

    public static IResult BadRequest(string code, string detail) => Problem(StatusCodes.Status400BadRequest, code, detail);
    public static IResult NotFound(string code, string detail) => Problem(StatusCodes.Status404NotFound, code, detail);
    public static IResult Conflict(string code, string detail) => Problem(StatusCodes.Status409Conflict, code, detail);

    public static IResult Problem(int status, string code, string detail) => Results.Problem(
        statusCode: status, title: code.Replace('_', ' '), detail: detail,
        extensions: new Dictionary<string, object?> { ["code"] = code });
}
