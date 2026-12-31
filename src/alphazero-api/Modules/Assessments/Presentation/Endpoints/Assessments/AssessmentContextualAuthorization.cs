using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;

namespace AlphaZero.Modules.Assessments.Presentation.Endpoints.Assessments;

internal static class AssessmentContextualAuthorization
{
    internal const string ContextHeaderName = ContextualAuthorizationConstants.ContextResourceArnHeader;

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
        var errors = await ContextualAuthorizationHelper.AuthorizeAsync(
            endpoint.HttpContext.RequestServices,
            requiredPermission,
            flatResourceFactory,
            contextResourceArn,
            targetArnFactory is null ? null : tenantId => targetArnFactory(tenantId).ToString(),
            isMutating,
            requireContainerHint: validateContextWhenFlatAllowed,
            validateContextWhenFlatAllowed,
            ct);

        if (errors is null)
            return true;

        await endpoint.SendErrorResponseAsync(errors, ct);
        return false;
    }
}
