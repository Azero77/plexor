using AlphaZero.Modules.Courses.Application.Queries;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.Enrollments.Queries.CheckActiveDocumentEnrollment;

/// <summary>
/// Cross-module read seam for Documents (T13 / ADR-0017 D2.6): checks whether a student holds an
/// active, non-expired enrollment in any course inside <paramref name="TenantId"/> that references
/// <paramref name="DocumentId"/> (assigned in curriculum or set as course overview cover image).
/// </summary>
public sealed record CheckActiveDocumentEnrollmentQuery(
    Guid TenantId,
    Guid UserId,
    Guid DocumentId) : IRequest<ErrorOr<bool>>;

public sealed class CheckActiveDocumentEnrollmentQueryValidator
    : AbstractValidator<CheckActiveDocumentEnrollmentQuery>
{
    public CheckActiveDocumentEnrollmentQueryValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class CheckActiveDocumentEnrollmentQueryHandler(
    IEnrollmentQueryService enrollmentQueryService)
    : IRequestHandler<CheckActiveDocumentEnrollmentQuery, ErrorOr<bool>>
{
    public async Task<ErrorOr<bool>> Handle(
        CheckActiveDocumentEnrollmentQuery request,
        CancellationToken cancellationToken)
    {
        return await enrollmentQueryService.HasActiveEnrollmentForDocumentAsync(
            request.TenantId,
            request.UserId,
            request.DocumentId,
            DateTime.UtcNow,
            cancellationToken);
    }
}
