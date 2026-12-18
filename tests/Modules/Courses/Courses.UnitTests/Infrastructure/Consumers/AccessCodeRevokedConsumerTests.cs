using AlphaZero.Modules.Courses.Application.Enrollments.Commands.RevokeCourseAccess;
using AlphaZero.Modules.Courses.Infrastructure.Consumers;
using AlphaZero.Modules.Library.IntegrationEvents;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Infrastructure.Consumers;

public class AccessCodeRevokedConsumerTests
{
    [Fact]
    public async Task Consume_Should_MapLibraryRevocationToAccessCodeSourceAwareCommand()
    {
        var coursesModule = Substitute.For<ICoursesModule>();
        var tenantProvider = Substitute.For<ITenantProvider>();
        var ambientTenant = new AmbientTenantContext();
        var tenantId = Guid.NewGuid();
        var accessCodeId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var message = new AccessCodeRevokedIntegrationEvent(
            eventId, accessCodeId, Guid.NewGuid(), ResourceArn.ForCourse(tenantId, Guid.NewGuid()),
            DateTime.UtcNow, tenantId);
        coursesModule.Send(Arg.Any<RevokeCourseAccessCommand>(), Arg.Any<CancellationToken>()).Returns(new Success());

        var context = Substitute.For<ConsumeContext<AccessCodeRevokedIntegrationEvent>>();
        context.Message.Returns(message);
        context.CancellationToken.Returns(CancellationToken.None);

        await new AccessCodeRevokedConsumer(coursesModule, tenantProvider, ambientTenant,
            Substitute.For<ILogger<AccessCodeRevokedConsumer>>()).Consume(context);

        await coursesModule.Received().Send(
            Arg.Is<RevokeCourseAccessCommand>(c =>
                c.SourceId == accessCodeId &&
                c.SourceType == "AccessCode" &&
                c.UserId == message.UserId &&
                c.TenantId == tenantId &&
                c.Cause.CauseType == "LibraryAccessCodeRevocation" &&
                c.Cause.CauseId == accessCodeId &&
                c.Cause.AuditReference == eventId),
            Arg.Any<CancellationToken>());
    }
}
