using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using TixFlow.Domain.Booking;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Booking.BookingHttpHelpers;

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
}
