using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using TixFlow.WaitingRoom.Core.Primitives;
using TixFlow.WaitingRoom.Core.Runtime;
using TixFlow.WaitingRoom.Core.Tokens;
using TixFlow.WaitingRoom.Node.Cluster;
using TixFlow.WaitingRoom.Node.Configuration;
using TixFlow.WaitingRoom.Node.Endpoints;

var app = DvwrNodeAppFactory.Create(args);
app.Run();

/// <summary>
/// Reusable factory for constructing a standalone <c>TixFlow.WaitingRoom.Node</c> Kestrel host
/// in production deployments and multi-node integration tests.
/// </summary>
public static class DvwrNodeAppFactory
{
    public static WebApplication Create(
        string[] args,
        Action<NodeRuntimeOptions>? configureOptions = null,
        Action<WebApplicationBuilder>? configureBuilder = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configureBuilder?.Invoke(builder);

        builder.Services.ConfigureHttpJsonOptions(json =>
            json.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        var optionsBuilder = builder.Services.AddOptions<NodeRuntimeOptions>()
            .Bind(builder.Configuration.GetSection(NodeRuntimeOptions.SectionName));
        if (configureOptions is not null)
        {
            optionsBuilder.Configure(configureOptions);
        }

        optionsBuilder
            .Validate(o => o.IsValid(out _), "Invalid DvwrNode runtime configuration.")
            .ValidateOnStart();

        builder.Services.AddHttpClient(HttpClusterDispatcher.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(5);
        });

        builder.Services.AddSingleton<ISimulationClock, SystemSimulationClock>();
        builder.Services.AddSingleton<ITokenSigner>(sp =>
            sp.GetRequiredService<IOptions<NodeRuntimeOptions>>().Value.CreateTokenSigner());
        builder.Services.AddSingleton(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<NodeRuntimeOptions>>().Value;
            return new NodePeerDirectory(new NodeId(opts.NodeId), opts.PublicUrl, opts.Peers);
        });

        builder.Services.AddSingleton<HttpClusterDispatcher>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<HttpClusterDispatcher>());
        builder.Services.AddSingleton<ClusterSessionManager>();
        builder.Services.AddHostedService<NodeTimerHostedService>();
        builder.Services.AddHostedService<NodeBootstrapHostedService>();

        var app = builder.Build();

        app.MapGet("/health", (ClusterSessionManager sessions) => Results.Ok(new
        {
            status = "ok",
            nodeId = sessions.SelfId.Value,
            knownPeers = sessions.Peers.GetOrderedNodeIds().Count,
        }));

        app.MapInternalClusterEndpoints();
        app.MapClusterClientEndpoints();
        app.MapNodeMetricsEndpoints();

        return app;
    }
}

