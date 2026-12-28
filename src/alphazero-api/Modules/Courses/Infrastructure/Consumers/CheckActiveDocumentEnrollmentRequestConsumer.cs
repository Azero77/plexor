using AlphaZero.Modules.Courses.Application.Enrollments.Queries.CheckActiveDocumentEnrollment;
using AlphaZero.Modules.Courses.IntegrationEvents;
using MassTransit;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers;

public sealed class CheckActiveDocumentEnrollmentRequestConsumer(ICoursesModule coursesModule)
    : IConsumer<CheckActiveDocumentEnrollmentRequest>
{
    public async Task Consume(ConsumeContext<CheckActiveDocumentEnrollmentRequest> context)
    {
        var message = context.Message;
        var result = await coursesModule.Send(
            new CheckActiveDocumentEnrollmentQuery(message.TenantId, message.UserId, message.DocumentId),
            context.CancellationToken);

        await context.RespondAsync(result.IsError
            ? new CheckActiveDocumentEnrollmentResponse(false, false, result.FirstError.Code)
            : new CheckActiveDocumentEnrollmentResponse(true, result.Value));
    }
}
