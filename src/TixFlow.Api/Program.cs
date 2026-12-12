using System.Net;
using Prometheus;
using Serilog;
using Serilog.Formatting.Json;
using TixFlow.Api.Authentication;
using TixFlow.Api.Modules.Assistant;
using TixFlow.Api.Modules.Booking;
using TixFlow.Api.Modules.Events;
using TixFlow.Api.Modules.Orders;
using TixFlow.Api.Modules.Tickets;
using TixFlow.Api.Modules.Users;
using TixFlow.Api.Modules.WaitingRoom;
using TixFlow.Api.Performance;
using TixFlow.Api.Startup;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.Host.UseSerilog((_, configuration) => configuration
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning)
    .Enrich.FromLogContext().WriteTo.Console(new JsonFormatter()));
builder.WebHost.ConfigureKestrel(options => builder.Configuration.GetSection("Kestrel:Limits").Bind(options.Limits));

builder.Services.AddTixFlowApiServices(builder.Configuration, builder.Environment);

WebApplication app = builder.Build();
// Fail startup for an invalid configured shadow model instead of retrying inside the admission loop.
_ = app.Services.GetRequiredService<TixFlow.Application.WaitingRoom.ITrafficForecaster>();
// Direct deployments ignore forwarding headers. Enable only with an explicit trusted proxy.
if (IPAddress.TryParse(app.Configuration["ReverseProxy:KnownProxy"], out _)) app.UseForwardedHeaders();
app.Use(async (context, next) =>
{
    context.Response.Headers["X-TixFlow-Instance"] = Environment.MachineName;
    await next(context);
});

// Match endpoint metadata before CORS, authentication and authorization.
app.UseRouting();
if (app.Configuration.GetValue<bool>("Monitoring:Enabled")) app.UseHttpMetrics();
// Only log route templates and server-generated correlation IDs, never query strings or bodies.
app.Use(async (context, next) =>
{
    var started = System.Diagnostics.Stopwatch.StartNew();
    context.Response.Headers["X-Correlation-ID"] = context.TraceIdentifier;
    using (Serilog.Context.LogContext.PushProperty("CorrelationId", context.TraceIdentifier))
    {
        try { await next(context); }
        finally
        {
            Log.Information("HTTP {Method} {Route} responded {StatusCode} in {ElapsedMs} ms",
                context.Request.Method,
                (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched",
                context.Response.StatusCode, started.Elapsed.TotalMilliseconds);
        }
    }
});
app.UseCors("Frontend");
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
// Only authorized protected requests reach local profile/status checks, before the handler.
app.UseMiddleware<LocalUserMiddleware>();
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "TixFlow API v1");
        options.OAuthClientId("tixflow-swagger");
        options.OAuthUsePkce();
        options.OAuthScopes("openid", "profile", "email");
    });
}
app.MapHealthChecks("/health");
app.MapHealthChecks("/health/ready");
app.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = _ => false
});
// Scrape endpoint exists only when enabled and is excluded from the public Nginx routes.
if (app.Configuration.GetValue<bool>("Monitoring:Enabled"))
    app.MapMetrics("/internal/metrics");

RouteGroupBuilder api = app.MapGroup("/api/v1");
if (app.Environment.IsDevelopment()) api.MapDevelopmentLogin();
api.MapGet("/system/info", (IHostEnvironment environment) => Results.Ok(new
{
    application = "TixFlow.Api",
    version = "0.2.0",
    environment = environment.EnvironmentName,
    utcNow = DateTimeOffset.UtcNow
}));

api.MapEventsModule();
api.MapCatalogManagementModule();
api.MapInventoryModule();
api.MapBookingModule();
api.MapOrdersModule();
api.MapTicketsModule();
api.MapWaitingRoomModule();
api.MapWaitingRoomManagement();
api.MapAssistantModule();
api.MapUsersModule();
api.MapOperations();

app.Run();

public partial class Program
{
}
