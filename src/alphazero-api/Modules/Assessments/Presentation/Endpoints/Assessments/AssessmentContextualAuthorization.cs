using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using ErrorOr;
using FastEndpoints;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Assessments.Presentation.Endpoints.Assessments;

internal static class AssessmentContextualAuthorization
{
    internal const string ContextHeaderName = "X-Context-Resource-Arn";

    internal static async Task<bool> AuthorizeAsync(
        IEndpoint endpoint,
        string requiredPermission,
        Func<Guid, ResourceArn> flatResourceFactory,
        string? contextResourceArn,
        Func<Guid, ResourceArn>? targetArnFactory,
        bool isMutating,
        bool validateContextWhenFlatAllowed,
        CancellationToken ct)
    {
        var services = endpoint.HttpContext.RequestServices;
        var contextProvider = services.GetRequiredService<IAuthorizationContextProvider>();
        var evaluator = services.GetRequiredService<IPolicyEvaluatorService>();

        var contextResult = contextProvider.Get(ct);
        if (contextResult.IsError
            || contextResult.Value is null
            || string.IsNullOrWhiteSpace(contextResult.Value.AuthenticationMethod)
            || contextResult.Value.TenantId is not { } tenantId
            || tenantId == Guid.Empty)
        {
            await endpoint.SendErrorResponseAsync(
                [Error.Forbidden("Access.Denied", "Access denied.")], ct);
            return false;
        }

        var authContext = contextResult.Value;
        var normalizedContextArn = string.IsNullOrWhiteSpace(contextResourceArn)
            ? null
            : contextResourceArn.Trim();

        // Cross-tenant spoofing guard runs before flat or contextual evaluation, even for tenant-wide admins.
        if (normalizedContextArn is not null)
        {
            if (!ResourceArn.TryParse(normalizedContextArn, out var parsedContext))
            {
                await endpoint.SendErrorResponseAsync(
                    [Error.Validation("Access.InvalidContextArn", "Invalid context resource ARN format.")], ct);
                return false;
            }

            if (!Guid.TryParse(parsedContext.TenantIdString, out var contextTenantId) || contextTenantId != tenantId)
            {
                await endpoint.SendErrorResponseAsync(
                    [Error.Forbidden("Access.Denied", "Context resource ARN does not belong to the caller's tenant.")], ct);
                return false;
            }
        }

        var flatResource = flatResourceFactory(tenantId);
        var flatDecision = await evaluator.Authorize(authContext.ForResource(requiredPermission, flatResource));

        if (!flatDecision.IsError)
        {
            if (!validateContextWhenFlatAllowed || normalizedContextArn is null)
                return true;

            return await EvaluateContextualAsync(
                endpoint,
                services,
                tenantId,
                authContext,
                normalizedContextArn,
                targetArnFactory?.Invoke(tenantId),
                requiredPermission,
                isMutating: false,
                ct);
        }

        // Contextual fallback runs only on implicit deny, never on explicit Deny.
        if (flatDecision.Errors.Any(e => e.Code == "Access.ExplicitDeny"))
        {
            await endpoint.SendErrorResponseAsync(flatDecision.Errors, ct);
            return false;
        }

        if (normalizedContextArn is null)
        {
            await endpoint.SendErrorResponseAsync(flatDecision.Errors, ct);
            return false;
        }

        return await EvaluateContextualAsync(
            endpoint,
            services,
            tenantId,
            authContext,
            normalizedContextArn,
            targetArnFactory?.Invoke(tenantId),
            requiredPermission,
            isMutating,
            ct);
    }

    private static async Task<bool> EvaluateContextualAsync(
        IEndpoint endpoint,
        IServiceProvider services,
        Guid tenantId,
        AuthorizationContext authContext,
        string contextResourceArn,
        ResourceArn? targetArn,
        string requiredPermission,
        bool isMutating,
        CancellationToken ct)
    {
        var router = services.GetRequiredService<IContextualAuthorizationRouter>();
        var result = await router.AuthorizeAsync(
            new AuthorizeContextualActionRequest(
                tenantId,
                authContext.Id,
                authContext.AuthenticationMethod,
                contextResourceArn,
                targetArn?.ToString(),
                requiredPermission,
                isMutating),
            ct);

        if (result.IsError)
        {
            int? statusCode = result.FirstError.NumericType == 503 ? 503 : null;
            await endpoint.SendErrorResponseAsync(result.Errors, statusCode, ct);
            return false;
        }

        var response = result.Value;
        if (response.Allowed)
            return true;

        if (response.IsSharedAcrossContainers || response.ErrorCode == "Resource.SharedAcrossContainers")
        {
            await endpoint.SendErrorResponseAsync(
                [Error.Conflict("Resource.SharedAcrossContainers",
                    "This resource is shared across multiple containers and cannot be modified through a single container context.")],
                ct);
            return false;
        }

        await endpoint.SendErrorResponseAsync(
            [Error.Forbidden(response.ErrorCode ?? "Access.Denied", "Access denied.")], ct);
        return false;
    }
}
