using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.VideoUploading.Presentation.Features;

internal static class VideoContextualAuth
{
    public const string ContextResourceArnHeader = ContextualAuthorizationConstants.ContextResourceArnHeader;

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
                    tenantId => targetArnFactory(httpContext, tenantId),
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
            ResourceArn.ForTenant,
            targetResourceArn,
            targetArnFactory: null,
            isMutating: false,
            requireContainerHint: !string.IsNullOrWhiteSpace(targetResourceArn),
            ct);

    private static async Task<IResult?> AuthorizeAsync(
        HttpContext httpContext,
        string requiredPermission,
        Func<Guid, ResourceArn> flatResourceFactory,
        string? contextResourceArn,
        Func<Guid, string>? targetArnFactory,
        bool isMutating,
        bool requireContainerHint,
        CancellationToken ct)
    {
        if (httpContext.User?.Identity?.IsAuthenticated != true)
            return Results.Unauthorized();

        var errors = await ContextualAuthorizationHelper.AuthorizeAsync(
            httpContext.RequestServices,
            requiredPermission,
            flatResourceFactory,
            contextResourceArn,
            targetArnFactory,
            isMutating,
            requireContainerHint,
            validateContextWhenFlatAllowed: requireContainerHint,
            ct);

        if (errors is not null)
            return errors.ToMinimalResult();

        var lifecycleFailure = await TenantLifecyclePreprocessor.CheckAsync(httpContext, ct);
        return lifecycleFailure is not null
            ? lifecycleFailure.Value.Errors.ToMinimalResult()
            : null;
    }
}
