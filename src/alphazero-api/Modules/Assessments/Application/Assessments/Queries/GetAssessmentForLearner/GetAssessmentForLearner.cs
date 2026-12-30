using AlphaZero.Modules.Assessments.Application.Queries;
using AlphaZero.Modules.Assessments.IntegrationEvents;
using AlphaZero.Shared.Application;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Assessments.Application.Assessments.Queries.GetAssessmentForLearner;

public sealed record GetAssessmentForLearnerQuery(
    Guid TenantId,
    Guid UserId,
    Guid CourseId,
    Guid CurriculumResourceId,
    Guid AssessmentId,
    string PlacementAssessmentType) : IQuery<GetAssessmentForLearnerResponse>;

public sealed class GetAssessmentForLearnerQueryHandler(
    IAssessmentQueryService queryService)
    : IRequestHandler<GetAssessmentForLearnerQuery, ErrorOr<GetAssessmentForLearnerResponse>>
{
    public async Task<ErrorOr<GetAssessmentForLearnerResponse>> Handle(
        GetAssessmentForLearnerQuery request,
        CancellationToken cancellationToken)
    {
        if (request.TenantId == Guid.Empty || request.UserId == Guid.Empty || request.AssessmentId == Guid.Empty)
            return GetAssessmentForLearnerResponse.NotFound("Assessment.NotFound");

        return await queryService.GetAssessmentForLearnerAsync(
            request.TenantId,
            request.UserId,
            request.CourseId,
            request.CurriculumResourceId,
            request.AssessmentId,
            request.PlacementAssessmentType,
            cancellationToken);
    }
}
