using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Modules.Identity.Application;
using AlphaZero.Modules.Identity.Application.Principals.Commands.AssignPrincipalToUser;
using AlphaZero.Modules.Identity.Infrastructure.Consumers;
using AlphaZero.Shared.Infrastructure.Tenats;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace AlphaZero.Modules.Identity.UnitTests.Infrastructure.Consumers;

public class EnrollmentCreatedIntegrationEventConsumerTests
{
    private readonly IIdentityModule _identityModule;
    private readonly ITenantProvider _tenantProvider;
    private readonly ILogger<EnrollmentCreatedIntegrationEventConsumer> _logger;
    private readonly EnrollmentCreatedIntegrationEventConsumer _consumer;

    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid StudentId = Guid.NewGuid();
    private static readonly Guid CourseId = Guid.NewGuid();
    private static readonly Guid EnrollmentId = Guid.NewGuid();

    public EnrollmentCreatedIntegrationEventConsumerTests()
    {
        _identityModule = Substitute.For<IIdentityModule>();
        _tenantProvider = Substitute.For<ITenantProvider>();
        _tenantProvider.GetTenant().Returns(TenantId);
        _logger = Substitute.For<ILogger<EnrollmentCreatedIntegrationEventConsumer>>();

        _consumer = new EnrollmentCreatedIntegrationEventConsumer(
            _identityModule,
            _tenantProvider,
            _logger);
    }

    [Fact]
    public async Task Consume_ShouldAssignPlanPrincipal_WhenEventCarriesIt()
    {
        var planPrincipalId = Guid.NewGuid();
        var expiresAt = DateTimeOffset.UtcNow.AddDays(30);
        var context = Substitute.For<ConsumeContext<EnrollmentCreatedIntegrationEvent>>();
        context.Message.Returns(new EnrollmentCreatedIntegrationEvent(EnrollmentId, StudentId, CourseId, TenantId, CoursePlanPrincipalId: planPrincipalId, ExpiresAt: expiresAt));

        _identityModule.Send(Arg.Any<AssignPrincipalToUserCommand>(), Arg.Any<CancellationToken>())
            .Returns(Guid.NewGuid());

        await _consumer.Consume(context);

        var expectedArn = $"az:course:{TenantId}:courses/course/{CourseId}";
        await _identityModule.Received(1).Send(Arg.Is<AssignPrincipalToUserCommand>(c =>
            c.TenantUserId == StudentId &&
            c.PrincipalId == planPrincipalId &&
            c.ResourceArn == expectedArn &&
            c.ExpiresAt == expiresAt), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Consume_ShouldFallbackToTenantProvider_WhenEventTenantIdIsEmpty()
    {
        var planPrincipalId = Guid.NewGuid();
        var context = Substitute.For<ConsumeContext<EnrollmentCreatedIntegrationEvent>>();
        context.Message.Returns(new EnrollmentCreatedIntegrationEvent(EnrollmentId, StudentId, CourseId, Guid.Empty, CoursePlanPrincipalId: planPrincipalId));

        _identityModule.Send(Arg.Any<AssignPrincipalToUserCommand>(), Arg.Any<CancellationToken>())
            .Returns(Guid.NewGuid());

        await _consumer.Consume(context);

        var expectedArn = $"az:course:{TenantId}:courses/course/{CourseId}";
        await _identityModule.Received(1).Send(Arg.Is<AssignPrincipalToUserCommand>(c =>
            c.TenantUserId == StudentId &&
            c.PrincipalId == planPrincipalId &&
            c.ResourceArn == expectedArn), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Consume_ShouldNotAssignTemplatePrincipal_WhenPrincipalMissingOrEmpty(string? rawPrincipalId)
    {
        Guid? principalId = rawPrincipalId is null ? null : Guid.Parse(rawPrincipalId);
        var context = Substitute.For<ConsumeContext<EnrollmentCreatedIntegrationEvent>>();
        context.Message.Returns(new EnrollmentCreatedIntegrationEvent(EnrollmentId, StudentId, CourseId, TenantId, CoursePlanPrincipalId: principalId));

        await _consumer.Consume(context);

        await _identityModule.DidNotReceive().Send(Arg.Any<AssignPrincipalToUserCommand>(), Arg.Any<CancellationToken>());
    }
}
