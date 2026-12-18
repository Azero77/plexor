using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Application.Enrollments.Commands.Enroll;

/// <param name="AccessExpiresOn">Optional expiry instant derived by the enrolling flow (plan access window, issue #34).</param>
/// <param name="CoursePlanPrincipalId">
/// The plan's access principal carried onto the created event for the Identity grant consumer (never stored on Enrollment).
/// </param>
/// <param name="CoursePlanId">Optional explicit plan ID selected by the enrolling flow (ADR 0002).</param>
public record EnrollInCourseCommand(
    Guid StudentId,
    Guid CourseId,
    DateTime? AccessExpiresOn = null,
    Guid? CoursePlanPrincipalId = null,
    Guid? CoursePlanId = null) : ICommand<Guid>;

public class EnrollInCourseCommandValidator : AbstractValidator<EnrollInCourseCommand>
{
    public EnrollInCourseCommandValidator()
    {
        RuleFor(x => x.StudentId).NotEmpty();
        RuleFor(x => x.CourseId).NotEmpty();
    }
}

public sealed class EnrollInCourseCommandHandler : IRequestHandler<EnrollInCourseCommand, ErrorOr<Guid>>
{
    private readonly IEnrollmentRepository _enrollmentRepository;
    private readonly ICourseRepository _courseRepository;
    private readonly ITenantProvider _tenantProvider;
    private readonly IPrincipalLookupService _principalLookupService;
    private readonly ILogger<EnrollInCourseCommandHandler> _logger;

    public EnrollInCourseCommandHandler(
        IEnrollmentRepository enrollmentRepository,
        ICourseRepository courseRepository,
        ITenantProvider tenantProvider,
        IPrincipalLookupService principalLookupService,
        ILogger<EnrollInCourseCommandHandler> logger)
    {
        _enrollmentRepository = enrollmentRepository;
        _courseRepository = courseRepository;
        _tenantProvider = tenantProvider;
        _principalLookupService = principalLookupService;
        _logger = logger;
    }

    public async Task<ErrorOr<Guid>> Handle(EnrollInCourseCommand request, CancellationToken cancellationToken)
    {
        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null) return Error.Unauthorized("Tenant.NotFound", "Tenant not found.");

        // Verify course exists (plans included: self-serve enroll derives its plan below)
        var course = await _courseRepository.Query(request.CourseId)
            //.WithSections()
            //.WithItems()
            .WithPlans()
            .ExecuteAsync(cancellationToken);
        if (course is null) return Error.NotFound("Course.NotFound", "Course not found.");

        var selectedPlan = request.CoursePlanId is Guid requestedPlanId
            ? course.Plans.FirstOrDefault(p => p.Id == requestedPlanId)
            : (course.Plans.Count == 1 ? course.Plans.Single() : null);

        if (request.CoursePlanId is not null && selectedPlan is null)
            return Error.NotFound("Course.Plan", "Plan not found.");

        var coursePlanId = selectedPlan?.Id;
        var accessExpiresOn = request.AccessExpiresOn ?? (selectedPlan?.AccessWindowDays is int windowDays
            ? DateTime.UtcNow.AddDays(windowDays)
            : (DateTime?)null);
        var coursePlanPrincipalId = request.CoursePlanPrincipalId ?? selectedPlan?.PrincipalId;

        if (coursePlanPrincipalId is Guid principalId && principalId != Guid.Empty)
        {
            var validationResult = await _principalLookupService.EnsureActiveTenantPrincipalAsync(
                principalId,
                tenantId.Value,
                $"Principal '{principalId}' has been deleted and cannot be used for new enrollments.",
                cancellationToken);
            if (validationResult.IsError) return validationResult.Errors;
        }

        // Check if already enrolled
        var existingEnrollment = await _enrollmentRepository.GetFirst(e => e.StudentId == request.StudentId && e.CourseId == request.CourseId, cancellationToken);
        if (existingEnrollment is not null) return Error.Conflict("Enrollment.Exists", "Student is already enrolled in this course.");

        var enrollmentId = Guid.NewGuid();
        var enrollmentResult = Enrollment.Create(
            enrollmentId,
            tenantId.Value,
            request.StudentId,
            request.CourseId,
            accessExpiresOn,
            coursePlanPrincipalId,
            coursePlanId);

        if (enrollmentResult.IsError) return enrollmentResult.Errors;

        _enrollmentRepository.Add(enrollmentResult.Value);
        _logger.LogInformation("Student {StudentId} enrolled in Course {CourseId}.", request.StudentId, request.CourseId);

        return enrollmentId;
    }
}
