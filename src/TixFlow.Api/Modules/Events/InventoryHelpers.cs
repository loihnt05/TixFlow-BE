using Microsoft.EntityFrameworkCore;
using Npgsql;
using TixFlow.Api.Authentication;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Events;
using TixFlow.Domain.Identity;
using TixFlow.Infrastructure.Persistence;

namespace TixFlow.Api.Modules.Events;

internal static class InventoryHelpers
{
    public static IQueryable<TicketType> ManagedTicketTypes(TixFlowDbContext dbContext) =>
        dbContext.TicketTypes.AsNoTracking().Include(item => item.Inventory)
            .Include(item => item.Seats).ThenInclude(seat => seat.Allocations);

    public static IQueryable<EventSession> PublicSessions(TixFlowDbContext dbContext) =>
        dbContext.EventSessions.AsNoTracking()
            .Include(item => item.TicketTypes).ThenInclude(item => item.Inventory)
            .Include(item => item.TicketTypes).ThenInclude(item => item.Seats).ThenInclude(item => item.Allocations)
            .Where(item => item.Event.Status == EventStatus.Published
                && item.Status != SessionStatus.Cancelled && item.Status != SessionStatus.Completed)
            .AsSplitQuery();

    public static IQueryable<TicketType> PublicTicketTypes(TixFlowDbContext dbContext) =>
        dbContext.TicketTypes.AsNoTracking().Include(item => item.Inventory)
            .Include(item => item.Seats).ThenInclude(seat => seat.Allocations)
            .Where(item => item.EventSession.Event.Status == EventStatus.Published
                && item.EventSession.Status != SessionStatus.Cancelled
                && item.EventSession.Status != SessionStatus.Completed)
            .AsSplitQuery();

    public static IQueryable<EventSession> ScopedSessions(IQueryable<EventSession> query, HttpContext context) =>
        IsAdmin(context) ? query : query.Where(item => item.Event.Organizer.OwnerUserId == CurrentUser(context).Id);

    public static IQueryable<TicketType> ScopedTicketTypes(IQueryable<TicketType> query, HttpContext context) =>
        IsAdmin(context) ? query : query.Where(item => item.EventSession.Event.Organizer.OwnerUserId == CurrentUser(context).Id);

    public static IQueryable<Seat> ScopedSeats(IQueryable<Seat> query, HttpContext context) =>
        IsAdmin(context) ? query : query.Where(item => item.EventSession.Event.Organizer.OwnerUserId == CurrentUser(context).Id);

    public static User CurrentUser(HttpContext context) => (User)context.Items[LocalUserMiddleware.UserKey]!;

    public static bool IsAdmin(HttpContext context) => CurrentUser(context).Role == UserRole.Admin;

    public static ManagedTicketTypeResponse ToManagedResponse(TicketType item) => new(
        item.Id, item.EventSessionId, item.Name, item.Code, item.Description, item.Price, item.Currency,
        item.InventoryMode.ToString(), item.Capacity, item.MaxPerOrder, item.SaleStartsAtUtc,
        item.SaleEndsAtUtc, item.Version, item.CreatedAtUtc, item.UpdatedAtUtc,
        ToInventoryResponse(item.Inventory), item.Seats.OrderBy(seat => seat.Section)
            .ThenBy(seat => seat.RowLabel).ThenBy(seat => seat.SeatNumber).Select(ToSeatResponse).ToArray());

    public static InventoryResponse ToInventoryResponse(TicketInventory item) => new(
        item.Id, item.TotalQuantity, item.HeldQuantity, item.SoldQuantity, item.AvailableQuantity,
        item.Version, item.UpdatedAtUtc);

    public static SeatResponse ToSeatResponse(Seat item) => new(item.Id, item.EventSessionId, item.TicketTypeId,
        item.Section, item.RowLabel, item.SeatNumber, item.IsAccessible, item.IsActive,
        SeatStatus(item), item.CreatedAtUtc);

    public static SeatResponse ToPublicSeatResponse(Seat item) => ToSeatResponse(item);

    public static SeatMapResponse ToSeatMapResponse(TicketType item, bool includeInactive) => new(
        item.Id, item.Version, item.Capacity, item.Inventory.Version, item.Inventory.UpdatedAtUtc,
        item.Seats.Where(seat => includeInactive || seat.IsActive).OrderBy(seat => seat.Section)
            .ThenBy(seat => seat.RowLabel).ThenBy(seat => seat.SeatNumber).Select(ToSeatResponse).ToArray());

