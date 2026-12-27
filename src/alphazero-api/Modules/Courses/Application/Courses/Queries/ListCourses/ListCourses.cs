using AlphaZero.Modules.Courses.Application.Queries;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Shared.Queries;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.Courses.Queries.ListCourses;

public record CourseSummaryDto(
    Guid Id,
    string Title,
    string? Description,
    Guid SubjectId,
    string Status,
    string? RejectionReason = null,
    DateTime? RejectedOn = null);

public record ListCoursesQuery(Guid? SubjectId, int Page = 1, int PerPage = 10, string? Status = null) : IRequest<ErrorOr<PagedResult<CourseSummaryDto>>>;

public class ListCoursesQueryValidator : AbstractValidator<ListCoursesQuery>
{
    private static readonly HashSet<string> ValidStatuses =
        Enum.GetNames<CourseStatus>().ToHashSet(StringComparer.OrdinalIgnoreCase);

    public ListCoursesQueryValidator()
    {
        RuleFor(x => x.Page).ValidPage();
        RuleFor(x => x.PerPage).ValidPerPage();
        RuleFor(x => x.Status)
            .Must(status => string.IsNullOrWhiteSpace(status) || ValidStatuses.Contains(status.Trim()))
            .WithErrorCode("Course.Status")
            .WithMessage($"Status must be one of: {string.Join(", ", Enum.GetNames<CourseStatus>())}.");
    }
}

public sealed class ListCoursesQueryHandler : IRequestHandler<ListCoursesQuery, ErrorOr<PagedResult<CourseSummaryDto>>>
{
    private readonly ICourseQueryService _courseQueryService;

    public ListCoursesQueryHandler(ICourseQueryService courseQueryService)
    {
        _courseQueryService = courseQueryService;
    }

    public async Task<ErrorOr<PagedResult<CourseSummaryDto>>> Handle(ListCoursesQuery request, CancellationToken cancellationToken)
    {
        return await _courseQueryService.ListCoursesAsync(request.SubjectId, request.Page, request.PerPage, request.Status, cancellationToken);
    }
}
