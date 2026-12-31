using AlphaZero.Modules.Assessments.IntegrationEvents;
using AlphaZero.Shared.Domain;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers;

public class AssessmentMetadataChangedConsumer : MetadataChangedConsumerBase<AssessmentMetadataChangedIntegrationEvent>
{
    public AssessmentMetadataChangedConsumer(ICoursesModule coursesModule)
        : base(coursesModule) { }

    protected override Guid ExtractTenantId(AssessmentMetadataChangedIntegrationEvent message)
        => message.TenantId;

    protected override ResourceArn ExtractResourceArn(AssessmentMetadataChangedIntegrationEvent message)
        => ResourceArn.ForAssessment(message.TenantId, message.AssessmentId);

    protected override object BuildMetadataPayload(AssessmentMetadataChangedIntegrationEvent message)
        => new
        {
            message.Title,
            message.Type,
            message.PassingScore,
            message.Status
        };
}
