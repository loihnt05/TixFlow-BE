using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;
using TixFlow.Api.Modules.WaitingRoom;
using TixFlow.Application.WaitingRoom;
using TixFlow.Domain.Identity;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.Booking.BookingHttpHelpers;
using static TixFlow.Api.Modules.Booking.BookingIdempotencySupport;

namespace TixFlow.Api.Modules.Booking;

public static partial class BookingModule
{
    private const string CreateHoldScope = "createHold:collection";
    private static readonly JsonSerializerOptions JsonOptions = HoldRequestCanonicalizer.JsonOptions;

    public static IEndpointRouteBuilder MapBookingModule(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGroup("/bookings")
            .WithTags("Booking")
            .MapGet("/status", () => Results.Ok(new
            {
                module = "Booking",
                status = "hold-concurrency-ready",
                note = "Transactional hold, idempotency, atomic inventory and cancellation APIs are enabled."
            }));

        RouteGroupBuilder holds = endpoints.MapGroup("/holds").WithTags("Booking");
        holds.MapPost("/", CreateHoldMeasuredAsync).RequireAuthorization("Customer")
            .Produces(201)
            .Produces<WaitingRoomProblem>(409, "application/problem+json")
            .Produces<WaitingRoomProblem>(503, "application/problem+json");
        holds.MapGet("/", HoldQueryService.ListHoldsAsync).RequireAuthorization("CustomerOrAdmin");
        holds.MapGet("/{holdId:guid}", HoldQueryService.GetHoldAsync).RequireAuthorization("CustomerOrAdmin");
        holds.MapPost("/{holdId:guid}/cancellations", HoldCancellationHandler.CancelHoldAsync)
            .RequireAuthorization("CustomerOrAdmin");
        holds.MapDelete("/{holdId:guid}", HoldCancellationHandler.DeleteHoldAsync)
            .RequireAuthorization("CustomerOrAdmin");

        return endpoints;
    }

    private static async Task<IResult> CreateHoldMeasuredAsync(
        CreateHoldRequest request,
        HttpContext context,
        TixFlowDbContext db,
        AdmissionTokens admissionTokens,
        IServiceProvider services,
        IOptions<BookingOptions> options,
        IAdmissionBudgetStore budgets,
        IOptions<PredictiveAdmissionOptions> predictiveOptions,
        PredictiveTrafficStore predictiveTraffic,
        CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        int status = 500;
        try
        {
            IResult result = await CreateHoldAsync(request, context, db, admissionTokens,
                services, options, cancellationToken);
            status = (result as IStatusCodeHttpResult)?.StatusCode ?? 200;
            return result;
        }
        finally
        {
            await BookingAdmissionGate.RecordHoldOutcomeAsync(
                request.EventSessionId,
                status,
                (long)timer.Elapsed.TotalMilliseconds,
                services,
                budgets,
                predictiveOptions.Value,
                predictiveTraffic);
        }
    }

    private static async Task<IResult> CreateHoldAsync(
        CreateHoldRequest request,
        HttpContext context,
        TixFlowDbContext db,
        AdmissionTokens admissionTokens,
        IServiceProvider services,
        IOptions<BookingOptions> options,
        CancellationToken cancellationToken)
    {
        User user = CurrentUser(context);
        if (!TryReadIdempotencyKey(context, out string idempotencyKey, out IResult? keyError))
        {
            return keyError!;
        }

        CanonicalHoldRequest canonical;
        try
        {
            canonical = HoldRequestCanonicalizer.Canonicalize(request);
        }
        catch (BookingProblemException problem)
        {
            return Problem(context, problem);
        }

        string requestHash = HoldRequestCanonicalizer.HashCanonicalRequest(canonical);
        IResult? admissionError = await BookingAdmissionGate.CheckAdmissionAsync(
            canonical.EventSessionId, user, CreateHoldScope, idempotencyKey,
            requestHash, context, db, admissionTokens, services, cancellationToken);
        if (admissionError is not null) return admissionError;
        IExecutionStrategy strategy = db.Database.CreateExecutionStrategy();

        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                return await CreateHoldAttemptAsync(
                    canonical,
                    user,
                    idempotencyKey,
                    requestHash,
                    context,
                    db,
                    options.Value,
                    cancellationToken);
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

    private static async Task<IResult> CreateHoldAttemptAsync(
        CanonicalHoldRequest request,
        User user,
        string idempotencyKey,
        string requestHash,
        HttpContext context,
        TixFlowDbContext db,
        BookingOptions options,
        CancellationToken cancellationToken)
    {
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await ConfigureTransactionAsync(db, options.LockTimeoutSeconds, cancellationToken);

        IdempotencyClaim claim = await ClaimIdempotencyAsync(
            db,
            user.Id,
            CreateHoldScope,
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
            Guid holdId = await HoldReservationService.ExecuteCreateHoldAsync(
                request,
                user,
                CreateHoldScope,
                idempotencyKey,
                db,
                options,
                BookingAdmissionGate.GetActiveQueueId(context),
                cancellationToken);

            TixFlow.Api.Contracts.ApiResponse<HoldDto> response = new(
                await HoldQueryService.LoadHoldAsync(db, holdId, cancellationToken));
            string responseBody = JsonSerializer.Serialize(response, JsonOptions);
            DateTimeOffset completedAt = await DatabaseTimeAsync(db, cancellationToken);
            claim.Record.Complete(StatusCodes.Status201Created, responseBody, completedAt);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.ReleaseSavepointAsync("booking_command", cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            await BookingAdmissionGate.TryActivateAdmissionAsync(
                context, request.EventSessionId, holdId, response.Data.ExpiresAtUtc, cancellationToken);

            context.Response.Headers.Location = $"/api/v1/holds/{holdId}";
            context.Response.Headers.CacheControl = "no-store";
            return JsonText(responseBody, StatusCodes.Status201Created);
        }
        catch (BookingProblemException problem)
        {
            return await CommitBusinessProblemAsync(
                db, transaction, claim.Record.Id, problem, context, cancellationToken);
        }
        catch (DbUpdateException exception) when (IsActiveSeatConflict(exception))
        {
            return await CommitBusinessProblemAsync(
                db,
                transaction,
                claim.Record.Id,
                new BookingProblemException(
                    StatusCodes.Status409Conflict,
                    "SEAT_UNAVAILABLE",
                    "One or more selected seats are no longer available."),
                context,
                cancellationToken);
        }
    }
}
