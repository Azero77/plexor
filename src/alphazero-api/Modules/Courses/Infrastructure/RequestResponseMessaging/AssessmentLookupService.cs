using AlphaZero.Modules.Assessments.IntegrationEvents;
using AlphaZero.Modules.Courses.Application.Services;
using ErrorOr;
using MassTransit;

namespace AlphaZero.Modules.Courses.Infrastructure.RequestResponseMessaging;

public sealed class AssessmentLookupService : IAssessmentLookupService
{
    private readonly IRequestClient<AssessmentExistsQuery> _requestClient;

    public AssessmentLookupService(IBus moduleBus)
    {
        _requestClient = moduleBus.CreateRequestClient<AssessmentExistsQuery>();
    }

    public async Task<ErrorOr<AssessmentMetadataResult>> GetAssessmentMetadataAsync(
        Guid assessmentId,
        Guid tenantId,
        CancellationToken cancellationToken = default)
    {
        var response = await _requestClient.GetResponse<AssessmentExistsResponse, AssessmentNotFoundResponse>(
            new AssessmentExistsQuery(assessmentId, tenantId),
            cancellationToken);

        if (response.Is(out Response<AssessmentExistsResponse>? found))
        {
            return new AssessmentMetadataResult(
                assessmentId,
                found.Message.Exists,
                found.Message.Title,
                found.Message.Type);
        }

        return new AssessmentMetadataResult(assessmentId, Exists: false);
    }
}
