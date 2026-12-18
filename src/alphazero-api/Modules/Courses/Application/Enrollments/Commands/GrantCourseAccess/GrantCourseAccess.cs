using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Enroll;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.Domain.Services;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace AlphaZero.Modules.Courses.Application.Enrollments.Commands.GrantCourseAccess;

/// <summary>
/// Courses-owned source-aware access grant. Both Library (AccessCode) and Payments
/// (Purchase) origins map their integration facts into this one command. All policy —
/// ARN validation, plan selection, enrollment, failure parking — is
/// owned here so callers stay thin adapters.
/// Always completes with Success: a parked failure is the business outcome and must commit.
/// </summary>
public record GrantCourseAccessCommand(
    Guid SourceId,
    string SourceType,
    Guid UserId,
    Guid TenantId,
    string TargetResourceArn,
    JsonDocument? Metadata = null) : ICommand<Success>, ITransactionalCommand;

public class GrantCourseAccessCommandValidator : AbstractValidator<GrantCourseAccessCommand>
{
    public GrantCourseAccessCommandValidator()
    {
        RuleFor(x => x.SourceId).NotEmpty();
        RuleFor(x => x.SourceType).NotEmpty();
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.TenantId).NotEmpty();
    }
}

/// <summary>The shared implementation. Not a MediatR handler: each source shape gets its own
/// thin handler so assembly scanning registers exactly one handler per command type.</summary>
public class GrantCourseAccessProcessor(
    ICourseRepository courseRepository,
    IEnrollmentRepository enrollmentRepository,
    IFailedProvisioningRecordRepository failedProvisioningRepository,
    CoursePlanSelector planSelector,
    ISender mediator,
    ILogger<GrantCourseAccessCommandHandler> logger)
{
    public async Task<ErrorOr<Success>> Handle(GrantCourseAccessCommand request, CancellationToken cancellationToken)
    {
        var tenantId = request.TenantId;
        var sourceId = request.SourceId;
        var sourceType = request.SourceType;
        var userId = request.UserId;
        var arnString = request.TargetResourceArn ?? string.Empty;

        // 1. Validate TargetResourceArn and extract CourseId
        var arnResult = ResourceArn.Create(arnString);
        var arn = arnResult.IsError ? null : arnResult.Value;

        var courseId = arn?.ExtractCourseId();
        if (courseId is null || courseId == Guid.Empty)
        {
            if (arn != null && arn.IsType("course"))
            {
                try { courseId = arn.GetCourseId(); }
                catch { courseId = null; }
            }
        }

        if (courseId is null || courseId == Guid.Empty)
        {
            await ParkAsync(
                tenantId, sourceType, sourceId, userId, arnString,
                $"Invalid or malformed target resource ARN '{arnString}'. Course ID could not be extracted.",
                cancellationToken);
            return Result.Success;
        }

        // 2. Storm-safety & at-least-once idempotency
        var existingEnrollment = await enrollmentRepository.GetFirst(
            e => e.StudentId == userId && e.CourseId == courseId.Value,
            cancellationToken);

        if (existingEnrollment != null)
        {
            logger.LogInformation(
                "{SourceType} {SourceId} for User {UserId} in Course {CourseId} already has active enrollment {EnrollmentId}. Idempotent duplicate handled.",
                sourceType, sourceId, userId, courseId.Value, existingEnrollment.Id);

            await failedProvisioningRepository.MarkProvisionedIfExistsAsync(tenantId, sourceType, sourceId, cancellationToken);
            return Result.Success;
        }

        var existingRecord = await failedProvisioningRepository.GetBySourceAsync(tenantId, sourceType, sourceId, cancellationToken);

        if (existingRecord != null && existingRecord.Status == ProvisioningStatus.Provisioned)
        {
            logger.LogInformation(
                "{SourceType} {SourceId} already marked Provisioned. Idempotent duplicate handled.", sourceType, sourceId);
            return Result.Success;
        }

        // 3. Validate Course existence in Courses domain
        var course = await courseRepository.Query(courseId.Value)
            .WithPlans()
            .ExecuteAsync(cancellationToken);

        if (course is null)
        {
            await ParkAsync(tenantId, sourceType, sourceId, userId, arnString,
                $"Course '{courseId.Value}' was not found in Courses domain.", cancellationToken);
            return Result.Success;
        }

        // 4. Resolve plan strictly: metadata "plan" reference, legacy /plan/ ARN
        // segment, or (only unambiguously) the course's single plan.
        var planResult = planSelector.SelectPlan(course, request.Metadata, arn);
        if (planResult.IsError)
        {
            await ParkAsync(tenantId, sourceType, sourceId, userId, arnString,
                string.Join(", ", planResult.Errors.Select(e => e.Description)), cancellationToken);
            return Result.Success;
        }

        var selectedPlan = planResult.Value;
        var principalId = selectedPlan.PrincipalId;

        // 5. Create enrollment via nested command (fires EnrollmentCreated domain & integration events)
        var accessExpiresOn = selectedPlan.AccessWindowDays is { } windowDays
            ? DateTime.UtcNow.AddDays(windowDays)
            : (DateTime?)null;

        var enrollCommand = new EnrollInCourseCommand(
            userId,
            courseId.Value,
            accessExpiresOn,
            principalId,
            selectedPlan.Id);

        var enrollResult = await mediator.Send(enrollCommand, cancellationToken);

        if (enrollResult.IsError)
        {
            if (enrollResult.FirstError.Code == "Enrollment.Exists")
            {
                logger.LogInformation(
                    "Student {UserId} is already enrolled in Course {CourseId} (Enrollment.Exists). Idempotent duplicate handled.",
                    userId, courseId.Value);

                await failedProvisioningRepository.MarkProvisionedIfExistsAsync(tenantId, sourceType, sourceId, cancellationToken);
                return Result.Success;
            }

            await ParkAsync(tenantId, sourceType, sourceId, userId, arnString,
                $"Enrollment creation failed: {string.Join(", ", enrollResult.Errors.Select(e => e.Description))}",
                cancellationToken);
            return Result.Success;
        }

        // 6. Mark successfully provisioned
        if (existingRecord != null)
        {
            await failedProvisioningRepository.MarkProvisionedIfExistsAsync(tenantId, sourceType, sourceId, cancellationToken);
        }

        logger.LogInformation(
            "Successfully provisioned access for User {UserId} in Course {CourseId} (Enrollment {EnrollmentId}, Principal {PrincipalId}) from {SourceType} {SourceId}.",
            userId, courseId.Value, enrollResult.Value, principalId, sourceType, sourceId);

        return Result.Success;
    }

    private async Task ParkAsync(
        Guid tenantId,
        string sourceType,
        Guid sourceId,
        Guid userId,
        string targetResourceArn,
        string reason,
        CancellationToken cancellationToken)
    {
        logger.LogWarning(
            "Parking failed provisioning for {SourceType} {SourceId}, User {UserId}, Resource '{Resource}'. Reason: {Reason}",
            sourceType, sourceId, userId, targetResourceArn, reason);

        await failedProvisioningRepository.ParkFailureAsync(
            tenantId, sourceType, sourceId, userId, targetResourceArn, reason, cancellationToken);
    }
}

public sealed class GrantCourseAccessCommandHandler(
    ICourseRepository courseRepository,
    IEnrollmentRepository enrollmentRepository,
    IFailedProvisioningRecordRepository failedProvisioningRepository,
    CoursePlanSelector planSelector,
    ISender mediator,
    ILogger<GrantCourseAccessCommandHandler> logger)
    : GrantCourseAccessProcessor(
        courseRepository, enrollmentRepository,
        failedProvisioningRepository, planSelector, mediator, logger),
      IRequestHandler<GrantCourseAccessCommand, ErrorOr<Success>>
{
}
