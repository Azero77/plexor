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

        var lifecycleFailure = await CheckAsync(httpContext, ct, request: context.Request, checkExemptions: false);
        if (lifecycleFailure is not null)
        {
            var body = UnifiedErrorBody.From(lifecycleFailure.Value.Errors, lifecycleFailure.Value.StatusCode);
            await httpContext.Response.SendAsync(body, lifecycleFailure.Value.StatusCode, cancellation: ct);
        }
    }

    public static async Task<(int StatusCode, List<Error> Errors)?> CheckAsync(
        HttpContext httpContext,
        CancellationToken ct,
        object? request = null,
        bool checkExemptions = true,
        Guid? tenantIdOverride = null)
    {
        if (httpContext.Response.HasStarted)
            return null;

        if (checkExemptions)
        {
            var endpoint = httpContext.GetEndpoint();
            if (endpoint is not null)
            {
                if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
                    return null;

                if (httpContext.Request.Path.StartsWithSegments("/tenants"))
                    return null;

                var globalRequirement = endpoint.Metadata.GetMetadata<GlobalAccessControlRequirement>();
                if (globalRequirement is not null && IsPlatformResource(globalRequirement, request ?? httpContext))
                    return null;
            }
        }

        var tenantProvider = httpContext.RequestServices.GetService<ITenantProvider>();
        var tenantId = tenantIdOverride ?? tenantProvider?.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
            return null;

        var guard = httpContext.RequestServices.GetService<ITenantLifecycleGuard>();
        if (guard is null)
            return null;

        var result = await guard.EnsureActiveAsync(tenantId.Value, ct);
        if (!result.IsError)
            return null;

        var statusCode = result.FirstError.Type == ErrorType.Forbidden
            ? StatusCodes.Status403Forbidden
            : StatusCodes.Status404NotFound;

        return (statusCode, result.Errors);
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
