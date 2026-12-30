using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Security;
using ErrorOr;

namespace AlphaZero.Modules.VideoUploading.Application.Commands.CreatePlaybackSession;

public class CreatePlaybackSessionPreRequestHandler : IPreRequestHandler<CreatePlaybackSessionQuery>
{
    private readonly IPlaybackTicketSigner _ticketSigner;
    private readonly ResourceAuthorizationService _resourceAuthorization;
    private readonly ITenantProvider _tenantProvider;
    private readonly IDeviceProvider _deviceProvider;

    public CreatePlaybackSessionPreRequestHandler(
        IPlaybackTicketSigner ticketSigner,
        ResourceAuthorizationService resourceAuthorization,
        ITenantProvider tenantProvider,
        IDeviceProvider deviceProvider)
    {
        _ticketSigner = ticketSigner;
        _resourceAuthorization = resourceAuthorization;
        _tenantProvider = tenantProvider;
        _deviceProvider = deviceProvider;
    }

    public Task<ErrorOr<Success>> PreHandle(
        CreatePlaybackSessionQuery request,
        AuthorizationContext? context,
        CancellationToken cancellationToken) =>
        VideoStreamAuthorization.AuthorizeAsync(
            new VideoStreamAuthRequest(request.VideoId, request.Ticket, context, _deviceProvider.GetDeviceId()),
            _ticketSigner,
            _resourceAuthorization,
            _tenantProvider,
            cancellationToken);
}
