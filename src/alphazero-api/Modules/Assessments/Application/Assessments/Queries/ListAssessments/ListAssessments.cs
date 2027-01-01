using AlphaZero.Modules.Assessments.Application.Queries;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments;
using AlphaZero.Shared.Queries;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Assessments.Application.Assessments.Queries.ListAssessments;

public record AssessmentDto(
    Guid Id,
    string Title,
    string? Description,
    string Type,
    decimal PassingScore,
    string Status);

public record ListAssessmentsQuery(int Page = 1, int PerPage = 10, string? Status = null) : IRequest<ErrorOr<PagedResult<AssessmentDto>>>;

public class ListAssessmentsQueryValidator : AbstractValidator<ListAssessmentsQuery>
{
    public ListAssessmentsQueryValidator()
    {
        RuleFor(x => x.Page).GreaterThanOrEqualTo(1);
        RuleFor(x => x.PerPage).InclusiveBetween(1, 100);
        RuleFor(x => x.Status)
            .IsEnumName(typeof(AssessmentStatus), caseSensitive: false)
            .When(x => !string.IsNullOrEmpty(x.Status))
            .WithMessage("Invalid assessment status.");
    }
}

public sealed class ListAssessmentsQueryHandler : IRequestHandler<ListAssessmentsQuery, ErrorOr<PagedResult<AssessmentDto>>>
{
    private readonly IAssessmentQueryService _assessmentQueryService;

    public ListAssessmentsQueryHandler(IAssessmentQueryService assessmentQueryService)
    {
        _assessmentQueryService = assessmentQueryService;
    }

    public async Task<ErrorOr<PagedResult<AssessmentDto>>> Handle(ListAssessmentsQuery request, CancellationToken cancellationToken)
    {
        return await _assessmentQueryService.ListAssessmentsAsync(request.Page, request.PerPage, request.Status, cancellationToken);
    }
}
