using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Modules.VideoUploading.IntegrationEvents;
using ErrorOr;
using MassTransit;

namespace AlphaZero.Modules.Courses.Infrastructure.RequestResponseMessaging;

public sealed class VideoLookupService : IVideoLookupService
{
    private readonly IRequestClient<GetVideoMetadataRequest> _requestClient;

    public VideoLookupService(IBus moduleBus)
    {
        _requestClient = moduleBus.CreateRequestClient<GetVideoMetadataRequest>();
    }

    public async Task<ErrorOr<VideoMetadataResult>> GetVideoMetadataAsync(
        Guid videoId,
        Guid tenantId,
        CancellationToken cancellationToken = default)
    {
        var response = await _requestClient.GetResponse<VideoMetadataResponse, VideoMetaDataNotFoundResponse>(
            new GetVideoMetadataRequest(videoId, tenantId),
            cancellationToken);

        if (response.Is(out Response<VideoMetadataResponse>? found))
        {
            return new VideoMetadataResult(
                found.Message.VideoId,
                Exists: true,
                found.Message.Title,
                found.Message.Status,
                found.Message.Duration,
                found.Message.RelativeUrl);
        }

        return new VideoMetadataResult(videoId, Exists: false);
    }
}
