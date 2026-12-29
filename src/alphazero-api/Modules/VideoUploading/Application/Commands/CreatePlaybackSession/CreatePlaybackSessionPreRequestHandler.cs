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
    private readonly IPolicyEvaluatorService _policyEvaluator;
    private readonly ITenantProvider _tenantProvider;

    public CreatePlaybackSessionPreRequestHandler(
        IPlaybackTicketSigner ticketSigner,
        IPolicyEvaluatorService policyEvaluator,
        ITenantProvider tenantProvider)
    {
        _ticketSigner = ticketSigner;
        _policyEvaluator = policyEvaluator;
        _tenantProvider = tenantProvider;
    }

    public Task<ErrorOr<Success>> PreHandle(
        CreatePlaybackSessionQuery request,
        AuthorizationContext? context,
        CancellationToken cancellationToken) =>
        VideoStreamAuthorization.AuthorizeAsync(
            request.VideoId,
            request.Ticket,
            request.CourseId,
            context,
            _ticketSigner,
            _policyEvaluator,
            _tenantProvider);
}
