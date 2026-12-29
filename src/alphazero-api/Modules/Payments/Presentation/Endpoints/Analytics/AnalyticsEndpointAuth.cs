using System.Security.Claims;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using ErrorOr;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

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

        var requirements = new List<(string Permission, ResourceArn Resource)>();
        if (tenantScope is { } scopedTenantId)
            requirements.Add(("payments:ViewAnalytics", ResourceArn.ForTenant(scopedTenantId)));

        requirements.Add(("payments:ViewPlatformAnalytics", ResourceArn.AppUrn));
        if (allowIssueRefund)
            requirements.Add(("payments:IssueRefund", ResourceArn.AppUrn));

        var authService = new ResourceAuthorizationService(
            httpContext.RequestServices.GetRequiredService<IAuthorizationContextProvider>(),
            httpContext.RequestServices.GetRequiredService<IPolicyEvaluatorService>());

        var decision = await authService.AuthorizeAnyAsync(requirements, ct);
        if (!decision.IsError)
            return tenantScope;

        return Error.Forbidden(
            "Access.Denied",
            allowIssueRefund
                ? "Missing payments:ViewAnalytics (tenant-scoped), payments:ViewPlatformAnalytics, or payments:IssueRefund permission."
                : "Missing payments:ViewAnalytics (tenant-scoped) or payments:ViewPlatformAnalytics permission.");
    }
}
