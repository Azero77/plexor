using AlphaZero.Modules.Assessments.Application.Assessments.Queries.GetAssessment;
using AlphaZero.Modules.Assessments.Application.Assessments.Queries.ListAssessments;
using AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetSubmissionById;
using AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetSubmissions;
using AlphaZero.Modules.Assessments.IntegrationEvents;
using AlphaZero.Shared.Queries;

namespace AlphaZero.Modules.Assessments.Application.Queries;

public interface IAssessmentQueryService
{
    Task<AssessmentDetailsDto?> GetAssessmentAsync(Guid id, int? version, CancellationToken cancellationToken = default);
    Task<GetAssessmentForLearnerResponse> GetAssessmentForLearnerAsync(
        Guid tenantId,
        Guid userId,
        Guid courseId,
        Guid curriculumResourceId,
        Guid assessmentId,
        string placementAssessmentType,
        CancellationToken cancellationToken = default);
    Task<PagedResult<AssessmentDto>> ListAssessmentsAsync(int page, int perPage, string? status = null, CancellationToken cancellationToken = default);
    Task<PagedResult<SubmissionSummaryDto>> GetSubmissionsAsync(
        Guid? assessmentId,
        string? status,
        int page,
        int perPage,
        Guid? studentId = null,
        bool includeInProgress = false,
        CancellationToken cancellationToken = default);
    Task<SubmissionDetailDto?> GetSubmissionDetailAsync(Guid submissionId, CancellationToken cancellationToken = default);
}
