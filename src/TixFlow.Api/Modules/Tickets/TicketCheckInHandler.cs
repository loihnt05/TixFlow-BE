using System.Text.Json;
using Npgsql;
using TixFlow.Api.Authentication;
using TixFlow.Domain.Identity;
using TixFlow.Infrastructure.Processing;
using static TixFlow.Api.Modules.Tickets.TicketQueryHandlers;

namespace TixFlow.Api.Modules.Tickets;

internal static class TicketCheckInHandler
{
    public static async Task<IResult> CheckInAsync(
        TicketsModule.CheckInRequest request,
        HttpContext context,
        IConfiguration configuration,
        CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        string key = context.Request.Headers["Idempotency-Key"].ToString().Trim();
        if (key.Length is < 1 or > 120 || key.Any(c => c < '!' || c > '~'))
            return Error(400, "IDEMPOTENCY_KEY_REQUIRED");

        var user = (User)context.Items[LocalUserMiddleware.UserKey]!;
        bool manual = !string.IsNullOrWhiteSpace(request.TicketCode);
        IResult? validationError = ValidateCheckInRequest(request, user, manual);
        if (validationError is not null) return validationError;

        string requestHash = ComputeRequestHash(request, manual);
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        CheckInReference? reference = await ResolveTicketReferenceAsync(connection, tx, request, user, manual, ct);
        if (reference is null) return Error(404, "RESOURCE_NOT_FOUND");

        // Serialize key reuse even if a scanner submits two different ticket tokens.
        await AcquireIdempotencyLockAsync(connection, tx, user.Id, key, ct);
        IResult? replayResult = await TryReplayCheckInAsync(connection, tx, context, user.Id, key, reference.TicketId, requestHash, ct);
        if (replayResult is not null) return replayResult;

        string? eventStatus = await ReadLockedStatusAsync(connection, tx, "SELECT status FROM events WHERE id = @id FOR UPDATE", reference.EventId, ct);
        string? sessionStatus = await ReadLockedStatusAsync(connection, tx, "SELECT status FROM event_sessions WHERE id = @id FOR UPDATE", reference.SessionId, ct);
        string? orderStatus = await ReadLockedStatusAsync(connection, tx, "SELECT status FROM orders WHERE id = @id FOR UPDATE", reference.OrderId, ct);
        string? ticketStatus = await ReadLockedStatusAsync(connection, tx, "SELECT status FROM tickets WHERE id = @id FOR UPDATE", reference.TicketId, ct);

        if (ticketStatus == "Used") return Error(409, "TICKET_ALREADY_USED");
        if (ticketStatus != "Issued" || orderStatus != "Paid" || eventStatus != "Published"
            || sessionStatus is "Cancelled" or "Completed")
            return Error(409, "TICKET_INVALID");

        if ((!request.BypassWindow || !manual) && !await IsWithinCheckInWindowAsync(connection, tx, reference.SessionId, ct))
            return Error(409, "CHECK_IN_WINDOW_CLOSED");

        DateTimeOffset checkedIn = await MarkTicketCheckedInAsync(connection, tx, reference.TicketId, user.Id, key, requestHash, ct);
        await RecordAuditLogAsync(connection, tx, user.Id, reference.TicketId, reference.SessionId, manual, request.Reason, ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new { data = new { ticketId = reference.TicketId, status = "Used", checkedInAtUtc = checkedIn } });
    }

    private static IResult? ValidateCheckInRequest(TicketsModule.CheckInRequest request, User user, bool manual)
    {
        if (request.EventSessionId == Guid.Empty || manual == !string.IsNullOrWhiteSpace(request.QrToken))
            return Error(400, "INVALID_CHECK_IN_REQUEST");
        if (!manual && (request.QrToken!.Length != 68 || !request.QrToken.StartsWith("tf1_", StringComparison.Ordinal)))
            return Error(400, "INVALID_QR_TOKEN");
        if (request.TicketCode?.Length > 50 || request.Reason?.Length > 1000
            || ((manual || user.Role == UserRole.Admin) && string.IsNullOrWhiteSpace(request.Reason)))
            return Error(400, "REASON_REQUIRED");
        return null;
    }

    private static string ComputeRequestHash(TicketsModule.CheckInRequest request, bool manual) =>
        TicketDelivery.HashToken(JsonSerializer.Serialize(new
        {
            request.EventSessionId,
            tokenHash = manual ? null : TicketDelivery.HashToken(request.QrToken!),
            ticketCode = request.TicketCode?.Trim().ToUpperInvariant(),
            reason = request.Reason?.Trim()
        }));

