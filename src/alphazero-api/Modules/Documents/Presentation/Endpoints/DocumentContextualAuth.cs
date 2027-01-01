using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Documents.Presentation.Endpoints;

internal static class DocumentContextualAuth
{
    public const string ContextHeaderName = ContextualAuthorizationConstants.ContextResourceArnHeader;

    public static async Task<IResult?> AuthorizeAsync(
        HttpContext httpContext,
        string requiredPermission,
        Func<Guid, ResourceArn> targetArnFactory,
        string? contextResourceArn,
        bool isMutating,
        bool isUpload = false)
    {
        if (httpContext.User?.Identity?.IsAuthenticated != true)
            return Results.Unauthorized();

        var ct = httpContext.RequestAborted;
        var errors = await ContextualAuthorizationHelper.AuthorizeAsync(
            httpContext.RequestServices,
            requiredPermission,
            targetArnFactory,
            contextResourceArn,
            isUpload ? null : tenantId => targetArnFactory(tenantId).Value,
            isMutating,
            requireContainerHint: isUpload,
            validateContextWhenFlatAllowed: isUpload,
            ct);

        if (errors is not null)
            return errors.ToMinimalResult();

        var lifecycleFailure = await TenantLifecyclePreprocessor.CheckAsync(httpContext, ct);
        if (lifecycleFailure is not null)
            return lifecycleFailure.Value.Errors.ToMinimalResult();

        return null;
    }
}
