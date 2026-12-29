using AlphaZero.Modules.Courses.Application.Queries;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollment;

public record EnrollmentDto(
    Guid Id,
    Guid StudentId,
    Guid CourseId,
    string Status,
    // Transparent derived counts (never persisted per enrollment):
    // completed = completed AND active positions; active = PopCount(course.ActiveItemsBitmask).
    int CompletedItemsCount,
    int ActiveItemsCount,
    double CompletionPercentage,
    DateTime EnrolledOn,
    Guid TenantId,
    DateTime? LastStatusChangedOn = null,
    Guid? LastStatusChangedBy = null);

public record GetEnrollmentQuery(Guid EnrollmentId) : IRequest<ErrorOr<EnrollmentDto>>;

public class GetEnrollmentQueryValidator : AbstractValidator<GetEnrollmentQuery>
{
    public GetEnrollmentQueryValidator()
    {
        RuleFor(x => x.EnrollmentId).NotEmpty();
    }
}

public sealed class GetEnrollmentQueryAuthorizer : IQueryAuthorizer<GetEnrollmentQuery, EnrollmentDto>
{
    public NotFoundPolicy NotFoundPolicy => NotFoundPolicy.MaskAsForbidden;

    public PermissionRequirement? GetPreReadRequirement(
        GetEnrollmentQuery request,
        AuthorizationContext context) =>
        context.TenantId is { } tenantId && tenantId != Guid.Empty
            ? new PermissionRequirement(EnrollmentPermissions.View, ResourceArn.ForServiceRoot("course", tenantId))
            : null;

    public Guid? GetResourceTenantId(EnrollmentDto response) => response.TenantId;

    public PermissionRequirement? GetPostReadStaffRequirement(
        EnrollmentDto response,
        AuthorizationContext context) =>
        context.TenantId is { } tenantId && tenantId != Guid.Empty
            ? new PermissionRequirement(EnrollmentPermissions.View, ResourceArn.ForCourse(tenantId, response.CourseId))
            : null;

    public bool CanAccessLoadedResource(
        GetEnrollmentQuery request,
        EnrollmentDto response,
        AuthorizationContext? context) =>
        context is not null
        && string.Equals(context.AuthenticationMethod, nameof(AuthenticationMethod.TenantUser), StringComparison.OrdinalIgnoreCase)
        && context.TenantId is { } tenantId
        && tenantId != Guid.Empty
        && response.StudentId == context.Id;
}

public sealed class GetEnrollmentQueryHandler : IRequestHandler<GetEnrollmentQuery, ErrorOr<EnrollmentDto>>
{
    private readonly IEnrollmentQueryService _enrollmentQueryService;

    public GetEnrollmentQueryHandler(IEnrollmentQueryService enrollmentQueryService)
    {
        _enrollmentQueryService = enrollmentQueryService;
    }

    public async Task<ErrorOr<EnrollmentDto>> Handle(GetEnrollmentQuery request, CancellationToken cancellationToken)
    {
        var enrollment = await _enrollmentQueryService.GetEnrollmentByIdAsync(request.EnrollmentId, cancellationToken);
        if (enrollment is null) return Error.NotFound("Enrollment.NotFound", "Enrollment not found.");

        return enrollment;
    }
}
