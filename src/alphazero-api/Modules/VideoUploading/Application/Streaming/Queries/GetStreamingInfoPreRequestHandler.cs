using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Security;
using ErrorOr;

namespace AlphaZero.Modules.VideoUploading.Application.Streaming.Queries;

public class GetStreamingInfoPreRequestHandler : IPreRequestHandler<GetStreaminInfoForVideoQuery>
{
    private readonly IPlaybackTicketSigner _ticketSigner;
    private readonly ResourceAuthorizationService _resourceAuthorization;
    private readonly ITenantProvider _tenantProvider;

    public GetStreamingInfoPreRequestHandler(
        IPlaybackTicketSigner ticketSigner,
        ResourceAuthorizationService resourceAuthorization,
        ITenantProvider tenantProvider)
    {
        _ticketSigner = ticketSigner;
        _resourceAuthorization = resourceAuthorization;
        _tenantProvider = tenantProvider;
    }

    public Task<ErrorOr<Success>> PreHandle(
        GetStreaminInfoForVideoQuery request,
        AuthorizationContext? context,
        CancellationToken cancellationToken) =>
        VideoStreamAuthorization.AuthorizeAsync(
            request.VideoId,
            request.Ticket,
            courseId: null,
            context,
            _ticketSigner,
            _resourceAuthorization,
            _tenantProvider,
            cancellationToken);
}
