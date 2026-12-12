using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using TixFlow.Api.Authentication;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Identity;
using TixFlow.Infrastructure.Persistence;

namespace TixFlow.Api.Modules.Booking;

internal static class BookingIdempotencySupport
{
    public static async Task<IdempotencyClaim> ClaimIdempotencyAsync(
        TixFlowDbContext db,
        Guid userId,
        string scope,
        string key,
        string requestHash,
        int retentionHours,
        CancellationToken cancellationToken)
    {
        Guid recordId = Guid.NewGuid();
        DateTimeOffset now = await DatabaseTimeAsync(db, cancellationToken);
        DateTimeOffset expiresAt = now.AddHours(retentionHours);
        int inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO idempotency_records
                (id, user_id, scope, key, request_hash, is_completed,
                 expires_at_utc, created_at_utc, updated_at_utc)
            VALUES
                ({recordId}, {userId}, {scope}, {key}, {requestHash}, false,
                 {expiresAt}, {now}, {now})
            ON CONFLICT (user_id, scope, key) DO NOTHING
            """, cancellationToken);

        IdempotencyRecord record = await db.IdempotencyRecords
            .FromSqlInterpolated($"""
                SELECT * FROM idempotency_records
                WHERE user_id = {userId} AND scope = {scope} AND key = {key}
                FOR UPDATE
                """)
            .SingleAsync(cancellationToken);
        return new IdempotencyClaim(record, inserted == 1);
    }

    public static IResult ReplayOrConflict(
        IdempotencyRecord record,
        string requestHash,
        HttpContext context)
    {
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(record.RequestHash),
                Encoding.ASCII.GetBytes(requestHash)))
        {
            return Problem(context, new BookingProblemException(
                StatusCodes.Status409Conflict,
                "IDEMPOTENCY_KEY_REUSED",
                "The Idempotency-Key was already used with a different request."));
        }

        if (!record.IsCompleted || record.ResponseStatusCode is null || record.ResponseBody is null)
        {
            context.Response.Headers.RetryAfter = "1";
            return Problem(context, new BookingProblemException(
                StatusCodes.Status409Conflict,
                "REQUEST_IN_PROGRESS",
                "The original request is still in progress.",
                retryable: true));
        }

        if (record.ExpiresAtUtc <= DateTimeOffset.UtcNow)
        {
            return Problem(context, new BookingProblemException(
                StatusCodes.Status409Conflict,
                "IDEMPOTENCY_RESULT_EXPIRED",
                "The cached idempotency result has expired; do not reuse this key."));
        }

        context.Response.Headers["Idempotency-Replayed"] = "true";
        context.Response.Headers.CacheControl = "no-store";
        return record.ResponseStatusCode >= 400
            ? ProblemText(record.ResponseBody, record.ResponseStatusCode.Value)
            : JsonText(record.ResponseBody, record.ResponseStatusCode.Value);
    }

    public static async Task<IResult> CommitBusinessProblemAsync(
        TixFlowDbContext db,
        IDbContextTransaction transaction,
        Guid recordId,
        BookingProblemException problem,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        await transaction.RollbackToSavepointAsync("booking_command", cancellationToken);
        db.ChangeTracker.Clear();
        IdempotencyRecord record = await db.IdempotencyRecords
            .FromSqlInterpolated($"SELECT * FROM idempotency_records WHERE id = {recordId} FOR UPDATE")
            .SingleAsync(cancellationToken);
        string body = SerializeProblem(context, problem);
        record.Complete(problem.Status, body, await DatabaseTimeAsync(db, cancellationToken));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.ReleaseSavepointAsync("booking_command", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ProblemText(body, problem.Status);
    }

    public static async Task ConfigureTransactionAsync(
        TixFlowDbContext db,
        int lockTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        string lockTimeout = $"{lockTimeoutSeconds * 1000}ms";
        string statementTimeout = $"{Math.Max(15, lockTimeoutSeconds * 3) * 1000}ms";
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT set_config('lock_timeout', {lockTimeout}, true)", cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT set_config('statement_timeout', {statementTimeout}, true)", cancellationToken);
    }

    public static async Task<DateTimeOffset> DatabaseTimeAsync(
        TixFlowDbContext db,
        CancellationToken cancellationToken)
    {
        await using System.Data.Common.DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT clock_timestamp()";
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        if (command.Connection?.State != System.Data.ConnectionState.Open)
        {
            await command.Connection!.OpenAsync(cancellationToken);
        }

        object? value = await command.ExecuteScalarAsync(cancellationToken);
        return value switch
        {
            DateTimeOffset offset => offset,
            DateTime dateTime => new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)),
            _ => throw new InvalidOperationException("PostgreSQL did not return its current time.")
        };
    }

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
