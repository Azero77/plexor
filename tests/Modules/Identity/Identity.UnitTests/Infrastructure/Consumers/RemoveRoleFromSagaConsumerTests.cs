using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Modules.Identity.Application;
using AlphaZero.Modules.Identity.Application.Principals.Commands.RemovePrincipalFromUser;
using AlphaZero.Modules.Identity.Infrastructure.Consumers.Saga;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MassTransit;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace AlphaZero.Modules.Identity.UnitTests.Infrastructure.Consumers;

public class RemoveRoleFromSagaConsumerTests
{
    private readonly IIdentityModule _identityModule = Substitute.For<IIdentityModule>();
    private readonly ILogger<RemoveRoleFromSagaConsumer> _logger = Substitute.For<ILogger<RemoveRoleFromSagaConsumer>>();
    private readonly RemoveRoleFromSagaConsumer _consumer;

    public RemoveRoleFromSagaConsumerTests()
    {
        _consumer = new RemoveRoleFromSagaConsumer(_identityModule, _logger);
    }

    [Fact]
    public async Task Consume_Should_RemoveNamedPrincipal_AndPublishRemovedEvent()
    {
        var correlationId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var courseArn = ResourceArn.ForCourse(Guid.NewGuid(), Guid.NewGuid());

        var context = Substitute.For<ConsumeContext<RemoveRoleFromSagaCommand>>();
        context.Message.Returns(new RemoveRoleFromSagaCommand(correlationId, userId, courseArn, principalId));
        _identityModule.Send(Arg.Any<RemovePrincipalFromUserCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success);

        await _consumer.Consume(context);

        await _identityModule.Received(1).Send(
            Arg.Is<RemovePrincipalFromUserCommand>(c =>
                c.TenantUserId == userId &&
                c.PrincipalId == principalId &&
                c.ResourceArn == courseArn.ToString()),
            Arg.Any<CancellationToken>());
        await context.Received(1).Publish(
            Arg.Is<RoleRemovedFromSagaEvent>(e => e.CorrelationId == correlationId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Consume_Should_TreatMissingPrincipalAsNoOp_AndPublishRemovedEvent()
    {
        var correlationId = Guid.NewGuid();
        var context = Substitute.For<ConsumeContext<RemoveRoleFromSagaCommand>>();
        context.Message.Returns(new RemoveRoleFromSagaCommand(
            correlationId, Guid.NewGuid(), ResourceArn.ForCourse(Guid.NewGuid(), Guid.NewGuid()), PrincipalId: null));

        await _consumer.Consume(context);

        await _identityModule.DidNotReceive().Send(Arg.Any<RemovePrincipalFromUserCommand>(), Arg.Any<CancellationToken>());
        await context.Received(1).Publish(
            Arg.Is<RoleRemovedFromSagaEvent>(e => e.CorrelationId == correlationId),
            Arg.Any<CancellationToken>());
    }
}
