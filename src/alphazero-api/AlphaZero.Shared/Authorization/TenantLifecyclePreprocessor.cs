using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using ErrorOr;
using FastEndpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Shared.Authorization;

/// <summary>
/// FastEndpoints global pre-processor enforcing ADR-0017 D1.7 on Academy-plane requests:
/// rejects <c>Suspended</c> Academies with <c>403 Tenant.Suspended</c> and unknown/deactivated
/// Academies with <c>404 Tenant.NotFound</c>. Only platform-plane routes (<c>/tenants/**</c>
/// and <see cref="GlobalAccessControlRequirement"/> endpoints targeting <c>platform</c> or
/// <c>tenant</c> ARNs) remain exempt so operators can inspect and reactivate suspended Academies.
/// </summary>
public sealed class TenantLifecyclePreprocessor : IGlobalPreProcessor
{
    public async Task PreProcessAsync(IPreProcessorContext context, CancellationToken ct)
    {
        var httpContext = context.HttpContext;
        if (httpContext.Response.HasStarted)
            return;

        var endpoint = httpContext.GetEndpoint();
        if (endpoint is null)
            return;

        if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            return;

        if (httpContext.Request.Path.StartsWithSegments("/tenants"))
            return;

        var globalRequirement = endpoint.Metadata.GetMetadata<GlobalAccessControlRequirement>();
        if (globalRequirement is not null && IsPlatformResource(globalRequirement, context.Request))
            return;

        var tenantProvider = httpContext.RequestServices.GetRequiredService<ITenantProvider>();
        var tenantId = tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
            return;

        var guard = httpContext.RequestServices.GetService<ITenantLifecycleGuard>();
        if (guard is null)
            return;

        var result = await guard.EnsureActiveAsync(tenantId.Value, ct);
        if (!result.IsError)
            return;

        var statusCode = result.FirstError.Type == ErrorType.Forbidden
            ? StatusCodes.Status403Forbidden
            : StatusCodes.Status404NotFound;

        var body = UnifiedErrorBody.From(result.Errors, statusCode);
        await httpContext.Response.SendAsync(body, statusCode, cancellation: ct);
    }

    private static bool IsPlatformResource(GlobalAccessControlRequirement requirement, object? request)
    {
        if (request is null)
            return false;

        ResourceArn arn;
        try
        {
            arn = requirement.resourceArnFactory(request);
        }
        catch (InvalidCastException)
        {
            return false;
        }

        return string.Equals(arn.Service, "platform", StringComparison.OrdinalIgnoreCase)
            || string.Equals(arn.Service, "tenant", StringComparison.OrdinalIgnoreCase);
    }
}
