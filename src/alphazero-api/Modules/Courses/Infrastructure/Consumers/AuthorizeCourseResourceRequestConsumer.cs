using AlphaZero.Modules.Courses.Application.Courses.Queries.AuthorizeCourseResource;
using AlphaZero.Modules.Courses.IntegrationEvents;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers;

public sealed class AuthorizeCourseResourceRequestConsumer(
    ICoursesModule coursesModule,
    ILogger<AuthorizeCourseResourceRequestConsumer> logger)
    : IConsumer<AuthorizeCourseResourceRequest>
{
    public async Task Consume(ConsumeContext<AuthorizeCourseResourceRequest> context)
    {
        var m = context.Message;
        try
        {
            var result = await coursesModule.Send(
                new AuthorizeCourseResourceQuery(
                    m.TenantId,
                    m.UserId,
                    m.AuthenticationMethod,
                    m.CourseId,
                    m.ResourceId,
                    m.ExpectedResourceType),
                context.CancellationToken);

            await context.RespondAsync(result.IsError
                ? AuthorizeCourseResourceResponse.Deny(result.FirstError.Code)
                : result.Value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex,
                "Failed to authorize course resource {ResourceId} in course {CourseId} for tenant {TenantId}.",
                m.ResourceId, m.CourseId, m.TenantId);
            await context.RespondAsync(AuthorizeCourseResourceResponse.Deny("CourseResource.AuthorizationError"));
        }
    }
}
