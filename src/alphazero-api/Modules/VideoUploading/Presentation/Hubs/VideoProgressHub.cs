using AlphaZero.Modules.VideoUploading.Application.Repositories;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace AlphaZero.Modules.VideoUploading.Presentation.Hubs;

[Authorize]
public class VideoProgressHub : Hub
{
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly IPolicyEvaluatorService _policyEvaluator;
    private readonly IVideoRepository _videoRepository;
    private readonly ITenantProvider _tenantProvider;

    public VideoProgressHub(
        IAuthorizationContextProvider authorizationContextProvider,
        IPolicyEvaluatorService policyEvaluator,
        IVideoRepository videoRepository,
        ITenantProvider tenantProvider)
    {
        _authorizationContextProvider = authorizationContextProvider;
        _policyEvaluator = policyEvaluator;
        _videoRepository = videoRepository;
        _tenantProvider = tenantProvider;
    }

    public async Task JoinVideoGroup(string videoId)
    {
        if (!Guid.TryParse(videoId, out var parsedVideoId))
        {
            throw new HubException("Invalid video ID.");
        }

        var authContextResult = _authorizationContextProvider.Get(Context.ConnectionAborted);
        if (authContextResult.IsError || authContextResult.Value is null)
        {
            throw new HubException("Unauthorized: authentication is required.");
        }

        var authContext = authContextResult.Value;
        var tenantId = authContext.TenantId ?? _tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
        {
            throw new HubException("Forbidden: tenant context is missing.");
        }

        var video = await _videoRepository.GetByIdAsync(parsedVideoId, Context.ConnectionAborted);
        if (video is null || video.TenantId != tenantId.Value)
        {
            throw new HubException("Video not found.");
        }

        var arn = ResourceArn.ForVideo(tenantId.Value, parsedVideoId);
        var targetContext = authContext.ForResource("video:View", arn);
        var authResult = await _policyEvaluator.Authorize(targetContext);
        if (authResult.IsError)
        {
            throw new HubException("Forbidden: missing video:View permission.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, $"video-{parsedVideoId}");
    }

    public async Task LeaveVideoGroup(string videoId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"video-{videoId}");
    }
}
