using Serilog;
using Serilog.Formatting.Json;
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
app.UseTixFlowApiPipeline();
app.MapTixFlowEndpoints();

app.Run();

public partial class Program
{
}
