using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Security;
using ErrorOr;

namespace AlphaZero.Modules.VideoUploading.Application;

internal static class VideoStreamAuthorization
{
    public static async Task<ErrorOr<Success>> AuthorizeAsync(
        Guid videoId,
        string? ticket,
        Guid? courseId,
        AuthorizationContext? context,
        IPlaybackTicketSigner ticketSigner,
        ResourceAuthorizationService resourceAuthorization,
        ITenantProvider tenantProvider,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(ticket))
        {
            if (!ticketSigner.TryVerifyTicket(ticket, out var payload, out var error))
                return Error.Forbidden("Ticket.InvalidOrExpired", error ?? "Playback ticket is invalid or expired.");

            if (payload is null || payload.VideoId != videoId)
                return Error.Forbidden("Ticket.VideoMismatch", "Ticket video ID does not match the requested video.");

            return Result.Success;
        }

        if (context is null)
            return Error.Unauthorized("Identity.Unauthorized", "User is not authenticated.");

        var tenantId = context.TenantId ?? tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
            return Error.Unauthorized("Identity.Unauthorized", "Tenant context missing.");

        var arn = courseId.HasValue
            ? ResourceArn.ForCourseVideo(tenantId.Value, videoId, courseId.Value)
            : ResourceArn.ForVideo(tenantId.Value, videoId);

        var authResult = await resourceAuthorization.AuthorizeAsync("video:Stream", arn, cancellationToken);
        return authResult.IsError ? authResult.Errors : Result.Success;
    }
}
