using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Security;
using ErrorOr;

namespace AlphaZero.Modules.VideoUploading.Application;

internal sealed record VideoStreamAuthRequest(
    Guid VideoId,
    string? Ticket,
    Guid? CourseId,
    AuthorizationContext? Context);

internal static class VideoStreamAuthorization
{
    public static async Task<ErrorOr<Success>> AuthorizeAsync(
        VideoStreamAuthRequest request,
        IPlaybackTicketSigner ticketSigner,
        ResourceAuthorizationService resourceAuthorization,
        ITenantProvider tenantProvider,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(request.Ticket))
        {
            if (!ticketSigner.TryVerifyTicket(request.Ticket, out var payload, out var error))
                return Error.Forbidden("Ticket.InvalidOrExpired", error ?? "Playback ticket is invalid or expired.");

            if (payload is null || payload.VideoId != request.VideoId)
                return Error.Forbidden("Ticket.VideoMismatch", "Ticket video ID does not match the requested video.");

            return Result.Success;
        }

        if (request.Context is null)
            return Error.Unauthorized("Identity.Unauthorized", "User is not authenticated.");

        var tenantId = request.Context.TenantId ?? tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
            return Error.Unauthorized("Identity.Unauthorized", "Tenant context missing.");

        var arn = request.CourseId.HasValue
            ? ResourceArn.ForCourseVideo(tenantId.Value, request.VideoId, request.CourseId.Value)
            : ResourceArn.ForVideo(tenantId.Value, request.VideoId);

        var authResult = await resourceAuthorization.AuthorizeAsync(
            request.Context,
            new PermissionRequirement(Permissions.Video.Stream.Name, arn),
            cancellationToken);
        return authResult.IsError ? authResult.Errors : Result.Success;
    }
}
