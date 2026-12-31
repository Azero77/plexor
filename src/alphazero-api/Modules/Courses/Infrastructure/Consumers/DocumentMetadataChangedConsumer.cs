using AlphaZero.Modules.Documents.IntegrationEvents;
using AlphaZero.Shared.Domain;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers;

/// <summary>
/// Consumes DocumentMetadataChangedIntegrationEvent from the Documents module
/// and syncs the metadata to the Courses module's materialized CourseAsset view.
/// </summary>
public class DocumentMetadataChangedConsumer : MetadataChangedConsumerBase<DocumentMetadataChangedIntegrationEvent>
{
    public DocumentMetadataChangedConsumer(ICoursesModule coursesModule)
        : base(coursesModule) { }

    protected override Guid ExtractTenantId(DocumentMetadataChangedIntegrationEvent message)
        => message.TenantId;

    protected override ResourceArn ExtractResourceArn(DocumentMetadataChangedIntegrationEvent message)
        => ResourceArn.ForDocument(message.TenantId, message.DocumentId);

    protected override object BuildMetadataPayload(DocumentMetadataChangedIntegrationEvent message)
        => new
        {
            message.Title,
            message.Description,
            FileSize = message.FileSizeBytes,
            ContentType = message.FileType
        };
}
