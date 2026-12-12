using System.Threading.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace TixFlow.Api.Modules.Assistant;

public static class AssistantModule
{
    public static IServiceCollection AddAssistant(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<AssistantOptions>().Bind(config.GetSection("Assistant"))
            .Validate(o => o.Provider is "OpenAI" or "Disabled", "Assistant provider must be OpenAI or Disabled.")
            .Validate(o => o.TimeoutSeconds is >= 1 and <= 120 && o.MaxToolCalls is >= 1 and <= 12
                && o.MaxOutputTokens is >= 100 and <= 4000 && o.RequestsPerMinute is >= 1 and <= 60, "Invalid assistant limits.")
            .Validate(o => Uri.TryCreate(o.BookingApiBaseUrl, UriKind.Absolute, out Uri? uri)
                && (uri.Scheme == "https" || (uri.Scheme == "http" && uri.IsLoopback))
                && string.IsNullOrEmpty(uri.UserInfo) && uri.AbsolutePath == "/" && string.IsNullOrEmpty(uri.Query),
                "Booking API must use HTTPS or loopback HTTP, with no path, query or credentials.")
            .ValidateOnStart();

        services.AddHttpContextAccessor();
        services.AddDataProtection().SetApplicationName("TixFlow.Assistant")
            .PersistKeysToFileSystem(new DirectoryInfo(
                config["Assistant:KeyDirectory"] ?? Path.Combine(AppContext.BaseDirectory, "assistant-keys")));

        services.AddSingleton<AssistantTokens>();
        services.AddScoped<AssistantTools>();
        services.AddScoped<IAssistantAudit, AssistantAudit>();
        services.AddScoped<IAssistantProvider, OpenAiAssistantProvider>();
        services.AddHttpClient<IAssistantBookingApi, AssistantBookingApi>((sp, client) =>
        {
            client.BaseAddress = new Uri(sp.GetRequiredService<IOptions<AssistantOptions>>().Value.BookingApiBaseUrl);
            client.Timeout = TimeSpan.FromSeconds(15);
            client.MaxResponseContentBufferSize = 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });

        services.AddRateLimiter(limits =>
        {
            if (!config.GetValue("TrafficLimits:Enabled", true))
            {
                limits.OnRejected = async (context, ct) =>
                {
                    context.HttpContext.Response.StatusCode = 429;
                    context.HttpContext.Response.Headers.CacheControl = "no-store";
                    context.HttpContext.Response.Headers.RetryAfter = "60";
                    await context.HttpContext.Response.WriteAsJsonAsync(
                        new { code = "RATE_LIMITED", detail = "Vui lòng chờ rồi thử lại." }, ct);
                };
            }

            limits.AddPolicy("assistant", context =>
                RateLimitPartition.GetFixedWindowLimiter(context.User.FindFirst("sub")?.Value ?? "anonymous", _ => new()
                {
                    PermitLimit = Math.Clamp(config.GetValue("Assistant:RequestsPerMinute", 10), 1, 60),
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                }));
        });

        return services;
    }

    public static IEndpointRouteBuilder MapAssistantModule(this IEndpointRouteBuilder endpoints)
    {
        RouteGroupBuilder group = endpoints.MapGroup("/assistant").WithTags("Assistant");
        group.MapGet("/status", AssistantHandlers.GetStatus);

        RouteGroupBuilder commands = group.MapGroup("")
            .RequireAuthorization("Customer")
            .RequireRateLimiting("assistant");
        commands.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (AssistantProblem problem)
            {
                return Results.Problem(statusCode: problem.Status, title: problem.Code,
                    detail: problem.Code, extensions: new Dictionary<string, object?> { ["code"] = problem.Code });
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                return Results.Problem(statusCode: 503, title: "BOOKING_UNAVAILABLE",
                    detail: "Chưa nhận được kết quả. Bạn có thể thử xác nhận lại cùng yêu cầu; hệ thống không tạo hold trùng.");
            }
        });

        commands.MapPost("/messages", AssistantHandlers.MessageAsync);
        commands.MapPost("/prepare-hold", AssistantHandlers.PrepareHoldAsync);
        commands.MapPost("/confirm-hold", AssistantHandlers.ConfirmHoldAsync);
        return endpoints;
    }
}
