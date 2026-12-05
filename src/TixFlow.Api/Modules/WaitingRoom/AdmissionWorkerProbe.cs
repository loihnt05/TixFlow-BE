using System.Data;
using Microsoft.EntityFrameworkCore;
using TixFlow.Infrastructure.Persistence;

namespace TixFlow.Api.Modules.WaitingRoom;

public sealed record WorkerHealth(double? AgeSeconds, bool BrokerAvailable, double OldestPendingSeconds);

public static class AdmissionWorkerProbe
{
    public static async Task<WorkerHealth> ReadAsync(TixFlowDbContext db, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        bool openedHere = connection.State != ConnectionState.Open;
        if (openedHere) await connection.OpenAsync(ct);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT extract(epoch FROM clock_timestamp() - sampled_at_utc)::double precision,
                       values_json->>'broker',
                       coalesce((values_json->>'oldestPendingSeconds')::double precision, 0)
                FROM processing_metrics ORDER BY sampled_at_utc DESC LIMIT 1
                """;
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return new(null, false, 0);
            return new(reader.GetDouble(0), !reader.IsDBNull(1) && reader.GetString(1) == "available",
                reader.GetDouble(2));
        }
        finally
        {
            if (openedHere) await connection.CloseAsync();
        }
    }
}
