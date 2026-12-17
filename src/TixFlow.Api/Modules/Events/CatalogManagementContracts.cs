using TixFlow.Domain.Events;

namespace TixFlow.Api.Modules.Events;

internal sealed record OrganizerRequest(string Name, string? Slug, string? Description, string ContactEmail);

internal sealed record AdminOrganizerRequest(Guid OwnerUserId, OrganizerRequest Profile);

internal sealed record VenueRequest(
    Guid? OrganizerId,
    string Name,
    string AddressLine,
    string? Ward,
    string? District,
    string City,
    string? CountryCode,
    string? TimeZone);

internal sealed record EventRequest(
    Guid? OrganizerId,
    string Name,
    string? Slug,
    string? Description,
    string Category,
    Guid? VenueId,
    string? ImageUrl,
    DateTimeOffset? SaleStartsAtUtc,
    DateTimeOffset? SaleEndsAtUtc,
    long Version = 0);

internal sealed record SessionRequest(
    string Name,
    DateTimeOffset StartsAtUtc,
    DateTimeOffset EndsAtUtc,
    SessionStatus? Status = null,
    long Version = 0);

internal sealed record VersionRequest(long Version);

internal sealed record CancellationRequest(long Version, string Reason);

internal sealed record OrganizerResponse(
    Guid Id,
    Guid OwnerUserId,
    string Name,
    string Slug,
    string Description,
    string ContactEmail,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

internal sealed record VenueResponse(
    Guid Id,
    Guid OrganizerId,
    string Name,
    string AddressLine,
    string? Ward,
    string? District,
    string City,
    string CountryCode,
    string TimeZone,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

internal sealed record SessionResponse(
    Guid Id,
    Guid EventId,
    string Name,
    DateTimeOffset StartsAtUtc,
    DateTimeOffset EndsAtUtc,
    string Status,
    long Version,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    TicketSummaryResponse[] TicketTypes);

internal sealed record TicketSummaryResponse(
    Guid Id,
    string Name,
    string Code,
    decimal Price,
    string Currency,
    string InventoryMode,
    int Capacity,
    int AvailableQuantity,
    int MaxPerOrder,
    long Version);

internal sealed record EventResponse(
    Guid Id,
    Guid OrganizerId,
    string Name,
    string Slug,
    string Description,
    string Category,
    string? ImageUrl,
    string Status,
    DateTimeOffset? SaleStartsAtUtc,
    DateTimeOffset? SaleEndsAtUtc,
    DateTimeOffset? PublishedAtUtc,
    long Version,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    OrganizerResponse? Organizer,
    VenueResponse? Venue,
    SessionResponse[] Sessions);

internal sealed record ManagedUserResponse(
    Guid Id,
    string Email,
    string DisplayName,
    string? PhoneNumber,
    string Role,
    string Status,
    DateTimeOffset CreatedAtUtc);

internal sealed record ManagedOrderResponse(
    Guid Id,
    string OrderNumber,
    Guid EventId,
    string EventSlug,
    string EventTitle,
    Guid EventSessionId,
    string SessionName,
    DateTimeOffset SessionStartsAtUtc,
    Guid BuyerUserId,
    string BuyerName,
    string BuyerEmail,
    string? BuyerPhone,
    int Quantity,
    string TicketSummary,
    decimal TotalAmount,
    string Currency,
    string Status,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

internal sealed record ManagedAttendeeResponse(
    Guid TicketId,
    string TicketCode,
    Guid OrderId,
    string OrderNumber,
    string OrderStatus,
    Guid EventId,
    string EventSlug,
    string EventTitle,
    Guid EventSessionId,
    string SessionName,
    DateTimeOffset SessionStartsAtUtc,
    DateTimeOffset SessionEndsAtUtc,
    Guid AttendeeUserId,
    string AttendeeName,
    string AttendeeEmail,
    string? AttendeePhone,
    string TicketTypeName,
    decimal UnitPrice,
    string Currency,
    string? SeatLabel,
    string Status,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset? CheckedInAtUtc);

internal sealed record DailySalesPoint(
    string Date,
    string Label,
    decimal PaidRevenue,
    int TicketsSold,
    int PaidOrdersCount,
    int CancelledOrdersCount);

internal sealed record EventSalesSummary(
    Guid EventId,
    string EventSlug,
    string EventTitle,
    string Status,
    int TicketsSold,
    int Capacity,
    decimal PaidRevenue,
    int PaidOrdersCount,
    int CancelledOrdersCount,
    int IssuedTicketsCount,
    int CheckedInCount);

internal sealed record ManagedAnalyticsResponse(
    string TimeZone,
    string Currency,
    int Days,
    string WindowStartLocalDate,
    string WindowEndLocalDate,
    string PolicyNote,
    decimal TotalPaidRevenue,
    int TotalTicketsSold,
    int TotalPaidOrdersCount,
    int TotalIssuedTicketsCount,
    int TotalCheckedInCount,
    int PendingOrdersCount,
    int CancelledOrdersCount,
    int ExpiredOrdersCount,
    int RefundedOrdersCount,
    decimal ExcludedOrdersAmount,
    decimal WindowPaidRevenue,
    int WindowTicketsSold,
    int WindowPaidOrdersCount,
    DailySalesPoint[] DailySeries,
    EventSalesSummary[] EventBreakdown);
