using System.Security.Claims;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Analytics;

internal static class AnalyticsEndpointAuth
{
    public static async Task<ErrorOr<Guid?>> AuthorizeAndResolveTenantScopeAsync(
        HttpContext httpContext,
        ClaimsPrincipal user,
        Guid? requestedTenantId,
        bool allowImplicitTenantClaim,
        CancellationToken ct,
        bool allowIssueRefund = false)
    {
        var effectiveRequestedTenantId = requestedTenantId;
        var claimTenantId = user.ToTenantUserDTO()?.TenantId ?? user.ToPrincipalDTO()?.TenantId;

        if (allowImplicitTenantClaim
            && (effectiveRequestedTenantId is null || effectiveRequestedTenantId == Guid.Empty)
            && claimTenantId is { } bound && bound != Guid.Empty)
        {
            effectiveRequestedTenantId = bound;
        }

        var scopeResult = PaymentsEndpointContext.ResolveOptionalStaffTenantScope(user, effectiveRequestedTenantId);
        if (scopeResult.IsError)
            return scopeResult.Errors;

        var tenantScope = scopeResult.Value;

        var configuration = httpContext.RequestServices.GetRequiredService<IConfiguration>();
        var env = httpContext.RequestServices.GetService<IHostEnvironment>();
        if (env is not null
            && (env.IsDevelopment() || env.IsEnvironment("Testing"))
            && configuration.GetValue<bool>("Testing:BypassIAM"))
        {
            return tenantScope;
        }

        var evaluator = httpContext.RequestServices.GetRequiredService<IPolicyEvaluatorService>();
        var tenantProvider = httpContext.RequestServices.GetService<ITenantProvider>();
        var headerTenantId = tenantProvider?.GetTenant();

        var principalDto = user.ToPrincipalDTO();
        var tenantUserDto = user.ToTenantUserDTO();
        var authMethod = principalDto is not null ? "Principal" : "TenantUser";
        var actorId = tenantUserDto?.UserId ?? principalDto?.PrincipalId ?? Guid.Empty;

        if (tenantScope is { } scopedTenantId)
        {
            var tenantArn = ResourceArn.ForTenant(scopedTenantId);
            var academyContext = new AuthorizationContext
            {
                Id = actorId,
                TenantId = scopedTenantId,
                ResourceTenantId = tenantArn.TenantIdString,
                AuthenticationMethod = authMethod,
                RequiredPermission = "payments:ViewAnalytics",
                ResourcePath = tenantArn.ResourcePath,
                ResourceType = tenantArn.Service
            };

            var academyDecision = await evaluator.Authorize(academyContext);
            if (!academyDecision.IsError)
                return tenantScope;
        }

        var platformArn = ResourceArn.AppUrn;
        var platformContext = new AuthorizationContext
        {
            Id = actorId,
            TenantId = headerTenantId,
            ResourceTenantId = platformArn.TenantIdString,
            AuthenticationMethod = authMethod,
            RequiredPermission = "payments:ViewPlatformAnalytics",
            ResourcePath = platformArn.ResourcePath,
            ResourceType = platformArn.Service
        };

        var platformDecision = await evaluator.Authorize(platformContext);
        if (!platformDecision.IsError)
            return tenantScope;

        if (allowIssueRefund)
        {
            var refundContext = new AuthorizationContext
            {
                Id = actorId,
                TenantId = headerTenantId,
                ResourceTenantId = platformArn.TenantIdString,
                AuthenticationMethod = authMethod,
                RequiredPermission = "payments:IssueRefund",
                ResourcePath = platformArn.ResourcePath,
                ResourceType = platformArn.Service
            };

            var refundDecision = await evaluator.Authorize(refundContext);
            if (!refundDecision.IsError)
                return tenantScope;
        }

        return Error.Forbidden(
            "Access.Denied",
            allowIssueRefund
                ? "Missing payments:ViewAnalytics (tenant-scoped), payments:ViewPlatformAnalytics, or payments:IssueRefund permission."
                : "Missing payments:ViewAnalytics (tenant-scoped) or payments:ViewPlatformAnalytics permission.");
    }
}
