using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace TixFlow.Api.Authentication;

internal static class JwtBearerConfiguration
{
    public static void ConfigureUserJwtBearer(
        JwtBearerOptions options,
        string authority,
        string metadata,
        string audience,
        bool isDevelopment)
    {
        options.Authority = authority;
        options.MetadataAddress = metadata;
        options.RequireHttpsMetadata = !isDevelopment;
        options.MapInboundClaims = false;
        options.SaveToken = false;
        options.IncludeErrorDetails = isDevelopment;
        options.TokenValidationParameters = CreateValidationParameters(
            authority, audience, TokenClaims.Username, TokenClaims.Roles);
        options.Events = new JwtBearerEvents
        {
            OnAuthenticationFailed = context =>
            {
                ILogger logger = context.HttpContext.RequestServices
                    .GetRequiredService<ILoggerFactory>()
                    .CreateLogger("TixFlow.Api.Authentication");
                // Exception messages can contain token data. Log only the failure type and route.
                logger.LogWarning("JWT authentication failed ({FailureType}) for {Path}",
                    context.Exception.GetType().Name, context.Request.Path);
                if (isDevelopment)
                    context.Response.Headers["X-TixFlow-Authentication-Error"] = context.Exception.GetType().Name;
                return Task.CompletedTask;
            },
            OnTokenValidated = context =>
            {
                if (context.Principal is null || !TokenClaims.HasRequiredIdentityClaims(context.Principal))
                    context.Fail("Valid sub, email and preferred_username claims are required.");
                return Task.CompletedTask;
            }
        };
    }

    public static void ConfigureMockCallbackJwtBearer(
        JwtBearerOptions options,
        string authority,
        string metadata,
        string callbackAudience,
        bool isDevelopment)
    {
        options.Authority = authority;
        options.MetadataAddress = metadata;
        options.RequireHttpsMetadata = !isDevelopment;
        options.MapInboundClaims = false;
        options.TokenValidationParameters = CreateValidationParameters(authority, callbackAudience);
    }

    private static TokenValidationParameters CreateValidationParameters(
        string authority,
        string audience,
        string? nameClaimType = null,
        string? roleClaimType = null)
    {
        var parameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            RequireSignedTokens = true,
            ValidateIssuer = true,
            ValidIssuer = authority,
            // Keep issuer validation fixed to the public URL even when discovery is internal.
            IssuerValidator = (issuer, _, _) => string.Equals(issuer, authority, StringComparison.Ordinal)
                ? issuer : throw new SecurityTokenInvalidIssuerException("Unexpected token issuer."),
            ValidateAudience = true,
            RequireAudience = true,
            ValidAudience = audience,
            IgnoreTrailingSlashWhenValidatingAudience = false,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.FromSeconds(30),
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256]
        };

        if (nameClaimType is not null) parameters.NameClaimType = nameClaimType;
        if (roleClaimType is not null) parameters.RoleClaimType = roleClaimType;
        return parameters;
    }
}
