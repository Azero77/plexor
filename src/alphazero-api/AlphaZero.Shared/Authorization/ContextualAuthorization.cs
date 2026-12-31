using AlphaZero.Shared.Domain;
using ErrorOr;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Shared.Authorization;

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
            return Error.Validation("Access.InvalidContextArn", "Invalid context resource ARN format.");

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
            return Error.Validation("Access.InvalidContextArn", "Context resource ARN is missing a module key.");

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
