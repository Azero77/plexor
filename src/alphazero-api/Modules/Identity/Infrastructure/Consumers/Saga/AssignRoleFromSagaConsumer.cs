using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Modules.Identity.Application;
using AlphaZero.Modules.Identity.Application.Principals.Commands.AssignPrincipalToUser;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Identity.Infrastructure.Consumers.Saga;

public class AssignRoleFromSagaConsumer(IIdentityModule identityModule, ILogger<AssignRoleFromSagaConsumer> logger) : IConsumer<AssignRoleFromSagaCommand>
{
    public async Task Consume(ConsumeContext<AssignRoleFromSagaCommand> context)
    {
        var command = new AssignPrincipalToUserCommand(
            context.Message.UserId,
            context.Message.PrincipalId,
            context.Message.Course.ToString(),
            context.Message.ExpiresAt);

        var result = await identityModule.Send(command, context.CancellationToken);

        if (result.IsError)
        {
            logger.LogError("Saga Authorization Failed for User {UserId} in Course {Course}. Error: {Errors}",
                context.Message.UserId, context.Message.Course.ToString(), string.Join(", ", result.Errors.Select(e => e.Description)));

            await context.Publish(new RoleAssignmentFailedEvent(context.Message.CorrelationId, "Role assignment failed."));
            return;
        }

        await context.Publish(new RoleAssignedFromSagaEvent(context.Message.CorrelationId));
    }
}
