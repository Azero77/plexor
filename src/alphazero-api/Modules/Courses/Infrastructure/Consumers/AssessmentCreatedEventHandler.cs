using AlphaZero.Modules.Assessments.IntegrationEvents;
using AlphaZero.Modules.Courses.Application.Courses.Commands.Assets;
using AlphaZero.Shared.Domain;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers;

public class AssessmentCreatedEventHandler : IConsumer<AssessmentCreatedIntegrationEvent>
{
    private readonly ICoursesModule _coursesModule;
    private readonly ILogger<AssessmentCreatedEventHandler> _logger;

    public AssessmentCreatedEventHandler(
        ICoursesModule coursesModule,
        ILogger<AssessmentCreatedEventHandler> logger)
    {
        _coursesModule = coursesModule;
        _logger = logger;
    }

    public async Task Consume(ConsumeContext<AssessmentCreatedIntegrationEvent> context)
    {
        var msg = context.Message;

        if (string.IsNullOrWhiteSpace(msg.TargetResourceArn))
            return;

        if (!ResourceArn.TryParse(msg.TargetResourceArn, out var arn))
            return;

        if (!string.Equals(arn.TenantIdString, msg.TenantId.ToString("D"), StringComparison.OrdinalIgnoreCase))
            return;

        var courseId = arn.ExtractCourseId();
        if (courseId is null)
            return;

        var command = new CreateAssessmentCourseAssetCommand(
            msg.AssessmentId,
            msg.TenantId,
            courseId.Value,
            string.IsNullOrWhiteSpace(msg.Title) ? $"Assessment {msg.AssessmentId:N}" : msg.Title);

        var result = await _coursesModule.Send(command, context.CancellationToken);

        if (result.IsError)
            _logger.LogWarning("Failed to create AssessmentCourseAsset for Assessment {AssessmentId}: {Errors}",
                msg.AssessmentId, string.Join(", ", result.Errors.Select(e => e.Description)));
        else
            _logger.LogInformation("Created AssessmentCourseAsset for Assessment {AssessmentId} in Course {CourseId}.",
                msg.AssessmentId, courseId.Value);
    }
}
