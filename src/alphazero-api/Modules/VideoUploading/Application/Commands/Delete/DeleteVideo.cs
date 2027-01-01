using AlphaZero.Modules.VideoUploading.Application.Repositories;
using AlphaZero.Modules.VideoUploading.IntegrationEvents;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using MassTransit;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.VideoUploading.Application.Commands.Delete;

public record DeleteVideoCommand(Guid VideoId) : ICommand<Deleted>;

public sealed class DeleteVideoCommandHandler : IRequestHandler<DeleteVideoCommand, ErrorOr<Deleted>>
{
    private readonly IVideoRepository _videoRepository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ITenantProvider _tenantProvider;
    private readonly IPublishEndpoint _publishEndpoint;
    private readonly ILogger<DeleteVideoCommandHandler> _logger;

    public DeleteVideoCommandHandler(
        IVideoRepository videoRepository,
        IUnitOfWork unitOfWork,
        ITenantProvider tenantProvider,
        IPublishEndpoint publishEndpoint,
        ILogger<DeleteVideoCommandHandler> logger)
    {
        _videoRepository = videoRepository;
        _unitOfWork = unitOfWork;
        _tenantProvider = tenantProvider;
        _publishEndpoint = publishEndpoint;
        _logger = logger;
    }

    public async Task<ErrorOr<Deleted>> Handle(DeleteVideoCommand request, CancellationToken cancellationToken)
    {
        var video = await _videoRepository.GetByIdAsync(request.VideoId, cancellationToken);
        if (video == null)
        {
            return Error.NotFound("Video.NotFound", $"Video with ID {request.VideoId} was not found.");
        }

        var callerTenantId = _tenantProvider.GetTenant();
        if (callerTenantId.HasValue && video.TenantId != callerTenantId.Value)
        {
            return Error.NotFound("Video.NotFound", $"Video with ID {request.VideoId} was not found.");
        }

        _logger.LogInformation("Deleting video {VideoId} from database for tenant {TenantId}.", video.Id, video.TenantId);
        _videoRepository.Remove(video);

        await _publishEndpoint.Publish(
            new VideoDeletedIntegrationEvent(
                video.Id,
                video.TenantId,
                video.SourceKey,
                video.PlaybackUrl),
            cancellationToken);

        return Result.Deleted;
    }
}
