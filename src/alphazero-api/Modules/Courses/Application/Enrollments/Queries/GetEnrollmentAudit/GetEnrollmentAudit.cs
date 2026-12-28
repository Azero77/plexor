using AlphaZero.Modules.Courses.Application.Queries;
using AlphaZero.Shared.Queries;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollmentAudit;

public record EnrollmentAuditEntryDto(
    Guid Id,
    string EventKind,
    Guid? ActorId,
    DateTime OccurredOn,
    Dictionary<string, string> Metadata);

public record GetEnrollmentAuditQuery(
    Guid EnrollmentId,
    int Page = 1,
    int PerPage = 25) : IRequest<ErrorOr<PagedResult<EnrollmentAuditEntryDto>>>;

public class GetEnrollmentAuditQueryValidator : AbstractValidator<GetEnrollmentAuditQuery>
{
    public GetEnrollmentAuditQueryValidator()
    {
        RuleFor(x => x.EnrollmentId).NotEmpty();
        RuleFor(x => x.Page).ValidPage();
        RuleFor(x => x.PerPage).ValidPerPage();
    }
}

public sealed class GetEnrollmentAuditQueryHandler(
    IEnrollmentQueryService enrollmentQueryService)
    : IRequestHandler<GetEnrollmentAuditQuery, ErrorOr<PagedResult<EnrollmentAuditEntryDto>>>
{
    public async Task<ErrorOr<PagedResult<EnrollmentAuditEntryDto>>> Handle(
        GetEnrollmentAuditQuery request,
        CancellationToken cancellationToken)
    {
        var exists = await enrollmentQueryService.GetEnrollmentByIdAsync(request.EnrollmentId, cancellationToken);
        if (exists is null)
        {
            return Error.NotFound("Enrollment.NotFound", "Enrollment not found.");
        }

        return await enrollmentQueryService.ListEnrollmentAuditEntriesAsync(
            request.EnrollmentId,
            request.Page,
            request.PerPage,
            cancellationToken);
    }
}
