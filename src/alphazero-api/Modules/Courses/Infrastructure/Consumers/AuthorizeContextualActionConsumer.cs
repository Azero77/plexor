using AlphaZero.Modules.Courses.Application.Courses.Queries.AuthorizeContextualAction;
using AlphaZero.Shared.Authorization;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers;

public sealed class AuthorizeContextualActionConsumer(
    ICoursesModule coursesModule,
    ILogger<AuthorizeContextualActionConsumer> logger)
    : IConsumer<AuthorizeContextualActionRequest>
{
    public async Task Consume(ConsumeContext<AuthorizeContextualActionRequest> context)
    {
        var m = context.Message;
        try
        {
            var result = await coursesModule.Send(
                new AuthorizeContextualActionQuery(m),
                context.CancellationToken);

            var response = result.IsError
                ? new AuthorizeContextualActionResponse(Allowed: false, ErrorCode: "Access.Denied")
                : result.Value;

            await context.RespondAsync(response);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex,
                "Failed to authorize contextual action {Permission} on {ContextArn} for tenant {TenantId}.",
                m.RequiredPermission, m.ContextResourceArn, m.TenantId);
            throw;
        }
    }
}

public sealed class AuthorizeContextualActionConsumerDefinition
    : ConsumerDefinition<AuthorizeContextualActionConsumer>
{
    public AuthorizeContextualActionConsumerDefinition()
    {
        EndpointName = "auth-courses";
    }
}
