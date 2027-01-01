using AlphaZero.Modules.Assessments.Application.Queries;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Submissions;
using AlphaZero.Shared.Queries;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetSubmissions;

public record SubmissionSummaryDto(
    Guid Id,
    Guid AssessmentId,
    Guid StudentId,
    string Status,
    decimal? TotalScore,
    bool? Passed,
    decimal PassingScore,
    DateTime? SubmittedAt);

public record GetSubmissionsQuery(
    Guid? AssessmentId = null,
    string? Status = null,
    int Page = 1,
    int PerPage = 10) : IRequest<ErrorOr<PagedResult<SubmissionSummaryDto>>>;

public class GetSubmissionsQueryValidator : AbstractValidator<GetSubmissionsQuery>
{
    public GetSubmissionsQueryValidator()
    {
        RuleFor(x => x.Page).GreaterThanOrEqualTo(1);
        RuleFor(x => x.PerPage).InclusiveBetween(1, 100);
        RuleFor(x => x.Status)
            .IsEnumName(typeof(SubmissionStatus), caseSensitive: false)
            .When(x => !string.IsNullOrEmpty(x.Status))
            .WithMessage("Invalid submission status.");
    }
}

public sealed class GetSubmissionsQueryHandler(IAssessmentQueryService assessmentQueryService)
    : IRequestHandler<GetSubmissionsQuery, ErrorOr<PagedResult<SubmissionSummaryDto>>>
{
    public async Task<ErrorOr<PagedResult<SubmissionSummaryDto>>> Handle(GetSubmissionsQuery request, CancellationToken cancellationToken)
    {
        return await assessmentQueryService.GetSubmissionsAsync(
            request.AssessmentId,
            request.Status,
            request.Page,
            request.PerPage,
            studentId: null,
            includeInProgress: false,
            cancellationToken);
    }
}
