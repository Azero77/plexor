using AlphaZero.Modules.VideoUploading.IntegrationEvents;
using AlphaZero.Shared.Domain;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers;

/// <summary>
/// Consumes VideoMetadataChangedIntegrationEvent from the VideoUploading module
/// and syncs the metadata to the Courses module's materialized CourseAsset view.
/// </summary>
public class VideoMetadataChangedConsumer : MetadataChangedConsumerBase<VideoMetadataChangedIntegrationEvent>
{
    public VideoMetadataChangedConsumer(ICoursesModule coursesModule)
        : base(coursesModule) { }

    protected override Guid ExtractTenantId(VideoMetadataChangedIntegrationEvent message)
        => message.TenantId;

    protected override ResourceArn ExtractResourceArn(VideoMetadataChangedIntegrationEvent message)
        => ResourceArn.ForVideo(message.TenantId, message.VideoId);

    protected override object BuildMetadataPayload(VideoMetadataChangedIntegrationEvent message)
        => new { message.Title, message.Description };
}
