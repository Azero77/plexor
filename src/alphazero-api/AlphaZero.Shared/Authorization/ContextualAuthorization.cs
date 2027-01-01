using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Shared.Authorization;

public static class ContextualAuthorizationConstants
{
    public const string ContextResourceArnHeader = "X-Context-Resource-Arn";
    public const string ExplicitDenyErrorCode = "Access.ExplicitDeny";
    public const string InvalidContextArnErrorCode = "Access.InvalidContextArn";
    public const string InvalidTargetContainerErrorCode = "Access.InvalidTargetContainer";
    public const string SharedAcrossContainersErrorCode = "Resource.SharedAcrossContainers";
}

public sealed record AuthorizeContextualActionRequest(
    Guid TenantId,
    Guid? UserId,
    string AuthenticationMethod,
    string ContextResourceArn,   // Untrusted lookup hint (e.g. az:course:{tid}:courses/course/{courseId})
    string? TargetResourceArn,   // Null on Create/Upload; server-derived flat ARN on existing resources
    string RequiredPermission,   // Hardcoded by owning endpoint (never client-supplied)
    bool IsMutating = false);    // True for Edit/Publish/Archive/Delete (shared-asset protection)

public sealed record AuthorizeContextualActionResponse(
    bool Allowed,
    string? ErrorCode = null,
    bool IsSharedAcrossContainers = false);

public interface IContextualAuthorizationRouter
{
    Task<ErrorOr<AuthorizeContextualActionResponse>> AuthorizeAsync(
        AuthorizeContextualActionRequest request,
        CancellationToken cancellationToken = default);
}

public sealed class ContextualAuthorizationRouter(
    IBus moduleBus,
    ILogger<ContextualAuthorizationRouter> logger)
    : IContextualAuthorizationRouter
{
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    public async Task<ErrorOr<AuthorizeContextualActionResponse>> AuthorizeAsync(
        AuthorizeContextualActionRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.TenantId == Guid.Empty)
            return Error.Forbidden("Access.Denied", "Tenant is required.");

        if (!ResourceArn.TryParse(request.ContextResourceArn, out var contextArn))
            return Error.Validation(ContextualAuthorizationConstants.InvalidContextArnErrorCode, "Invalid context resource ARN format.");

        if (!Guid.TryParse(contextArn.TenantIdString, out var contextTenantId) || contextTenantId != request.TenantId)
            return Error.Forbidden("Access.Denied", "Context resource ARN does not belong to the caller's tenant.");

        if (request.TargetResourceArn is not null)
        {
            if (!ResourceArn.TryParse(request.TargetResourceArn, out var targetArn))
                return Error.Validation("Access.InvalidTargetArn", "Invalid target resource ARN format.");

            if (!Guid.TryParse(targetArn.TenantIdString, out var targetTenantId) || targetTenantId != request.TenantId)
                return Error.Forbidden("Access.Denied", "Target resource ARN does not belong to the caller's tenant.");
        }

        var moduleKey = contextArn.ResourcePath.Split('/')[0];
        if (string.IsNullOrWhiteSpace(moduleKey))
            return Error.Validation(ContextualAuthorizationConstants.InvalidContextArnErrorCode, "Context resource ARN is missing a module key.");

        var destination = new Uri($"queue:auth-{moduleKey}");
        try
        {
            var client = moduleBus.CreateRequestClient<AuthorizeContextualActionRequest>(destination, RequestTimeout);
            var response = await client.GetResponse<AuthorizeContextualActionResponse>(request, cancellationToken);
            return response.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex,
                "Contextual authorization failed or timed out for destination {Destination}, tenant {TenantId}, permission {Permission}.",
                destination, request.TenantId, request.RequiredPermission);
            return Error.Custom(503, "ContextualAuthorization.Unavailable", "Contextual authorization service is temporarily unavailable.");
        }
    }
}

