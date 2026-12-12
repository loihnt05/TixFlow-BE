using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TixFlow.Api.Modules.Booking;

internal static class HoldRequestCanonicalizer
{
    internal static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public static CanonicalHoldRequest Canonicalize(BookingModule.CreateHoldRequest request)
    {
        if (request.EventSessionId == Guid.Empty)
        {
            throw Validation("eventSessionId is required.");
        }

        if (request.Items is null || request.Items.Count == 0)
        {
            throw Validation("At least one hold item is required.");
        }

        var grouped = new Dictionary<Guid, MutableCanonicalItem>();
        var allSeatIds = new HashSet<Guid>();
        foreach (BookingModule.HoldSelectionRequest item in request.Items)
        {
            if (item.TicketTypeId == Guid.Empty || item.Quantity <= 0)
            {
                throw Validation("Every hold item needs a ticketTypeId and a positive quantity.");
            }

            Guid[] seatIds = item.SeatIds?.ToArray() ?? [];
            if (seatIds.Any(id => id == Guid.Empty))
            {
                throw Validation("seatIds cannot contain an empty UUID.");
            }

            foreach (Guid seatId in seatIds)
            {
                if (!allSeatIds.Add(seatId))
                {
                    throw new BookingProblemException(
                        StatusCodes.Status422UnprocessableEntity,
                        "DUPLICATE_SEAT",
                        "A seat ID cannot occur more than once in a Hold request.");
                }
            }

            if (!grouped.TryGetValue(item.TicketTypeId, out MutableCanonicalItem? existing))
            {
                grouped.Add(item.TicketTypeId, new MutableCanonicalItem(
                    item.TicketTypeId, item.InventoryMode, item.Quantity, seatIds.ToList()));
                continue;
            }

            if (existing.InventoryMode != item.InventoryMode)
            {
                throw new BookingProblemException(
                    StatusCodes.Status422UnprocessableEntity,
                    "INVENTORY_MODE_MISMATCH",
                    "The same ticket type cannot use different inventory modes.");
            }

            try
            {
                existing.Quantity = checked(existing.Quantity + item.Quantity);
            }
            catch (OverflowException)
            {
                throw Validation("The requested quantity is too large.");
            }

            existing.SeatIds.AddRange(seatIds);
        }

        CanonicalHoldItem[] items = grouped.Values
            .OrderBy(item => item.TicketTypeId)
            .Select(item => new CanonicalHoldItem(
                item.TicketTypeId,
                item.InventoryMode,
                item.Quantity,
                item.SeatIds.Order().ToArray()))
            .ToArray();
        return new CanonicalHoldRequest(request.EventSessionId, items, request.Quote);
    }

    public static string HashCanonicalRequest(CanonicalHoldRequest request)
    {
        var canonical = new
        {
            eventSessionId = request.EventSessionId.ToString("D"),
            items = request.Items.Select(item => new
            {
                ticketTypeId = item.TicketTypeId.ToString("D"),
                inventoryMode = item.InventoryMode.ToString(),
                item.Quantity,
                seatIds = item.SeatIds.Select(id => id.ToString("D"))
            })
        };
        string payload = JsonSerializer.Serialize(canonical, JsonOptions);
        // Preserve pre-phase-11 hashes for callers without a quote.
        return Sha256(request.Quote is null ? payload : payload + JsonSerializer.Serialize(request.Quote, JsonOptions));
    }

    public static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static BookingProblemException Validation(string detail) => new(
        StatusCodes.Status422UnprocessableEntity,
        "VALIDATION_ERROR",
        detail);

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
