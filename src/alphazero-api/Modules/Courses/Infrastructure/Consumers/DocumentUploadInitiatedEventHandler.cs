using AlphaZero.Modules.Courses.Application.Courses.Commands.Assets;
using AlphaZero.Modules.Documents.IntegrationEvents;
using AlphaZero.Shared.Domain;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers;

public class DocumentUploadInitiatedEventHandler : IConsumer<DocumentUploadInitiatedEvent>
{
    private readonly ICoursesModule _coursesModule;
    private readonly ILogger<DocumentUploadInitiatedEventHandler> _logger;

    public DocumentUploadInitiatedEventHandler(
        ICoursesModule coursesModule,
        ILogger<DocumentUploadInitiatedEventHandler> logger)
    {
        _coursesModule = coursesModule;
        _logger = logger;
    }

    public async Task Consume(ConsumeContext<DocumentUploadInitiatedEvent> context)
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

        var command = new EnsureCourseAssetCommand(
            msg.TenantId,
            courseId.Value,
            ResourceArn.ForDocument(msg.TenantId, msg.DocumentId),
            string.IsNullOrWhiteSpace(msg.Title) ? $"Document {msg.DocumentId:N}" : msg.Title,
            MarkAvailable: false,
            FileName: string.IsNullOrWhiteSpace(msg.FileName) ? $"{msg.DocumentId:N}.bin" : msg.FileName,
            ContentType: msg.ContentType,
            FileSizeBytes: msg.FileSizeBytes);

        var result = await _coursesModule.Send(command, context.CancellationToken);

        if (result.IsError)
            _logger.LogWarning("Failed to create DocumentCourseAsset for Document {DocumentId}: {Errors}",
                msg.DocumentId, string.Join(", ", result.Errors.Select(e => e.Description)));
        else
            _logger.LogInformation("Created Pending DocumentCourseAsset for Document {DocumentId} in Course {CourseId}.",
                msg.DocumentId, courseId.Value);
    }
}
