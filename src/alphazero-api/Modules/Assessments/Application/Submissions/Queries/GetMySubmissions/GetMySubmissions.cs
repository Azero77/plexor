using AlphaZero.Modules.Assessments.Application.Queries;
using AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetSubmissions;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Submissions;
using AlphaZero.Shared.Queries;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetMySubmissions;

public record GetMySubmissionsQuery(
    Guid StudentId,
    Guid? AssessmentId = null,
    string? Status = null,
    int Page = 1,
    int PerPage = 10) : IRequest<ErrorOr<PagedResult<SubmissionSummaryDto>>>;

public class GetMySubmissionsQueryValidator : AbstractValidator<GetMySubmissionsQuery>
{
    public GetMySubmissionsQueryValidator()
    {
        RuleFor(x => x.StudentId).NotEmpty();
        RuleFor(x => x.Page).GreaterThanOrEqualTo(1);
        RuleFor(x => x.PerPage).InclusiveBetween(1, 100);
        RuleFor(x => x.Status)
            .IsEnumName(typeof(SubmissionStatus), caseSensitive: false)
            .When(x => !string.IsNullOrEmpty(x.Status))
            .WithMessage("Invalid submission status.");
    }
}

public sealed class GetMySubmissionsQueryHandler(IAssessmentQueryService assessmentQueryService)
    : IRequestHandler<GetMySubmissionsQuery, ErrorOr<PagedResult<SubmissionSummaryDto>>>
{
    public async Task<ErrorOr<PagedResult<SubmissionSummaryDto>>> Handle(GetMySubmissionsQuery request, CancellationToken cancellationToken)
    {
        return await assessmentQueryService.GetSubmissionsAsync(
            request.AssessmentId,
            request.Status,
            request.Page,
            request.PerPage,
            studentId: request.StudentId,
            includeInProgress: true,
            cancellationToken);
    }
}
