using System.Security.Claims;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints;

internal static class PaymentsMultiPermissionAuth
{
    public static bool IsBypassEnabled(HttpContext httpContext)
    {
        var configuration = httpContext.RequestServices.GetRequiredService<IConfiguration>();
        var env = httpContext.RequestServices.GetService<IHostEnvironment>();
        return env is not null
            && (env.IsDevelopment() || env.IsEnvironment("Testing"))
            && configuration.GetValue<bool>("Testing:BypassIAM");
    }

    public static async Task<ErrorOr<string>> AuthorizeAnyAsync(
        HttpContext httpContext,
        ClaimsPrincipal user,
        IReadOnlyList<(string Permission, ResourceArn Resource)> requirements,
        CancellationToken ct)
    {
        if (IsBypassEnabled(httpContext))
            return string.Empty;

        var evaluator = httpContext.RequestServices.GetRequiredService<IPolicyEvaluatorService>();
        var tenantProvider = httpContext.RequestServices.GetService<ITenantProvider>();
        var headerTenantId = tenantProvider?.GetTenant();

        var principalDto = user.ToPrincipalDTO();
        var tenantUserDto = user.ToTenantUserDTO();
        var authMethod = principalDto is not null ? "Principal" : "TenantUser";
        var actorId = tenantUserDto?.UserId ?? principalDto?.PrincipalId ?? Guid.Empty;

        foreach (var (permission, resource) in requirements)
        {
            Guid? resourceTenantId = Guid.TryParse(resource.TenantIdString, out var parsedTenantId)
                ? parsedTenantId
                : null;
            var context = new AuthorizationContext
            {
                Id = actorId,
                TenantId = resourceTenantId ?? headerTenantId,
                ResourceTenantId = resource.TenantIdString,
                AuthenticationMethod = authMethod,
                RequiredPermission = permission,
                ResourcePath = resource.ResourcePath,
                ResourceType = resource.Service
            };

            var decision = await evaluator.Authorize(context);
            if (!decision.IsError)
                return permission;
        }

        var names = string.Join(", ", requirements.Select(r => r.Permission).Distinct(StringComparer.Ordinal));
        return Error.Forbidden("Access.Denied", $"Missing required permission (one of: {names}).");
    }
}
