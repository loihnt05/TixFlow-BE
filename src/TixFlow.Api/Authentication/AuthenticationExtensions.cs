using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;

namespace TixFlow.Api.Authentication;

public static class AuthenticationExtensions
{
    public const string MockCallbackScheme = "MockCallback";
    public static IServiceCollection AddIdentityAuthentication(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        string authority = (configuration["Authentication:Authority"]
            ?? throw new InvalidOperationException("Authentication:Authority is required.")).TrimEnd('/');
        string metadata = configuration["Authentication:MetadataAddress"]
            ?? $"{authority}/.well-known/openid-configuration";
        string audience = configuration["Authentication:Audience"]
            ?? throw new InvalidOperationException("Authentication:Audience is required.");
        if (!string.Equals(audience, TokenClaims.ApiAudience, StringComparison.Ordinal))
            throw new InvalidOperationException("Authentication:Audience must be tixflow-api.");
        ValidateUrl(authority, environment.IsDevelopment());
        ValidateUrl(metadata, environment.IsDevelopment());

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
            JwtBearerConfiguration.ConfigureUserJwtBearer(
                options, authority, metadata, audience, environment.IsDevelopment()));

        services.AddAuthentication().AddJwtBearer(MockCallbackScheme, options =>
        {
            string callbackAudience = configuration["Authentication:MockCallbackAudience"]
                ?? "tixflow-mock-callback";
            JwtBearerConfiguration.ConfigureMockCallbackJwtBearer(
                options, authority, metadata, callbackAudience, environment.IsDevelopment());
        });
        services.AddAuthorization(options =>
        {
            // RequireAuthorization() and every named business policy share this invariant.
            // Technical Keycloak roles do not count; Admin does not inherit Customer/Organizer.
            AuthorizationPolicy userPolicy = new AuthorizationPolicyBuilder(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => TokenClaims.HasSingleApplicationRole(context.User))
                .Build();
            options.DefaultPolicy = userPolicy;
            foreach (string role in TokenClaims.ApplicationRoles)
                options.AddPolicy(role, policy => policy.Combine(userPolicy).RequireRole(role));
            // RequireRole(a, b) means either role. Combining two named policies would require both.
            options.AddPolicy("OrganizerOrAdmin", policy =>
                policy.Combine(userPolicy).RequireRole("Organizer", "Admin"));
            options.AddPolicy("CustomerOrAdmin", policy =>
                policy.Combine(userPolicy).RequireRole("Customer", "Admin"));
            options.AddPolicy("MockPaymentService", policy => policy
                .AddAuthenticationSchemes(MockCallbackScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => context.User.Claims
                    .Where(claim => claim.Type == "scope")
                    .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    .Contains("payment:callback", StringComparer.Ordinal)));
        });

        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(options =>
        {
            options.SwaggerDoc("v1", new OpenApiInfo { Title = "TixFlow API", Version = "v1" });
            options.AddSecurityDefinition("oidc", new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.OAuth2,
                Flows = new OpenApiOAuthFlows
                {
                    AuthorizationCode = new OpenApiOAuthFlow
                    {
                        AuthorizationUrl = new Uri($"{authority}/protocol/openid-connect/auth"),
                        TokenUrl = new Uri($"{authority}/protocol/openid-connect/token"),
                        Scopes = new Dictionary<string, string>
                        {
                            ["openid"] = "OpenID Connect", ["profile"] = "Name", ["email"] = "Email"
                        }
                    }
                }
            });
            options.AddSecurityDefinition("bearer", new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
                Description = "Paste accessToken from POST /api/v1/auth/login (Development only)."
            });
            options.OperationFilter<AuthorizationOperationFilter>();
            options.OperationFilter<TixFlow.Api.Modules.WaitingRoom.WaitingRoomHoldHeaderOperationFilter>();
        });

        return services;
    }

    private static void ValidateUrl(string value, bool allowHttp)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(allowHttp && uri.Scheme == Uri.UriSchemeHttp)))
            throw new InvalidOperationException("Authentication URLs must use HTTPS outside Development.");
    }
}
