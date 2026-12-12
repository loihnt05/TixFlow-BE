using Microsoft.OpenApi.Models;
using TixFlow.Api.Modules.WaitingRoom;

namespace TixFlow.Api.Authentication;

internal static class SwaggerConfiguration
{
    public static IServiceCollection AddTixFlowSwagger(this IServiceCollection services, string authority)
    {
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
                            ["openid"] = "OpenID Connect",
                            ["profile"] = "Name",
                            ["email"] = "Email"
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
            options.OperationFilter<WaitingRoomHoldHeaderOperationFilter>();
        });

        return services;
    }
}
