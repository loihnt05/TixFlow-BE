namespace TixFlow.Api.Modules.Orders;

public static partial class OrdersModule
{
    public static IEndpointRouteBuilder MapOrdersModule(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/holds/{holdId:guid}/checkout", CheckoutHandlers.CheckoutAsync).RequireAuthorization("Customer");
        endpoints.MapGet("/orders", CheckoutHandlers.ListOrdersAsync).RequireAuthorization("CustomerOrAdmin");
        endpoints.MapGet("/orders/{orderId:guid}", CheckoutHandlers.GetOrderAsync).RequireAuthorization("CustomerOrAdmin");
        endpoints.MapPost("/orders/{orderId:guid}/payments/mock", MockPaymentHandlers.CreateMockPaymentAsync).RequireAuthorization("Customer");
        endpoints.MapGet("/payments/{paymentId:guid}", MockPaymentHandlers.GetPaymentAsync).RequireAuthorization("CustomerOrAdmin");
        endpoints.MapPost("/payment-webhooks/mock", MockPaymentHandlers.ReceiveMockWebhookAsync).RequireAuthorization("MockPaymentService");
        return endpoints;
    }
}
