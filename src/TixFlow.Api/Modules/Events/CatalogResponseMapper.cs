using System.Globalization;
using System.Text;
using TixFlow.Domain.Events;
using TixFlow.Domain.Organizers;

namespace TixFlow.Api.Modules.Events;

internal static class CatalogResponseMapper
{
    public static OrganizerResponse ToResponse(Organizer item) => new(
        item.Id, item.OwnerUserId, item.Name, item.Slug, item.Description,
        item.ContactEmail, item.CreatedAtUtc, item.UpdatedAtUtc);

    public static VenueResponse ToResponse(Venue item) => new(
        item.Id, item.OrganizerId, item.Name, item.AddressLine, item.Ward, item.District,
        item.City, item.CountryCode, item.TimeZone, item.CreatedAtUtc, item.UpdatedAtUtc);

    public static EventResponse ToResponse(Event item) => new(
        item.Id, item.OrganizerId, item.Name, item.Slug, item.Description, item.Category,
        item.ImageUrl, item.Status.ToString(), item.SaleStartsAtUtc, item.SaleEndsAtUtc,
        item.PublishedAtUtc, item.Version, item.CreatedAtUtc, item.UpdatedAtUtc,
        item.Organizer is null ? null : ToResponse(item.Organizer),
        item.Venue is null ? null : ToResponse(item.Venue),
        item.Sessions.OrderBy(session => session.StartsAtUtc).Select(ToResponse).ToArray());

    public static SessionResponse ToResponse(EventSession item) => new(
        item.Id, item.EventId, item.Name, item.StartsAtUtc, item.EndsAtUtc,
        item.Status.ToString(), item.Version, item.CreatedAtUtc, item.UpdatedAtUtc,
        item.TicketTypes.OrderBy(ticket => ticket.Price).Select(ticket => new TicketSummaryResponse(
            ticket.Id, ticket.Name, ticket.Code, ticket.Price, ticket.Currency,
            ticket.InventoryMode.ToString(), ticket.Capacity,
            ticket.Inventory is null ? 0 : ticket.Inventory.AvailableQuantity,
            ticket.MaxPerOrder, ticket.Version)).ToArray());

    public static string Slug(string? value, string fallback)
    {
        string normalized = (string.IsNullOrWhiteSpace(value) ? fallback : value)
            .Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder();
        bool pendingDash = false;
        foreach (char character in normalized)
        {
            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (category == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(character))
            {
                if (pendingDash && builder.Length > 0) builder.Append('-');
                builder.Append(char.ToLowerInvariant(character));
                pendingDash = false;
            }
            else
            {
                pendingDash = true;
            }
        }
        string result = builder.ToString();
        if (string.IsNullOrWhiteSpace(result)) throw new ArgumentException("A valid slug is required.");
        return result;
    }
}
