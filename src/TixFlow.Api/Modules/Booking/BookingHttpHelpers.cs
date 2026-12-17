using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TixFlow.Api.Authentication;
using TixFlow.Domain.Identity;

namespace TixFlow.Api.Modules.Booking;

internal static class BookingHttpHelpers
{
    public static bool TryReadIdempotencyKey(
        HttpContext context,
        out string key,
        out IResult? error)
    {
        key = context.Request.Headers["Idempotency-Key"].FirstOrDefault()?.Trim() ?? string.Empty;
        if (key.Length is < 1 or > 120 || key.Any(character => character is < '!' or > '~'))
        {
            error = Problem(context, new BookingProblemException(
                StatusCodes.Status400BadRequest,
                "IDEMPOTENCY_KEY_REQUIRED",
                "Idempotency-Key must contain 1 to 120 visible ASCII characters without whitespace."));
            return false;
        }

        error = null;
        return true;
    }

    public static bool TryReadExpectedVersion(
        HttpContext context,
        out long version,
        out IResult? error)
    {
        string value = context.Request.Headers["X-Expected-Version"].FirstOrDefault() ?? string.Empty;
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out version) || version < 0)
        {
            error = Problem(context, new BookingProblemException(
                StatusCodes.Status400BadRequest,
                "EXPECTED_VERSION_REQUIRED",
                "X-Expected-Version must be a non-negative integer."));
            return false;
        }

        error = null;
        return true;
    }

    public static User CurrentUser(HttpContext context) =>
        context.Items[LocalUserMiddleware.UserKey] as User
        ?? throw new InvalidOperationException("The authorized local user is unavailable.");

    public static IResult Problem(HttpContext context, BookingProblemException problem) =>
        ProblemText(SerializeProblem(context, problem), problem.Status);

    public static string SerializeProblem(HttpContext context, BookingProblemException problem) =>
        JsonSerializer.Serialize(new TixFlow.Api.Contracts.ApiErrorResponse(
            $"/problems/{problem.Code.ToLowerInvariant().Replace('_', '-')}",
            problem.Code,
            problem.Status,
            problem.Detail,
            context.Request.Path,
            problem.Code,
            context.TraceIdentifier,
            problem.Retryable), HoldRequestCanonicalizer.JsonOptions);

    public static IResult JsonText(string body, int status) =>
        Results.Text(body, "application/json", Encoding.UTF8, status);

    public static IResult ProblemText(string body, int status) =>
        Results.Text(body, "application/problem+json", Encoding.UTF8, status);

    public static BookingProblemException Validation(string detail) => new(
        StatusCodes.Status422UnprocessableEntity,
        "VALIDATION_ERROR",
        detail);

    public static BookingProblemException NotFound() => new(
        StatusCodes.Status404NotFound,
        "RESOURCE_NOT_FOUND",
        "The requested resource was not found.");

    public static bool IsActiveSeatConflict(DbUpdateException exception) =>
        exception.InnerException is PostgresException postgres
        && postgres.SqlState == PostgresErrorCodes.UniqueViolation
        && postgres.ConstraintName == "ux_seat_allocations_active_seat";
}
