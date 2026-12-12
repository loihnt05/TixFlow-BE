using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Identity;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Booking.BookingIdempotencySupport;

namespace TixFlow.Api.Modules.Booking;

internal static class HoldQueryService
{
    public static async Task<IResult> GetHoldAsync(
        Guid holdId,
        HttpContext context,
        TixFlowDbContext db,
        CancellationToken cancellationToken)
    {
        User user = CurrentUser(context);
        HoldDto? hold = await LoadAuthorizedHoldAsync(db, holdId, user, cancellationToken);
        if (hold is null)
        {
            return Problem(context, NotFound());
        }

        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new TixFlow.Api.Contracts.ApiResponse<HoldDto>(hold));
    }

    public static async Task<IResult> ListHoldsAsync(
        HttpContext context,
        TixFlowDbContext db,
        int page = 1,
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        User user = CurrentUser(context);
        page = Math.Max(1, page);
        limit = Math.Clamp(limit, 1, 100);

        IQueryable<Hold> query = db.Holds.AsNoTracking();
        if (user.Role != UserRole.Admin)
        {
            query = query.Where(item => item.UserId == user.Id);
        }

        int total = await query.CountAsync(cancellationToken);
        Guid[] ids = await query
            .OrderByDescending(item => item.CreatedAtUtc)
            .ThenBy(item => item.Id)
            .Skip((page - 1) * limit)
            .Take(limit)
            .Select(item => item.Id)
            .ToArrayAsync(cancellationToken);
        HoldDto[] data = await LoadHoldsAsync(db, ids, cancellationToken);

        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new
        {
            data,
            page = new
            {
                number = page,
                limit,
                total,
                totalPages = total == 0 ? 0 : (int)Math.Ceiling(total / (double)limit)
            }
        });
    }

    public static async Task<HoldDto?> LoadAuthorizedHoldAsync(
        TixFlowDbContext db,
        Guid holdId,
        User user,
        CancellationToken cancellationToken)
    {
        bool authorized = await db.Holds.AsNoTracking().AnyAsync(
            item => item.Id == holdId && (user.Role == UserRole.Admin || item.UserId == user.Id),
            cancellationToken);
        return authorized ? await LoadHoldAsync(db, holdId, cancellationToken) : null;
    }

    public static async Task<HoldDto> LoadHoldAsync(
        TixFlowDbContext db,
        Guid holdId,
        CancellationToken cancellationToken)
        => (await LoadHoldsAsync(db, [holdId], cancellationToken)).Single();

    public static async Task<HoldDto[]> LoadHoldsAsync(
        TixFlowDbContext db,
        Guid[] ids,
        CancellationToken cancellationToken)
    {
        Hold[] holds = await db.Holds
            .AsNoTracking()
            .Include(item => item.Items)
                .ThenInclude(item => item.TicketType)
            .Include(item => item.Items)
                .ThenInclude(item => item.SeatAllocations)
            .Where(item => ids.Contains(item.Id))
            .ToArrayAsync(cancellationToken);
        var orders = await db.Orders.AsNoTracking()
            .Where(item => ids.Contains(item.HoldId))
            .ToDictionaryAsync(item => item.HoldId, item => (Guid?)item.Id, cancellationToken);
        var byId = holds.ToDictionary(hold => hold.Id);
        return ids.Select(id => ToHoldDto(byId[id], orders.GetValueOrDefault(id))).ToArray();
    }

    private static HoldDto ToHoldDto(Hold hold, Guid? orderId)
    {
        HoldItemDto[] items = hold.Items
            .OrderBy(item => item.TicketTypeId)
            .Select(item => new HoldItemDto(
                item.Id,
                item.TicketTypeId,
                item.TicketType.InventoryMode,
                item.Quantity,
                item.UnitPrice,
                item.UnitPrice * item.Quantity,
                item.SeatAllocations
                    .Where(allocation => allocation.Status != SeatAllocationStatus.Released)
                    .OrderBy(allocation => allocation.SeatId)
                    .Select(allocation => allocation.SeatId)
                    .ToArray(),
                item.MaxPerOrderSnapshot))
            .ToArray();

        return new HoldDto(
            hold.Id,
            hold.EventSessionId,
            hold.Status,
            hold.Currency,
            hold.TotalAmount,
            hold.ExpiresAtUtc,
            hold.CreatedAtUtc,
            hold.UpdatedAtUtc,
            orderId,
            items,
            hold.Version);
    }
}
