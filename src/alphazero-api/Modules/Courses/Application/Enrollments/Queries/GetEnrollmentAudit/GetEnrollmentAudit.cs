using AlphaZero.Modules.Courses.Application.Queries;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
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

public record EnrollmentAuditResult(
    Guid TenantId,
    Guid CourseId,
    PagedResult<EnrollmentAuditEntryDto> Page);

public record GetEnrollmentAuditQuery(
    Guid EnrollmentId,
    int Page = 1,
    int PerPage = 25) : IRequest<ErrorOr<EnrollmentAuditResult>>;

public class GetEnrollmentAuditQueryValidator : AbstractValidator<GetEnrollmentAuditQuery>
{
    public GetEnrollmentAuditQueryValidator()
    {
        RuleFor(x => x.EnrollmentId).NotEmpty();
        RuleFor(x => x.Page).ValidPage();
        RuleFor(x => x.PerPage).ValidPerPage();
    }
}

public sealed class GetEnrollmentAuditQueryAuthorizer : IQueryAuthorizer<GetEnrollmentAuditQuery, EnrollmentAuditResult>
{
    public NotFoundPolicy NotFoundPolicy => NotFoundPolicy.MaskAsForbidden;

    public PermissionRequirement? GetPreReadRequirement(
        GetEnrollmentAuditQuery request,
        AuthorizationContext context) =>
        context.TenantId is { } tenantId && tenantId != Guid.Empty
            ? new PermissionRequirement(EnrollmentPermissions.View, ResourceArn.ForServiceRoot("course", tenantId))
            : null;

    public Guid? GetResourceTenantId(EnrollmentAuditResult response) => response.TenantId;

    public PermissionRequirement? GetPostReadStaffRequirement(
        EnrollmentAuditResult response,
        AuthorizationContext context) =>
        context.TenantId is { } tenantId && tenantId != Guid.Empty
            ? new PermissionRequirement(EnrollmentPermissions.View, ResourceArn.ForCourse(tenantId, response.CourseId))
            : null;
}

public sealed class GetEnrollmentAuditQueryHandler(
    IEnrollmentQueryService enrollmentQueryService)
    : IRequestHandler<GetEnrollmentAuditQuery, ErrorOr<EnrollmentAuditResult>>
{
    public async Task<ErrorOr<EnrollmentAuditResult>> Handle(
        GetEnrollmentAuditQuery request,
        CancellationToken cancellationToken)
    {
        var enrollment = await enrollmentQueryService.GetEnrollmentByIdAsync(request.EnrollmentId, cancellationToken);
        if (enrollment is null)
        {
            return Error.NotFound("Enrollment.NotFound", "Enrollment not found.");
        }

        var page = await enrollmentQueryService.ListEnrollmentAuditEntriesAsync(
            request.EnrollmentId,
            request.Page,
            request.PerPage,
            cancellationToken);

        return new EnrollmentAuditResult(enrollment.TenantId, enrollment.CourseId, page);
    }
}
