using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TixFlow.Infrastructure.Persistence;
using static TixFlow.Api.Modules.WaitingRoom.WaitingRoomManagementHelpers;

namespace TixFlow.Api.Modules.WaitingRoom;

internal static class AdmissionDecisionQueryHandler
{
    public static async Task<IResult> DecisionsAsync(
        Guid sessionId,
        int? limit,
        HttpContext context,
        TixFlowDbContext db,
        CancellationToken ct)
    {
        if (!await CanManageAsync(sessionId, context, db, ct)) return Problem(404, "SESSION_NOT_FOUND");
        DbConnection connection = db.Database.GetDbConnection();
        bool openedHere = connection.State != ConnectionState.Open;
        if (openedHere) await connection.OpenAsync(ct);
        try
        {
            await using DbCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT decided_at_utc, configured_rate, effective_rate, classification, reason,
                       signals_json::text
                FROM waiting_room_admission_decisions
                WHERE event_session_id = @session
                ORDER BY decided_at_utc DESC, id DESC LIMIT @limit
                """;
            DbParameter sessionParameter = command.CreateParameter();
            sessionParameter.ParameterName = "session";
            sessionParameter.Value = sessionId;
            command.Parameters.Add(sessionParameter);

            DbParameter limitParameter = command.CreateParameter();
            limitParameter.ParameterName = "limit";
            limitParameter.Value = Math.Clamp(limit ?? 20, 1, 100);
            command.Parameters.Add(limitParameter);

            var decisions = new List<AdmissionDecisionData>();
            await using DbDataReader reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                using JsonDocument signals = JsonDocument.Parse(reader.GetString(5));
                decisions.Add(new(
                    reader.GetFieldValue<DateTimeOffset>(0),
                    reader.GetInt32(1),
                    reader.GetInt32(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    signals.RootElement.Clone()));
            }
            return Results.Ok(new { data = decisions });
        }
        finally
        {
            if (openedHere) await connection.CloseAsync();
        }
    }
}