public static class ContextualAuthorizationHelper
{
    public static async Task<List<Error>?> AuthorizeAsync(
        IServiceProvider services,
        string requiredPermission,
        Func<Guid, ResourceArn> flatResourceFactory,
        string? contextResourceArn,
        Func<Guid, string>? targetArnFactory,
        bool isMutating,
        bool requireContainerHint,
        bool validateContextWhenFlatAllowed,
        CancellationToken ct)
    {
        var authProvider = services.GetRequiredService<IAuthorizationContextProvider>();
        var evaluator = services.GetRequiredService<IPolicyEvaluatorService>();
        var tenantProvider = services.GetRequiredService<ITenantProvider>();
        var router = services.GetRequiredService<IContextualAuthorizationRouter>();

        var authResult = authProvider.Get(ct);
        if (authResult.IsError || authResult.Value is null || string.IsNullOrWhiteSpace(authResult.Value.AuthenticationMethod))
            return [Error.Forbidden("Access.Denied", "Access denied.")];

        var authContext = authResult.Value;
        var tenantId = authContext.TenantId ?? tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
            return [Error.Forbidden("Access.Denied", "Tenant context is required.")];

        var normalizedContextArn = string.IsNullOrWhiteSpace(contextResourceArn)
            ? null
            : contextResourceArn.Trim();

        // Cross-tenant spoofing guard & Create/Upload container-shape check run before flat or contextual evaluation.
        var isTenantRootHint = false;
        if (normalizedContextArn is not null)
        {
            if (!ResourceArn.TryParse(normalizedContextArn, out var contextArn))
                return [Error.Validation(ContextualAuthorizationConstants.InvalidContextArnErrorCode, "Invalid context resource ARN format.")];

            if (!Guid.TryParse(contextArn.TenantIdString, out var contextTenantId) || contextTenantId != tenantId.Value)
                return [Error.Forbidden("Access.Denied", "Context resource ARN does not belong to the caller's tenant.")];

            if (requireContainerHint && !TryValidateContainerHint(contextArn, out isTenantRootHint))
                return [Error.Validation(ContextualAuthorizationConstants.InvalidTargetContainerErrorCode, "TargetResourceArn must reference a valid container resource.")];
        }

        var flatResult = await evaluator.Authorize(authContext.ForResource(requiredPermission, flatResourceFactory(tenantId.Value)));
        if (flatResult.IsError)
        {
            // Contextual fallback runs ONLY on implicit deny, never after an explicit Deny.
            var hasExplicitDeny = flatResult.Errors.Any(e => e.Code == ContextualAuthorizationConstants.ExplicitDenyErrorCode);
            if (hasExplicitDeny || normalizedContextArn is null || isTenantRootHint)
                return flatResult.Errors;
        }

        if (normalizedContextArn is not null && !isTenantRootHint && (flatResult.IsError || validateContextWhenFlatAllowed))
        {
            var routerResult = await router.AuthorizeAsync(
                new AuthorizeContextualActionRequest(
                    tenantId.Value,
                    authContext.Id,
                    authContext.AuthenticationMethod,
                    normalizedContextArn,
                    targetArnFactory?.Invoke(tenantId.Value),
                    requiredPermission,
                    isMutating),
                ct);

            if (routerResult.IsError)
                return routerResult.Errors;

            if (!routerResult.Value.Allowed)
            {
                return routerResult.Value.IsSharedAcrossContainers
                    || routerResult.Value.ErrorCode == ContextualAuthorizationConstants.SharedAcrossContainersErrorCode
                    ? [Error.Conflict(
                        routerResult.Value.ErrorCode ?? ContextualAuthorizationConstants.SharedAcrossContainersErrorCode,
                        "This resource is shared across multiple containers and cannot be modified through a single container context.")]
                    : [Error.Forbidden(routerResult.Value.ErrorCode ?? "Access.Denied", "Access denied.")];
            }
        }

        return null;
    }

    internal static bool TryValidateContainerHint(ResourceArn contextArn, out bool isTenantRootHint)
    {
        isTenantRootHint = false;
        var segments = contextArn.ResourcePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 3 || !Guid.TryParse(segments[2], out var containerId) || containerId == Guid.Empty)
            return false;

        if (string.Equals(segments[0], "tenants", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[1], "tenant", StringComparison.OrdinalIgnoreCase))
        {
            isTenantRootHint = true;
            return true;
        }

        return string.Equals(segments[0], "courses", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[1], "course", StringComparison.OrdinalIgnoreCase);
    }
}
