using AlphaZero.Modules.VideoUploading.Application.Repositories;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure.Tenats;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace AlphaZero.Modules.VideoUploading.Presentation.Hubs;

[Authorize]
public class VideoProgressHub : Hub
{
    private readonly IVideoRepository _videoRepository;
    private readonly ITenantProvider _tenantProvider;

    public VideoProgressHub(
        IVideoRepository videoRepository,
        ITenantProvider tenantProvider)
    {
        _videoRepository = videoRepository;
        _tenantProvider = tenantProvider;
    }

    [HubAccessControl("video:View", "video", "videos/video/{videoId}")]
    public async Task JoinVideoGroup(string videoId)
    {
        if (!Guid.TryParse(videoId, out var parsedVideoId))
        {
            throw new HubException("Invalid video ID.");
        }

        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
        {
            throw new HubException("Forbidden: tenant context is missing.");
        }

        var video = await _videoRepository.GetByIdAsync(parsedVideoId, Context.ConnectionAborted);
        if (video is null || video.TenantId != tenantId.Value)
        {
            throw new HubException("Video not found.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, $"video-{parsedVideoId}");
    }

    public async Task LeaveVideoGroup(string videoId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"video-{videoId}");
    }
}
