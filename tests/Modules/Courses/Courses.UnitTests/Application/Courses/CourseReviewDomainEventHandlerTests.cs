using AlphaZero.Modules.Courses.Application.EventHandlers;
using AlphaZero.Modules.Courses.Domain.Events;
using AlphaZero.Modules.Courses.IntegrationEvents;
using FluentAssertions;
using MassTransit;
using NSubstitute;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Courses;

public class CourseReviewDomainEventHandlerTests
{
    [Fact]
    public async Task Handle_CourseApprovedDomainEvent_Should_PublishIntegrationEvent()
    {
        var publishEndpoint = Substitute.For<IPublishEndpoint>();
        var handler = new CourseReviewDomainEventHandler(publishEndpoint);
        var courseId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var submitterId = Guid.NewGuid();
        var occurredOn = DateTime.UtcNow;

        var domainEvent = new CourseApprovedDomainEvent(courseId, tenantId, "Algebra I", submitterId, occurredOn);

        await handler.Handle(domainEvent, CancellationToken.None);

        await publishEndpoint.Received(1).Publish(
            Arg.Is<CourseApprovedIntegrationEvent>(e =>
                e.EventId == domainEvent.Id &&
                e.TenantId == tenantId &&
                e.CourseId == courseId &&
                e.CourseTitle == "Algebra I" &&
                e.SubmitterId == submitterId &&
                e.OccurredOnUtc == occurredOn),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_CourseRejectedDomainEvent_Should_PublishIntegrationEventWithReason()
    {
        var publishEndpoint = Substitute.For<IPublishEndpoint>();
        var handler = new CourseReviewDomainEventHandler(publishEndpoint);
        var courseId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var submitterId = Guid.NewGuid();
        var occurredOn = DateTime.UtcNow;

        var domainEvent = new CourseRejectedDomainEvent(courseId, tenantId, "Algebra I", submitterId, "Audio too quiet", occurredOn);

        await handler.Handle(domainEvent, CancellationToken.None);

        await publishEndpoint.Received(1).Publish(
            Arg.Is<CourseRejectedIntegrationEvent>(e =>
                e.EventId == domainEvent.Id &&
                e.TenantId == tenantId &&
                e.CourseId == courseId &&
                e.CourseTitle == "Algebra I" &&
                e.SubmitterId == submitterId &&
                e.RejectionReason == "Audio too quiet" &&
                e.OccurredOnUtc == occurredOn),
            Arg.Any<CancellationToken>());
    }
}
