using AlphaZero.Modules.Courses.Application.Enrollments.Commands.GrantCourseAccess;
using AlphaZero.Modules.Courses.Application.Enrollments.Commands.RevokeCourseAccess;
using AlphaZero.Modules.Courses.Infrastructure.Consumers;
using AlphaZero.Modules.Payments.IntegrationEvents;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Infrastructure.Consumers;

public class PurchaseActivationConsumerTests
{
    private readonly ICoursesModule _coursesModule = Substitute.For<ICoursesModule>();
    private readonly ITenantProvider _tenantProvider = Substitute.For<ITenantProvider>();
    private readonly IAmbientTenantContext _ambientTenant = new AmbientTenantContext();

    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid PurchaseId = Guid.NewGuid();
    private static readonly Guid PlanId = Guid.NewGuid();
    private static readonly Guid AuditReference = Guid.NewGuid();

    [Fact]
    public async Task Consume_Should_MapActivationToPurchaseGrant_WithSynthesizedPlan()
    {
        var arn = $"az:course:{TenantId}:courses/course/{Guid.NewGuid()}";
        var msg = new PurchaseActivatedIntegrationEvent(
            Guid.NewGuid(), TenantId, PurchaseId, Guid.NewGuid(), arn,
            new PurchaseActivationMetadata(PlanId, "CoursePlan", "Standard"), AuditReference);
        string? capturedPlan = null;
        GrantCourseAccessCommand? captured = null;
        _coursesModule.Send(Arg.Any<GrantCourseAccessCommand>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                captured = (GrantCourseAccessCommand)call[0];
                capturedPlan = captured.Metadata!.RootElement.GetProperty("plan").GetString();
                return new Success();
            });

        await new PurchaseActivatedConsumer(_coursesModule, _tenantProvider, _ambientTenant,
            Substitute.For<ILogger<PurchaseActivatedConsumer>>()).Consume(CreateContext(msg));

        captured.Should().NotBeNull();
        captured!.SourceId.Should().Be(PurchaseId);
        captured.SourceType.Should().Be("Purchase");
        captured.UserId.Should().Be(msg.UserId);
        captured.TenantId.Should().Be(TenantId);
        captured.TargetResourceArn.Should().Be(arn);
        capturedPlan.Should().Be(PlanId.ToString());
    }

    [Fact]
    public async Task Consume_Should_MapRevocationCauseFactsVerbatim()
    {
        var causeId = Guid.NewGuid();
        var msg = new PurchaseAccessRevocationRequestedIntegrationEvent(
            Guid.NewGuid(), TenantId, PurchaseId, Guid.NewGuid(),
            $"az:course:{TenantId}:courses/course/{Guid.NewGuid()}", "Dispute", causeId, AuditReference);
        _coursesModule.Send(Arg.Any<RevokeCourseAccessCommand>(), Arg.Any<CancellationToken>()).Returns(new Success());

        await new PurchaseAccessRevocationRequestedConsumer(_coursesModule, _tenantProvider, _ambientTenant,
            Substitute.For<ILogger<PurchaseAccessRevocationRequestedConsumer>>()).Consume(CreateContext(msg));

        await _coursesModule.Received().Send(
            Arg.Is<RevokeCourseAccessCommand>(c =>
                c.SourceId == PurchaseId &&
                c.SourceType == "Purchase" &&
                c.UserId == msg.UserId &&
                c.TenantId == TenantId &&
                c.Cause.CauseType == "Dispute" &&
                c.Cause.CauseId == causeId &&
                c.Cause.AuditReference == AuditReference),
            Arg.Any<CancellationToken>());
    }

    private static ConsumeContext<T> CreateContext<T>(T message) where T : class
    {
        var context = Substitute.For<ConsumeContext<T>>();
        context.Message.Returns(message);
        context.CancellationToken.Returns(CancellationToken.None);
        return context;
    }
}
