using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Security;
using ErrorOr;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.VideoUploading.Application.Queries.GetVideoKey;

public class GetVideoKeyPreRequestHandler : IPreRequestHandler<GetVideoKeyQuery>
{
    private readonly IPlaybackTicketSigner _ticketSigner;
    private readonly ResourceAuthorizationService _resourceAuthorization;
    private readonly ITenantProvider _tenantProvider;
    private readonly IContextualAuthorizationRouter? _contextualRouter;
    private readonly IHttpContextAccessor? _httpContextAccessor;

    public GetVideoKeyPreRequestHandler(
        IPlaybackTicketSigner ticketSigner,
        ResourceAuthorizationService resourceAuthorization,
        ITenantProvider tenantProvider,
        IContextualAuthorizationRouter? contextualRouter = null,
        IHttpContextAccessor? httpContextAccessor = null)
    {
        _ticketSigner = ticketSigner;
        _resourceAuthorization = resourceAuthorization;
        _tenantProvider = tenantProvider;
        _contextualRouter = contextualRouter;
        _httpContextAccessor = httpContextAccessor;
    }

    public Task<ErrorOr<Success>> PreHandle(
        GetVideoKeyQuery request,
        AuthorizationContext? context,
        CancellationToken cancellationToken) =>
        VideoStreamAuthorization.AuthorizeAsync(
            new VideoStreamAuthRequest(
                request.VideoId,
                request.Ticket,
                context,
                ContextResourceArn: _httpContextAccessor?.HttpContext?.Request.Headers["X-Context-Resource-Arn"].FirstOrDefault()),
            _ticketSigner,
            _resourceAuthorization,
            _tenantProvider,
            cancellationToken,
            _contextualRouter);
}
