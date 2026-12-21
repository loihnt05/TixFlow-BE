using System.Net;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using TixFlow.Api.Authentication;
using TixFlow.Api.Modules.Assistant;
using TixFlow.Api.Modules.Booking;
using TixFlow.Api.Modules.Orders;
using TixFlow.Api.Modules.WaitingRoom;
using TixFlow.Api.Performance;
using TixFlow.Application;
using TixFlow.Application.WaitingRoom;
using TixFlow.Infrastructure;
using TixFlow.Infrastructure.Health;

namespace TixFlow.Api.Startup;

internal static class ApiServiceRegistration
{
    public static IServiceCollection AddTixFlowApiServices(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        services.AddApplication();
        services.AddSingleton<CatalogCache>();
        services.AddTrafficLimits(configuration);
        services.AddAssistant(configuration);
        services.AddReverseProxyConfiguration(configuration);
        services.AddInfrastructure(configuration);
        services.AddWaitingRoomServices(configuration);
        services.AddBookingOptions(configuration);
        services.AddHostedService<MockPaymentSimulator>();
        services.AddSingleton(TimeProvider.System);
        services.AddProblemDetails();
        services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        services.Configure<Microsoft.AspNetCore.Mvc.JsonOptions>(options =>
            options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        services.AddIdentityAuthentication(configuration, environment);
        services.AddHttpClient("LoginToken");
        services.AddHealthChecks().AddCheck<PostgresHealthCheck>("postgres");
        services.AddCors(options =>
        {
            options.AddPolicy("Frontend", policy =>
            {
                policy.WithOrigins(configuration["Frontend:Origin"] ?? "http://localhost:3000")
                    .AllowAnyHeader()
                    .AllowAnyMethod();
            });
        });

        return services;
    }

    private static void AddReverseProxyConfiguration(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;
            options.KnownNetworks.Clear();
            options.KnownProxies.Clear();
            if (IPAddress.TryParse(configuration["ReverseProxy:KnownProxy"], out IPAddress? proxy))
                options.KnownProxies.Add(proxy);
        });
    }

    private static void AddWaitingRoomServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<AdmissionTokens>();
        services.AddOptions<WaitingRoomEngineOptions>()
            .Bind(configuration.GetSection(WaitingRoomEngineOptions.SectionName))
            .Validate(value => !value.IsDistributed || value.Distributed.IsValid(out _),
                "DistributedQpid waiting room engine requires valid Nodes and >=32-byte SigningKeys.")
            .ValidateOnStart();
        services.AddHttpClient(DistributedWaitingRoomRouter.HttpClientName, client =>
            client.Timeout = TimeSpan.FromSeconds(10));
        services.AddSingleton<DistributedPassIntentLedger>();
        services.AddSingleton<IDistributedWaitingRoomRouter, DistributedWaitingRoomRouter>();
        services.AddSingleton<DistributedTrafficRegulatorService>();
        services.AddHttpClient("Turnstile", client => client.Timeout = TimeSpan.FromSeconds(5));
        services.AddSingleton<ITurnstileVerifier, TurnstileVerifier>();

        services.AddOptions<WaitingRoomAbuseOptions>()
            .Bind(configuration.GetSection("WaitingRoom:Abuse"))
            .Validate(value => value.SubjectJoinsPerMinute is >= 1 and <= 10000
                && value.IpJoinsPerMinute is >= 1 and <= 100000
                && value.DistinctSubjectsBeforeChallenge is >= 1 and <= 10000
                && value.StatusReadsPerMinute is >= 1 and <= 10000,
                "Waiting room abuse limits are out of range.")
            .ValidateOnStart();

        services.AddOptions<TurnstileOptions>()
            .Bind(configuration.GetSection("WaitingRoom:Turnstile"))
            .Validate(value => !value.Enabled || (!string.IsNullOrWhiteSpace(value.SiteKey)
                && !string.IsNullOrWhiteSpace(value.Secret)),
                "Turnstile requires a site key and secret when enabled.")
            .ValidateOnStart();

        services.AddSingleton<WaitingRoomSaleStateCache>();
        services.AddSingleton<WaitingRoomIdentityCache>();
        services.AddSingleton<PredictiveTrafficStore>();
        services.AddSingleton<ITrafficForecaster>(provider =>
        {
            PredictiveAdmissionOptions options = provider.GetRequiredService<IOptions<PredictiveAdmissionOptions>>().Value;
            return options.ShadowEnabled && !string.IsNullOrWhiteSpace(options.ModelPath)
                ? new LinearTrafficForecaster(options.ModelPath, options.ModelSha256)
                : new BaselineTrafficForecaster();
        });

        services.AddOptions<PredictiveAdmissionOptions>()
            .Bind(configuration.GetSection("WaitingRoom:Predictive"))
            .Validate(value => value.AlertJoinsPerSecond is >= 1 and <= 100000
                && value.MinimumObservedJoins is >= 1 and <= 100000,
                "Predictive waiting room thresholds are out of range.")
            .Validate(value => string.IsNullOrEmpty(value.ModelSha256)
                || (!string.IsNullOrWhiteSpace(value.ModelPath)
                    && Regex.IsMatch(value.ModelSha256, "\\A[0-9a-fA-F]{64}\\z")),
                "Predictive model SHA-256 must be 64 hexadecimal characters and requires a model path.")
            .Validate(value => !value.ShadowEnabled || string.IsNullOrWhiteSpace(value.ModelPath)
                || !string.IsNullOrWhiteSpace(value.ModelSha256),
                "A shadow forecast model path requires its reviewed SHA-256 checksum.")
            .Validate(value => value.MinimumObservedHolds is >= 20 and <= 100000
                && (!value.BoundedAutoEnabled || (value.ShadowEnabled
                    && !string.IsNullOrWhiteSpace(value.ModelPath)
                    && !string.IsNullOrWhiteSpace(value.ModelSha256)
                    && value.CanarySessionIds is { Length: >= 1 and <= 10 }
                    && value.CanarySessionIds.All(id => id != Guid.Empty)
                    && value.CanarySessionIds.Distinct().Count() == value.CanarySessionIds.Length)),
                "Bounded auto requires shadow mode, a pinned model and 1-10 distinct canary sessions; minimum Hold samples must be at least 20.")
            .ValidateOnStart();

        services.AddHostedService<WaitingRoomController>();
    }

    private static void AddBookingOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<BookingOptions>()
            .Bind(configuration.GetSection(BookingOptions.SectionName))
            .Validate(options => options.HoldDurationMinutes is >= 1 and <= 60,
                "Booking hold duration must be between 1 and 60 minutes.")
            .Validate(options => options.LockTimeoutSeconds is >= 1 and <= 30,
                "Booking lock timeout must be between 1 and 30 seconds.")
            .Validate(options => options.IdempotencyRetentionHours is >= 1 and <= 168,
                "Booking idempotency retention must be between 1 and 168 hours.")
            .ValidateOnStart();
    }
}
