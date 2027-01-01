using AlphaZero.Modules.Assessments.Application.Queries;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetSubmissionById;

public record SubmissionDetailItemDto(
    string QuestionId,
    string? SelectedChoiceId,
    bool? IsCorrect,
    decimal? PointsAwarded,
    decimal MaxPoints,
    string? CorrectChoiceId);

public record SubmissionDetailDto(
    Guid Id,
    Guid AssessmentId,
    Guid StudentId,
    int VersionNumber,
    string Status,
    decimal? TotalScore,
    bool? Passed,
    decimal PassingScore,
    DateTime? SubmittedAt,
    IReadOnlyList<SubmissionDetailItemDto> Items,
    Guid TenantId);

public record GetSubmissionByIdQuery(Guid SubmissionId) : IRequest<ErrorOr<SubmissionDetailDto>>;

public sealed class GetSubmissionByIdQueryHandler(IAssessmentQueryService assessmentQueryService)
    : IRequestHandler<GetSubmissionByIdQuery, ErrorOr<SubmissionDetailDto>>
{
    public async Task<ErrorOr<SubmissionDetailDto>> Handle(GetSubmissionByIdQuery request, CancellationToken cancellationToken)
    {
        var detail = await assessmentQueryService.GetSubmissionDetailAsync(request.SubmissionId, cancellationToken);
        if (detail is null)
            return Error.NotFound("Submission.NotFound", "Submission not found.");

        return detail;
    }
}
