using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;
using TixFlow.Api.Modules.WaitingRoom;
using TixFlow.Application.WaitingRoom;
using TixFlow.Domain.Booking;
using TixFlow.Domain.Events;
using TixFlow.Domain.Identity;
using TixFlow.Domain.WaitingRoom;
using TixFlow.Infrastructure.Persistence;
using StackExchange.Redis;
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
        holds.MapGet("/", ListHoldsAsync).RequireAuthorization("CustomerOrAdmin");
        holds.MapGet("/{holdId:guid}", GetHoldAsync).RequireAuthorization("CustomerOrAdmin");
        holds.MapPost("/{holdId:guid}/cancellations", CancelHoldAsync)
            .RequireAuthorization("CustomerOrAdmin");
        holds.MapDelete("/{holdId:guid}", DeleteHoldAsync)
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

            TixFlow.Api.Contracts.ApiResponse<HoldDto> response = new(await LoadHoldAsync(db, holdId, cancellationToken));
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

    private static async Task<IResult> GetHoldAsync(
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

    private static async Task<IResult> ListHoldsAsync(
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

    private static Task<IResult> CancelHoldAsync(
        Guid holdId,
        CancelHoldRequest request,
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

    private static Task<IResult> DeleteHoldAsync(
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
        string requestHash = Sha256($"{holdId:N}|{reason}|{expectedVersion.ToString(CultureInfo.InvariantCulture)}");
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
                        TixFlow.Api.Contracts.ApiResponse<HoldDto> existing = new(await LoadHoldAsync(db, hold.Id, cancellationToken));
                        string existingBody = JsonSerializer.Serialize(existing, JsonOptions);
                        claim.Record.Complete(StatusCodes.Status200OK, existingBody,
                            await DatabaseTimeAsync(db, cancellationToken));
                        await db.SaveChangesAsync(cancellationToken);
                        await transaction.CommitAsync(cancellationToken);
                        await TryReleaseAdmissionAsync(context, hold, cancellationToken);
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

                    TixFlow.Api.Contracts.ApiResponse<HoldDto> response = new(await LoadHoldAsync(db, hold.Id, cancellationToken));
                    string responseBody = JsonSerializer.Serialize(response, JsonOptions);
                    claim.Record.Complete(StatusCodes.Status200OK, responseBody, decisionTime);
                    await db.SaveChangesAsync(cancellationToken);
                    await transaction.ReleaseSavepointAsync("booking_command", cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    await TryReleaseAdmissionAsync(context, hold, cancellationToken);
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
                    await TryReleaseAdmissionAsync(context,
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

    private static Task TryReleaseAdmissionAsync(HttpContext context, Hold hold, CancellationToken ct) =>
        BookingAdmissionGate.TryReleaseAdmissionAsync(context, hold, ct);

    private static async Task<HoldDto?> LoadAuthorizedHoldAsync(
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

    private static async Task<HoldDto> LoadHoldAsync(
        TixFlowDbContext db,
        Guid holdId,
        CancellationToken cancellationToken)
        => (await LoadHoldsAsync(db, [holdId], cancellationToken)).Single();

    private static async Task<HoldDto[]> LoadHoldsAsync(TixFlowDbContext db, Guid[] ids, CancellationToken cancellationToken)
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

    private static string Sha256(string value) => HoldRequestCanonicalizer.Sha256(value);
}
