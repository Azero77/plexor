using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Modules.Identity.Application;
using AlphaZero.Modules.Identity.Application.Principals.Commands.RemovePrincipalFromUser;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Identity.Infrastructure.Consumers.Saga;

public class RemoveRoleFromSagaConsumer(IIdentityModule identityModule, ILogger<RemoveRoleFromSagaConsumer> logger) : IConsumer<RemoveRoleFromSagaCommand>
{
    public async Task Consume(ConsumeContext<RemoveRoleFromSagaCommand> context)
    {
        if (context.Message.PrincipalId is not Guid principalId || principalId == Guid.Empty)
        {
            logger.LogInformation(
                "Saga Authorization Removal skipped for User {UserId} in Course {Course} because no PrincipalId was provided.",
                context.Message.UserId, context.Message.Course.ToString());

            await context.Publish(new RoleRemovedFromSagaEvent(context.Message.CorrelationId));
            return;
        }

        var command = new RemovePrincipalFromUserCommand(
            context.Message.UserId,
            principalId,
            context.Message.Course.ToString());

        var result = await identityModule.Send(command, context.CancellationToken);

        if (result.IsError)
        {
            logger.LogError("Saga Authorization Removal Failed for User {UserId} in Course {Course}. Error: {Errors}",
                context.Message.UserId, context.Message.Course.ToString(), string.Join(", ", result.Errors.Select(e => e.Description)));

            await context.Publish(new RoleRemovalFailedEvent(context.Message.CorrelationId, "Role removal failed."));
            return;
        }

        await context.Publish(new RoleRemovedFromSagaEvent(context.Message.CorrelationId));
    }
}
