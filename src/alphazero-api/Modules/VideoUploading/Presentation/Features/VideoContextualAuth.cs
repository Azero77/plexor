using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using ErrorOr;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.VideoUploading.Presentation.Features;

internal static class VideoContextualAuth
{
    public const string ContextResourceArnHeader = "X-Context-Resource-Arn";

    public static RouteHandlerBuilder AccessControlWithContext(
        this RouteHandlerBuilder builder,
        string action,
        Func<HttpContext, Guid, ResourceArn> targetArnFactory,
        bool isMutating = false)
    {
        var requirement = new AccessControlWithTenantRequirement(action, (req, tenantId) => targetArnFactory((HttpContext)req, tenantId));

        return builder.WithMetadata(requirement)
            .AddEndpointFilter(async (invocationContext, next) =>
            {
                var httpContext = invocationContext.HttpContext;
                var contextHint = httpContext.Request.Headers[ContextResourceArnHeader].FirstOrDefault();

                var authFailure = await AuthorizeAsync(
                    httpContext,
                    action,
                    contextHint,
                    tenantId => targetArnFactory(httpContext, tenantId).ToString(),
                    isMutating,
                    requireContainerHint: false,
                    httpContext.RequestAborted);

                return authFailure ?? await next(invocationContext);
            });
    }

    public static Task<IResult?> AuthorizeUploadAsync(
        HttpContext httpContext,
        string? targetResourceArn,
        CancellationToken ct) =>
        AuthorizeAsync(
            httpContext,
            Permissions.Video.Upload.Name,
            targetResourceArn,
            targetArnFactory: null,
            isMutating: false,
            requireContainerHint: !string.IsNullOrWhiteSpace(targetResourceArn),
            ct);

    private static async Task<IResult?> AuthorizeAsync(
        HttpContext httpContext,
        string requiredPermission,
        string? contextResourceArn,
        Func<Guid, string>? targetArnFactory,
        bool isMutating,
        bool requireContainerHint,
        CancellationToken ct)
    {
        if (httpContext.User?.Identity?.IsAuthenticated != true)
            return Results.Unauthorized();

        var authProvider = httpContext.RequestServices.GetRequiredService<IAuthorizationContextProvider>();
        var evaluator = httpContext.RequestServices.GetRequiredService<IPolicyEvaluatorService>();
        var tenantProvider = httpContext.RequestServices.GetRequiredService<ITenantProvider>();
        var contextualRouter = httpContext.RequestServices.GetRequiredService<IContextualAuthorizationRouter>();

        var authResult = authProvider.Get(ct);
        if (authResult.IsError)
            return Error.Forbidden("Access.Denied", "Access denied.").ToErrorResult();

        var authContext = authResult.Value;
        if (authContext is null || string.IsNullOrEmpty(authContext.RequiredPermission))
            return Error.Forbidden("Access.Denied", "Access denied.").ToErrorResult();

        var tenantId = authContext.TenantId ?? tenantProvider.GetTenant();
        if (!tenantId.HasValue || tenantId.Value == Guid.Empty)
            return Error.Forbidden("Access.Denied", "Tenant context is required.").ToErrorResult();

        // Cross-tenant spoofing guard runs before flat evaluation (even for tenant-wide admins).
        var isTenantRootHint = false;
        if (!string.IsNullOrWhiteSpace(contextResourceArn))
        {
            if (!ResourceArn.TryParse(contextResourceArn, out var contextArn))
                return Error.Validation("Access.InvalidContextArn", "Invalid context resource ARN format.").ToErrorResult();

            if (!Guid.TryParse(contextArn.TenantIdString, out var contextTenantId) || contextTenantId != tenantId.Value)
                return Error.Forbidden("Access.Denied", "Context resource ARN does not belong to the caller's tenant.").ToErrorResult();

            if (requireContainerHint)
            {
                var segments = contextArn.ResourcePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length != 3 || !Guid.TryParse(segments[2], out var containerId) || containerId == Guid.Empty)
                    return Error.Validation("Video.InvalidTargetContainer", "TargetResourceArn must reference a valid container resource.").ToErrorResult();

                // A tenant ARN (tenants/tenant/{tid}) matching callerTenantId is tenant-wide flat auth, not a container route.
                isTenantRootHint = string.Equals(segments[0], "tenants", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(segments[1], "tenant", StringComparison.OrdinalIgnoreCase);
            }
        }

        var routeContext = !string.IsNullOrWhiteSpace(contextResourceArn) && !isTenantRootHint;
        var flatResult = await evaluator.Authorize(authContext);
        if (flatResult.IsError)
        {
            // Contextual fallback runs ONLY on implicit deny, never after an explicit Deny.
            if (flatResult.FirstError.Code == "Access.ExplicitDeny" || !routeContext)
                return flatResult.Errors.ToMinimalResult();
        }

        if (routeContext && (flatResult.IsError || requireContainerHint))
        {
            var targetArn = targetArnFactory?.Invoke(tenantId.Value);
            var routerResult = await contextualRouter.AuthorizeAsync(
                new AuthorizeContextualActionRequest(
                    tenantId.Value,
                    authContext.Id,
                    authContext.AuthenticationMethod,
                    contextResourceArn,
                    targetArn,
                    requiredPermission,
                    isMutating),
                ct);

            if (routerResult.IsError)
                return routerResult.Errors.ToMinimalResult();

            if (!routerResult.Value.Allowed)
            {
                return routerResult.Value.IsSharedAcrossContainers
                    ? Error.Conflict(routerResult.Value.ErrorCode ?? "Resource.SharedAcrossContainers", "Resource is shared across multiple containers.").ToErrorResult()
                    : Error.Forbidden(routerResult.Value.ErrorCode ?? "Access.Denied", "Access denied.").ToErrorResult();
            }
        }

        var lifecycleFailure = await TenantLifecyclePreprocessor.CheckAsync(httpContext, ct);
        return lifecycleFailure is not null
            ? lifecycleFailure.Value.Errors.ToMinimalResult()
            : null;
    }

    private static IResult ToErrorResult(this Error error) =>
        new List<Error> { error }.ToMinimalResult();
}
