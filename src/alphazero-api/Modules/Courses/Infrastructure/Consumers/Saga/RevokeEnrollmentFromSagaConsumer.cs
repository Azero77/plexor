using AlphaZero.Modules.Courses.Application.Enrollments;
using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Deactivate;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Shared.Authorization;
using Autofac;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers.Saga;

public class RevokeEnrollmentFromSagaConsumer : IConsumer<RevokeEnrollmentFromSagaCommand>
{
    private readonly ICoursesModule _coursesModule;
    private readonly IEnrollmentRepository? _enrollmentRepository;
    private readonly ICourseRepository? _courseRepository;
    private readonly ILogger<RevokeEnrollmentFromSagaConsumer> _logger;

    public RevokeEnrollmentFromSagaConsumer(
        ICoursesModule coursesModule,
        ILogger<RevokeEnrollmentFromSagaConsumer> logger)
    {
        _coursesModule = coursesModule;
        _logger = logger;
    }

    public RevokeEnrollmentFromSagaConsumer(
        ICoursesModule coursesModule,
        IEnrollmentRepository enrollmentRepository,
        ICourseRepository courseRepository,
        ILogger<RevokeEnrollmentFromSagaConsumer> logger)
    {
        _coursesModule = coursesModule;
        _enrollmentRepository = enrollmentRepository;
        _courseRepository = courseRepository;
        _logger = logger;
    }

    public async Task Consume(ConsumeContext<RevokeEnrollmentFromSagaCommand> context)
    {
        var command = new DeactivateEnrollmentCommand(context.Message.UserId, context.Message.CourseId);

        // Story #10 (§3.5): the saga is an authorized system machine identity in IAM.
        // We pass the SystemServiceAuthorizationContext explicitly to the module dispatch,
        // seeding the child lifetime scope with honest actor credentials (no AsyncLocal).
        var systemContext = SystemServiceAuthorizationContext.Create(
            EnrollmentTransitionActor.RevocationSagaServiceName,
            EnrollmentPermissions.Deactivate);
        var result = await _coursesModule.Send(command, systemContext, context.CancellationToken);

        // Source-aware revocation is idempotent: no enrollment (or an already-inactive one)
        // is a successful no-op, not a saga failure.
        if (result.IsError && result.FirstError.Code == "Enrollment.NotFound")
        {
            await context.Publish(new EnrollmentRevokedFromSagaEvent(context.Message.CorrelationId, PrincipalId: null));
            return;
        }

        if (result.IsError)
        {
            _logger.LogError("Saga Enrollment Revocation Failed for User {UserId} in Course {CourseId}. Error: {Errors}",
                context.Message.UserId, context.Message.CourseId, string.Join(", ", result.Errors.Select(e => e.Description)));

            await context.Publish(new EnrollmentRevocationFailedEvent(context.Message.CorrelationId, "Enrollment revocation command failed."));
            return;
        }

        var principalId = await ResolvePlanPrincipalIdAsync(context.Message.UserId, context.Message.CourseId, context.CancellationToken);
        await context.Publish(new EnrollmentRevokedFromSagaEvent(context.Message.CorrelationId, principalId));
    }

    private async Task<Guid?> ResolvePlanPrincipalIdAsync(Guid userId, Guid courseId, CancellationToken cancellationToken)
    {
        if (_enrollmentRepository is not null && _courseRepository is not null)
            return await ResolveFromRepositoriesAsync(_enrollmentRepository, _courseRepository, userId, courseId, cancellationToken);

        using var scope = _coursesModule.CreateScope();
        var enrollmentRepository = scope.Resolve<IEnrollmentRepository>();
        var courseRepository = scope.Resolve<ICourseRepository>();
        return await ResolveFromRepositoriesAsync(enrollmentRepository, courseRepository, userId, courseId, cancellationToken);
    }

    private static async Task<Guid?> ResolveFromRepositoriesAsync(
        IEnrollmentRepository enrollmentRepository,
        ICourseRepository courseRepository,
        Guid userId,
        Guid courseId,
        CancellationToken cancellationToken)
    {
        var enrollment = await enrollmentRepository.GetByStudentAndCourseAsync(userId, courseId, cancellationToken);
        if (enrollment?.CoursePlanId is not Guid planId)
        {
            return null;
        }

        // Look up across ALL plans including soft-removed plans (ADR 0007) and soft-deleted courses.
        var course = await courseRepository.Query(courseId)
            .IgnoreQueryFilters()
            .WithPlans()
            .ExecuteAsync(cancellationToken);

        return course?.CatalogPlans.FirstOrDefault(p => p.Id == planId)?.PrincipalId;
    }
}