    public static TicketAvailabilityResponse ToAvailabilityResponse(TicketType item, DateTimeOffset snapshotAt) => new(
        item.Id, item.EventSessionId, item.Name, item.Code, item.Description, item.Price, item.Currency,
        item.InventoryMode.ToString(), item.Capacity, item.MaxPerOrder, item.SaleStartsAtUtc,
        item.SaleEndsAtUtc, item.Inventory.TotalQuantity, item.Inventory.HeldQuantity,
        item.Inventory.SoldQuantity, item.Inventory.AvailableQuantity, item.Inventory.Version,
        item.Inventory.UpdatedAtUtc, snapshotAt,
        item.InventoryMode == InventoryMode.ReservedSeating
            ? item.Seats.Where(seat => seat.IsActive).OrderBy(seat => seat.Section)
                .ThenBy(seat => seat.RowLabel).ThenBy(seat => seat.SeatNumber)
                .Select(ToPublicSeatResponse).ToArray()
            : []);

    public static string SeatStatus(Seat seat)
    {
        if (!seat.IsActive) return "Unavailable";
        if (seat.Allocations.Any(allocation => allocation.Status == SeatAllocationStatus.Sold)) return "Sold";
        if (seat.Allocations.Any(allocation => allocation.Status == SeatAllocationStatus.Held)) return "Held";
        return "Available";
    }

    public static bool IsActiveAllocation(SeatAllocation allocation) =>
        allocation.Status is SeatAllocationStatus.Held or SeatAllocationStatus.Sold;

    public static IResult? ValidateTicketTypeRequest(TicketTypeRequest request, SeatRequest[] seats)
    {
        if (request.Capacity <= 0) return BadRequest("INVALID_CAPACITY", "Capacity must be greater than zero.");
        if (request.InventoryMode == InventoryMode.GeneralAdmission && seats.Length > 0)
            return BadRequest("INVALID_SEAT_MAP", "General admission ticket types cannot contain seats.");
        if (request.InventoryMode == InventoryMode.ReservedSeating)
        {
            IResult? validation = ValidateSeatMap(seats);
            if (validation is not null) return validation;
            if (seats.Count(seat => seat.IsActive) != request.Capacity)
                return BadRequest("CAPACITY_SEAT_MISMATCH", "Reserved capacity must equal the number of active seats.");
        }
        return null;
    }

    public static IResult? ValidateSeatMap(IReadOnlyCollection<SeatRequest> seats)
    {
        if (seats.Count == 0) return BadRequest("EMPTY_SEAT_MAP", "A reserved ticket type needs at least one seat.");
        if (seats.Any(seat => string.IsNullOrWhiteSpace(seat.Section)
                || string.IsNullOrWhiteSpace(seat.RowLabel)
                || string.IsNullOrWhiteSpace(seat.SeatNumber)))
            return BadRequest("INVALID_SEAT", "Section, row and seat number are required.");
        string[] codes = seats.Select(seat => $"{seat.Section.Trim().ToUpperInvariant()}|{seat.RowLabel.Trim().ToUpperInvariant()}|{seat.SeatNumber.Trim().ToUpperInvariant()}").ToArray();
        if (codes.Distinct(StringComparer.Ordinal).Count() != codes.Length)
            return Conflict("SEAT_CODE_CONFLICT", "Seat codes must be unique within a session.");
        return null;
    }

    public static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    public static IResult VersionConflict(long currentVersion) => Results.Problem(
        statusCode: StatusCodes.Status409Conflict, title: "Version conflict",
        detail: $"The current resource version is {currentVersion}.",
        extensions: new Dictionary<string, object?> { ["code"] = "VERSION_CONFLICT", ["currentVersion"] = currentVersion });

    public static IResult BadRequest(string code, string detail) => Problem(StatusCodes.Status400BadRequest, code, detail);
    public static IResult NotFound(string code, string detail) => Problem(StatusCodes.Status404NotFound, code, detail);
    public static IResult Conflict(string code, string detail) => Problem(StatusCodes.Status409Conflict, code, detail);

    public static IResult Problem(int status, string code, string detail) => Results.Problem(
        statusCode: status, title: code.Replace('_', ' '), detail: detail,
        extensions: new Dictionary<string, object?> { ["code"] = code });
}
