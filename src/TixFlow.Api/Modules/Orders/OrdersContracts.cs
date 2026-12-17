namespace TixFlow.Api.Modules.Orders;

public static partial class OrdersModule
{
    public sealed record MockPaymentRequest(string Outcome);

    public sealed record MockPaymentCallback(
        string ProviderEventId,
        Guid PaymentId,
        string ProviderTransactionId,
        string Outcome,
        decimal Amount,
        string Currency,
        DateTimeOffset OccurredAtUtc,
        string? FailureReason = null);

    public sealed record SettlementReceipt(string Disposition, string? Reason);

    public sealed record MockPaymentJob(Guid PaymentId, string Outcome);

    public enum MockOutcome
    {
        Succeeded,
        Failed,
        Timeout
    }
}