    private static async Task<CheckInReference?> ResolveTicketReferenceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        TicketsModule.CheckInRequest request,
        User user,
        bool manual,
        CancellationToken ct)
    {
        await using var reference = new NpgsqlCommand("""
            SELECT t.id, e.id, s.id, o.id FROM tickets t
            JOIN event_sessions s ON s.id = t.event_session_id JOIN events e ON e.id = s.event_id
            JOIN organizers org ON org.id = e.organizer_id
            JOIN order_items i ON i.id = t.order_item_id JOIN orders o ON o.id = i.order_id
            WHERE ((@manual AND t.ticket_code = @code) OR (NOT @manual AND t.qr_token_hash = @hash))
              AND t.event_session_id = @session AND (@admin OR org.owner_user_id = @user)
            """, connection, tx);
        reference.Parameters.AddWithValue("hash", manual ? "" : TicketDelivery.HashToken(request.QrToken!));
        reference.Parameters.AddWithValue("manual", manual);
        reference.Parameters.AddWithValue("code", request.TicketCode?.Trim().ToUpperInvariant() ?? "");
        reference.Parameters.AddWithValue("session", request.EventSessionId);
        reference.Parameters.AddWithValue("admin", user.Role == UserRole.Admin);
        reference.Parameters.AddWithValue("user", user.Id);
        await using var reader = await reference.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new CheckInReference(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3));
    }

    private static async Task AcquireIdempotencyLockAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        Guid userId,
        string key,
        CancellationToken ct)
    {
        await using var keyLock = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, tx);
        keyLock.Parameters.AddWithValue("key", $"check-in:{userId}:{key}");
        await keyLock.ExecuteNonQueryAsync(ct);
    }

    private static async Task<IResult?> TryReplayCheckInAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        HttpContext context,
        Guid userId,
        string key,
        Guid ticketId,
        string requestHash,
        CancellationToken ct)
    {
        await using var replay = new NpgsqlCommand(
            "SELECT ticket_id, checked_in_at_utc, request_hash FROM ticket_check_ins WHERE actor_user_id = @user AND idempotency_key = @key",
            connection, tx);
        replay.Parameters.AddWithValue("user", userId);
        replay.Parameters.AddWithValue("key", key);
        await using var reader = await replay.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;

        if (reader.GetGuid(0) != ticketId || reader.IsDBNull(2) || reader.GetString(2) != requestHash)
            return Error(409, "IDEMPOTENCY_KEY_REUSED");

        context.Response.Headers["Idempotency-Replayed"] = "true";
        return Results.Ok(new
        {
            data = new { ticketId, status = "Used", checkedInAtUtc = reader.GetFieldValue<DateTimeOffset>(1) }
        });
    }

    private static async Task<string?> ReadLockedStatusAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        string sql,
        Guid id,
        CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx);
        command.Parameters.AddWithValue("id", id);
        return (string?)await command.ExecuteScalarAsync(ct);
    }

    private static async Task<bool> IsWithinCheckInWindowAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        Guid sessionId,
        CancellationToken ct)
    {
        await using var window = new NpgsqlCommand("""
            SELECT clock_timestamp() >= starts_at_utc - interval '60 minutes' AND clock_timestamp() < ends_at_utc
            FROM event_sessions WHERE id = @id
            """, connection, tx);
        window.Parameters.AddWithValue("id", sessionId);
        return Equals(await window.ExecuteScalarAsync(ct), true);
    }

    private static async Task<DateTimeOffset> MarkTicketCheckedInAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        Guid ticketId,
        Guid userId,
        string key,
        string requestHash,
        CancellationToken ct)
    {
        await using var update = new NpgsqlCommand("""
            WITH used AS (
                UPDATE tickets SET status = 'Used', checked_in_at_utc = clock_timestamp()
                WHERE id = @ticket AND status = 'Issued' RETURNING id, checked_in_at_utc
            )
            INSERT INTO ticket_check_ins(ticket_id, actor_user_id, idempotency_key, checked_in_at_utc, request_hash)
            SELECT id, @user, @key, checked_in_at_utc, @hash FROM used RETURNING checked_in_at_utc
            """, connection, tx);
        update.Parameters.AddWithValue("ticket", ticketId);
        update.Parameters.AddWithValue("user", userId);
        update.Parameters.AddWithValue("key", key);
        update.Parameters.AddWithValue("hash", requestHash);
        return new DateTimeOffset((DateTime)(await update.ExecuteScalarAsync(ct))!);
    }

    private static async Task RecordAuditLogAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        Guid actorUserId,
        Guid ticketId,
        Guid sessionId,
        bool manual,
        string? reason,
        CancellationToken ct)
    {
        await using var audit = new NpgsqlCommand("""
            INSERT INTO audit_logs(id, actor_user_id, action, entity_type, entity_id, data)
            VALUES (@id, @actor, 'TicketCheckedIn', 'Ticket', @ticket, @metadata::jsonb)
            """, connection, tx);
        audit.Parameters.AddWithValue("id", Guid.NewGuid());
        audit.Parameters.AddWithValue("actor", actorUserId);
        audit.Parameters.AddWithValue("ticket", ticketId.ToString());
        audit.Parameters.AddWithValue("metadata", JsonSerializer.Serialize(new
        {
            method = manual ? "Manual" : "Qr",
            reason,
            eventSessionId = sessionId
        }));
        await audit.ExecuteNonQueryAsync(ct);
    }

    private sealed record CheckInReference(Guid TicketId, Guid EventId, Guid SessionId, Guid OrderId);
}
