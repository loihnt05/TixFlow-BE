using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Identity;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Booking.BookingHttpHelpers;
using static TixFlow.Api.Modules.Booking.BookingIdempotencySupport;

namespace TixFlow.Api.Modules.Booking;

internal static class HoldCancellationHandler
{
    public static Task<IResult> CancelHoldAsync(
        Guid holdId,
        BookingModule.CancelHoldRequest request,
        HttpContext context,
        TixFlowDbContext db,
        IOptions<BookingOptions> options,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length > 1000)
        {
            return Task.FromResult(Problem(context, Validation("A cancellation reason of 1 to 1000 characters is required.")));
        }

        return CancelHoldCoreAsync(
            holdId, request.Reason.Trim(), context, db, options.Value, cancellationToken);
    }

    public static Task<IResult> DeleteHoldAsync(
        Guid holdId,
        HttpContext context,
        TixFlowDbContext db,
        IOptions<BookingOptions> options,
        CancellationToken cancellationToken)
    {
        string reason = context.Request.Headers["X-Cancellation-Reason"].FirstOrDefault()?.Trim()
            ?? "Cancelled through the Hold API.";
        if (reason.Length is < 1 or > 1000)
        {
            return Task.FromResult(Problem(context, Validation("The cancellation reason must be 1 to 1000 characters.")));
        }

        return CancelHoldCoreAsync(holdId, reason, context, db, options.Value, cancellationToken);
    }

    private static async Task<IResult> CancelHoldCoreAsync(
        Guid holdId,
        string reason,
        HttpContext context,
        TixFlowDbContext db,
        BookingOptions options,
        CancellationToken cancellationToken)
    {
        User user = CurrentUser(context);
        if (!TryReadIdempotencyKey(context, out string idempotencyKey, out IResult? keyError))
        {
            return keyError!;
        }

        if (!TryReadExpectedVersion(context, out long expectedVersion, out IResult? versionError))
        {
            return versionError!;
        }

        bool authorized = await db.Holds.AsNoTracking().AnyAsync(
            item => item.Id == holdId && (user.Role == UserRole.Admin || item.UserId == user.Id),
            cancellationToken);
        if (!authorized)
        {
            return Problem(context, NotFound());
        }

        string scope = $"cancelHold:{holdId:N}";
        string requestHash = HoldRequestCanonicalizer.Sha256(
            $"{holdId:N}|{reason}|{expectedVersion.ToString(CultureInfo.InvariantCulture)}");
        IExecutionStrategy strategy = db.Database.CreateExecutionStrategy();

        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                await ConfigureTransactionAsync(db, options.LockTimeoutSeconds, cancellationToken);
                IdempotencyClaim claim = await ClaimIdempotencyAsync(
                    db,
                    user.Id,
                    scope,
                    idempotencyKey,
                    requestHash,
                    options.IdempotencyRetentionHours,
                    cancellationToken);
                if (!claim.IsNew)
                {
                    IResult replay = ReplayOrConflict(claim.Record, requestHash, context);
                    await transaction.CommitAsync(cancellationToken);
                    return replay;
                }

                await transaction.CreateSavepointAsync("booking_command", cancellationToken);
                try
                {
                    Hold? hold = await db.Holds
                        .FromSqlInterpolated($"SELECT * FROM holds WHERE id = {holdId} FOR UPDATE")
                        .SingleOrDefaultAsync(cancellationToken);
                    if (hold is null || (user.Role != UserRole.Admin && hold.UserId != user.Id))
                    {
                        throw NotFound();
                    }

                    if (hold.Status == HoldStatus.Cancelled)
                    {
                        TixFlow.Api.Contracts.ApiResponse<HoldDto> existing = new(
                            await HoldQueryService.LoadHoldAsync(db, hold.Id, cancellationToken));
                        string existingBody = JsonSerializer.Serialize(existing, HoldRequestCanonicalizer.JsonOptions);
                        claim.Record.Complete(StatusCodes.Status200OK, existingBody,
                            await DatabaseTimeAsync(db, cancellationToken));
                        await db.SaveChangesAsync(cancellationToken);
                        await transaction.CommitAsync(cancellationToken);
                        await BookingAdmissionGate.TryReleaseAdmissionAsync(context, hold, cancellationToken);
                        context.Response.Headers.CacheControl = "no-store";
                        return JsonText(existingBody, StatusCodes.Status200OK);
                    }

                    if (hold.Version != expectedVersion)
                    {
                        throw new BookingProblemException(
                            StatusCodes.Status409Conflict,
                            "VERSION_CONFLICT",
                            "The Hold version does not match X-Expected-Version.");
                    }

                    if (hold.Status != HoldStatus.Active)
                    {
                        throw new BookingProblemException(
                            StatusCodes.Status409Conflict,
                            "INVALID_STATE",
                            $"A Hold in {hold.Status} state cannot be cancelled.");
                    }

                    DateTimeOffset decisionTime = await DatabaseTimeAsync(db, cancellationToken);
                    bool expired = decisionTime >= hold.ExpiresAtUtc;
                    await HoldReservationService.ReleaseHoldResourcesAsync(db, hold, decisionTime, cancellationToken);
                    if (expired)
                    {
                        hold.Expire(decisionTime);
                    }
                    else
                    {
                        hold.Cancel(decisionTime);
                    }

                    await db.SaveChangesAsync(cancellationToken);
                    if (expired)
                    {
                        throw new PersistedBookingProblemException(
                            StatusCodes.Status409Conflict,
                            "HOLD_EXPIRED",
                            "The Hold reached its deadline and was released.");
                    }

                    TixFlow.Api.Contracts.ApiResponse<HoldDto> response = new(
                        await HoldQueryService.LoadHoldAsync(db, hold.Id, cancellationToken));
                    string responseBody = JsonSerializer.Serialize(response, HoldRequestCanonicalizer.JsonOptions);
                    claim.Record.Complete(StatusCodes.Status200OK, responseBody, decisionTime);
                    await db.SaveChangesAsync(cancellationToken);
                    await transaction.ReleaseSavepointAsync("booking_command", cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    await BookingAdmissionGate.TryReleaseAdmissionAsync(context, hold, cancellationToken);
                    context.Response.Headers.CacheControl = "no-store";
                    return JsonText(responseBody, StatusCodes.Status200OK);
                }
                catch (PersistedBookingProblemException problem)
                {
                    string body = SerializeProblem(context, problem);
                    claim.Record.Complete(problem.Status, body, await DatabaseTimeAsync(db, cancellationToken));
                    await db.SaveChangesAsync(cancellationToken);
                    await transaction.ReleaseSavepointAsync("booking_command", cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    await BookingAdmissionGate.TryReleaseAdmissionAsync(context,
                        await db.Holds.AsNoTracking().SingleAsync(item => item.Id == holdId, cancellationToken),
                        cancellationToken);
                    return ProblemText(body, problem.Status);
                }
                catch (BookingProblemException problem)
                {
                    return await CommitBusinessProblemAsync(
                        db, transaction, claim.Record.Id, problem, context, cancellationToken);
                }
            });
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            context.Response.Headers.RetryAfter = "1";
            return Problem(context, new BookingProblemException(
                StatusCodes.Status409Conflict,
                "REQUEST_IN_PROGRESS",
                "A conflicting booking request is still in progress.",
                retryable: true));
        }
    }
}
