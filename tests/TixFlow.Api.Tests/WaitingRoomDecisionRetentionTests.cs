using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

namespace TixFlow.Api.Tests;

[Collection("Integration")]
public sealed class WaitingRoomDecisionRetentionTests(AuthApiFactory factory)
{
    [Fact]
    public async Task ControllerPrunesOldDecisionsAndKeepsRecentOnes()
    {
        string reason = $"retention-{Guid.NewGuid():N}";
        await factory.ExecuteSqlAsync($"""
            INSERT INTO waiting_room_admission_decisions
                (event_session_id, decided_at_utc, configured_rate, effective_rate,
                 classification, reason, signals_json)
            VALUES
                ('40000000-0000-0000-0000-000000000001', now() - interval '8 days',
                 5, 5, 'Healthy', '{reason}', jsonb_build_object()),
                ('40000000-0000-0000-0000-000000000001', now() - interval '6 days',
                 5, 5, 'Healthy', '{reason}', jsonb_build_object());
            """);
        try
        {
            using WebApplicationFactory<Program> replica = factory.WithWebHostBuilder(_ => { });
            using HttpClient client = replica.CreateClient();
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (DateTimeOffset.UtcNow < deadline)
            {
                var counts = await CountsAsync(reason);
                if (counts.Old == 0 && counts.Recent == 1) return;
                await Task.Delay(100);
            }
            Assert.Equal((0L, 1L), await CountsAsync(reason));
        }
        finally
        {
            await factory.ExecuteSqlAsync($"DELETE FROM waiting_room_admission_decisions WHERE reason = '{reason}';");
        }
    }

    private async Task<(long Old, long Recent)> CountsAsync(string reason)
    {
        await using var connection = new NpgsqlConnection(factory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FILTER (WHERE decided_at_utc < now() - interval '7 days'),
                   count(*) FILTER (WHERE decided_at_utc >= now() - interval '7 days')
            FROM waiting_room_admission_decisions WHERE reason = @reason
            """, connection);
        command.Parameters.AddWithValue("reason", reason);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), reader.GetInt64(1));
    }
}
