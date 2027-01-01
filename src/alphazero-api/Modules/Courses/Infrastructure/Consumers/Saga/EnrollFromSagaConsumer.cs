using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Enroll;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.IntegrationEvents;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers.Saga;

public class EnrollFromSagaConsumer(
    ICoursesModule coursesModule,
    ICourseRepository courseRepository,
    ILogger<EnrollFromSagaConsumer> logger) : IConsumer<EnrollFromSagaCommand>
{
    public async Task Consume(ConsumeContext<EnrollFromSagaCommand> context)
    {
        var course = await courseRepository.Query(context.Message.CourseId)
            .WithPlans()
            .ExecuteAsync(context.CancellationToken);
        if (course == null)
        {
            await context.Publish(new EnrollmentFailedEvent(context.Message.CorrelationId, "Course not found."));
            return;
        }

        var plan = course.Plans.FirstOrDefault(p => string.Equals(p.Name, context.Message.Plan, StringComparison.OrdinalIgnoreCase));
        if (plan == null)
        {
            logger.LogError("Saga Enrollment Failed for User {UserId} in Course {CourseId}. Error: Plan '{Plan}' not found on Course",
                context.Message.UserId, context.Message.CourseId, context.Message.Plan);
            await context.Publish(new EnrollmentFailedEvent(context.Message.CorrelationId, $"Plan '{context.Message.Plan}' not found on Course"));
            return;
        }

        DateTime? accessExpiresOn = plan.AccessWindowDays is int windowDays ? DateTime.UtcNow.AddDays(windowDays) : null;
        var command = new EnrollInCourseCommand(
            context.Message.UserId,
            context.Message.CourseId,
            accessExpiresOn,
            plan.PrincipalId,
            plan.Id);
        var result = await coursesModule.Send(command, context.CancellationToken);

        if (result.IsError)
        {
            logger.LogError("Saga Enrollment Failed for User {UserId} in Course {CourseId}. Error: {Errors}",
                context.Message.UserId, context.Message.CourseId, string.Join(", ", result.Errors.Select(e => e.Description)));

            await context.Publish(new EnrollmentFailedEvent(context.Message.CorrelationId, "Enrollment command failed."));
            return;
        }

        DateTimeOffset? expiresAt = accessExpiresOn is { } dt
            ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc))
            : null;
        await context.Publish(new EnrolledFromSagaEvent(context.Message.CorrelationId, plan.PrincipalId, expiresAt));
    }
}
