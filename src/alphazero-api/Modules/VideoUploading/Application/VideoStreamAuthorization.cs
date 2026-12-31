using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Security;
using ErrorOr;

namespace AlphaZero.Modules.VideoUploading.Application;

internal sealed record VideoStreamAuthRequest(
    Guid VideoId,
    string? Ticket,
    AuthorizationContext? Context,
    string? DeviceId = null,
    string? ContextResourceArn = null);

internal static class VideoStreamAuthorization
{
    public static async Task<ErrorOr<Success>> AuthorizeAsync(
        VideoStreamAuthRequest request,
        IPlaybackTicketSigner ticketSigner,
        ResourceAuthorizationService resourceAuthorization,
        ITenantProvider tenantProvider,
        CancellationToken cancellationToken = default,
        IContextualAuthorizationRouter? contextualRouter = null)
    {
        if (!string.IsNullOrWhiteSpace(request.Ticket))
        {
            if (!ticketSigner.TryVerifyTicket(request.Ticket, out var payload, out var error) || payload is null)
                return Error.Forbidden("Ticket.InvalidOrExpired", error ?? "Playback ticket is invalid or expired.");

            if (payload.VideoId != request.VideoId)
                return Error.Forbidden("Ticket.VideoMismatch", "Ticket video ID does not match the requested video.");

            var expectedTenantId = request.Context?.TenantId ?? tenantProvider.GetTenant();
            if (!expectedTenantId.HasValue || expectedTenantId.Value == Guid.Empty || payload.TenantId != expectedTenantId.Value)
                return Error.Forbidden("Ticket.TenantMismatch", "Ticket tenant ID does not match the request tenant.");

            var isPreviewTicket = payload.UserId == Guid.Empty;
            if (!isPreviewTicket && (request.Context is null || payload.UserId != request.Context.Id))
                return Error.Forbidden("Ticket.UserMismatch", "Ticket user ID does not match the authenticated user.");

            if (!string.IsNullOrWhiteSpace(payload.Fingerprint))
            {
                var requestDeviceId = request.Context?.DeviceId ?? request.DeviceId;
                if (string.IsNullOrWhiteSpace(requestDeviceId) ||
                    !string.Equals(payload.Fingerprint, requestDeviceId.Trim(), StringComparison.Ordinal))
                    return Error.Forbidden("Ticket.FingerprintMismatch", "Ticket device fingerprint does not match the request device.");
            }

            return Result.Success;
        }

        if (request.Context is null)
            return Error.Unauthorized("Identity.Unauthorized", "User is not authenticated.");

        var tenantId = request.Context.TenantId ?? tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
            return Error.Unauthorized("Identity.Unauthorized", "Tenant context missing.");

        // Cross-tenant spoofing guard runs before flat evaluation (even for tenant-wide admins).
        if (!string.IsNullOrWhiteSpace(request.ContextResourceArn))
        {
            if (!ResourceArn.TryParse(request.ContextResourceArn, out var contextArn))
                return Error.Validation("Access.InvalidContextArn", "Invalid context resource ARN format.");

            if (!Guid.TryParse(contextArn.TenantIdString, out var contextTenantId) || contextTenantId != tenantId.Value)
                return Error.Forbidden("Access.Denied", "Context resource ARN does not belong to the caller's tenant.");
        }

        var targetArn = ResourceArn.ForVideo(tenantId.Value, request.VideoId);
        var authResult = await resourceAuthorization.AuthorizeAsync(
            request.Context,
            new PermissionRequirement(Permissions.Video.Stream.Name, targetArn),
            cancellationToken);
        if (!authResult.IsError)
            return Result.Success;

        // Contextual fallback runs ONLY on implicit deny, never after an explicit Deny.
        if (authResult.FirstError.Code == "Access.Denied"
            && !string.IsNullOrWhiteSpace(request.ContextResourceArn)
            && contextualRouter is not null)
        {
            var routerResult = await contextualRouter.AuthorizeAsync(
                new AuthorizeContextualActionRequest(
                    tenantId.Value,
                    request.Context.Id,
                    request.Context.AuthenticationMethod,
                    request.ContextResourceArn,
                    targetArn.ToString(),
                    Permissions.Video.Stream.Name,
                    IsMutating: false),
                cancellationToken);

            if (routerResult.IsError)
                return routerResult.Errors;

            return routerResult.Value.Allowed
                ? Result.Success
                : Error.Forbidden(routerResult.Value.ErrorCode ?? "Access.Denied", "Access denied.");
        }

        return authResult.Errors;
    }
}
