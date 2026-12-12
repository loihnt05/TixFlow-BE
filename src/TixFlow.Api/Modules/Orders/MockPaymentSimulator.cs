using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TixFlow.Domain.Orders;
using TixFlow.Infrastructure.Persistence;

namespace TixFlow.Api.Modules.Orders;

public sealed class MockPaymentSimulator(
    IServiceScopeFactory scopeFactory,
    ILogger<MockPaymentSimulator> logger)
    : BackgroundService
{
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
                TixFlowDbContext db = scope.ServiceProvider.GetRequiredService<TixFlowDbContext>();
                var job = await db.OutboxMessages.AsNoTracking()
                    .Where(x => x.Type == "MockPaymentRequested" && x.ProcessedAtUtc == null)
                    .OrderBy(x => x.OccurredAtUtc)
                    .Select(x => new { x.Id, x.Payload })
                    .FirstOrDefaultAsync(stoppingToken);
                if (job is null)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(300), stoppingToken);
                    continue;
                }

                await ProcessJobAsync(db, job.Id, job.Payload, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                logger.LogWarning("Mock payment simulator will retry ({FailureType}).", exception.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
    }

    private static async Task ProcessJobAsync(
        TixFlowDbContext db,
        Guid jobId,
        string payload,
        CancellationToken stoppingToken)
    {
        OrdersModule.MockPaymentJob? parsed = JsonSerializer.Deserialize<OrdersModule.MockPaymentJob>(
            payload, WebJsonOptions);
        if (parsed is null) throw new InvalidOperationException("Malformed mock payment job.");

        await Task.Delay(TimeSpan.FromMilliseconds(400), stoppingToken);
        OrdersModule.MockOutcome outcome = Enum.Parse<OrdersModule.MockOutcome>(parsed.Outcome, true);
        Payment? payment = await db.Payments.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == parsed.PaymentId, stoppingToken);
        if (payment is not null)
        {
            var callback = new OrdersModule.MockPaymentCallback(
                $"mock-event-{parsed.PaymentId:N}",
                parsed.PaymentId,
                $"mock-txn-{parsed.PaymentId:N}",
                outcome == OrdersModule.MockOutcome.Succeeded ? "Succeeded" : "Failed",
                payment.Amount,
                payment.Currency,
                DateTimeOffset.UtcNow,
                outcome == OrdersModule.MockOutcome.Timeout ? "MOCK_TIMEOUT" : "MOCK_DECLINED");
            await PaymentSettlement.ProcessAsync(db, callback, stoppingToken);
        }

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE outbox_messages SET processed_at_utc = clock_timestamp(), attempt_count = attempt_count + 1 WHERE id = {jobId}",
            stoppingToken);
    }
}
