using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace ConversationSearch.Api;

public static class EntraIdAuthentication
{
    /// <summary>
    /// Entra ID without a secret: the web resource signs the user in (MSAL, SPA registration) and an agent
    /// gets its token through its own connector; the API only validates the bearer token.
    /// Returns false when Auth:ClientId is empty (local development, no login).
    /// </summary>
    public static bool AddEntraIdAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        var clientId = configuration["Auth:ClientId"];
        if (string.IsNullOrWhiteSpace(clientId)) return false;

        var tenantId = configuration["Auth:TenantId"];
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.Authority = $"https://login.microsoftonline.com/{tenantId}/v2.0";
            options.TokenValidationParameters.ValidAudiences = [clientId, $"api://{clientId}"];
            options.TokenValidationParameters.ValidIssuers =
                [$"https://login.microsoftonline.com/{tenantId}/v2.0", $"https://sts.windows.net/{tenantId}/"];
        });
        services.AddAuthorization();
        return true;
    }
}
