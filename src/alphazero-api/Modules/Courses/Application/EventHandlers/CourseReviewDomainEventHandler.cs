using AlphaZero.Modules.Courses.Domain.Events;
using AlphaZero.Modules.Courses.IntegrationEvents;
using MassTransit;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.EventHandlers;

public sealed class CourseReviewDomainEventHandler(IPublishEndpoint moduleBus)
    : INotificationHandler<CourseApprovedDomainEvent>,
      INotificationHandler<CourseRejectedDomainEvent>
{
    public Task Handle(CourseApprovedDomainEvent notification, CancellationToken cancellationToken) =>
        moduleBus.Publish(new CourseApprovedIntegrationEvent(
            notification.Id,
            notification.TenantId,
            notification.CourseId,
            notification.CourseTitle,
            notification.SubmitterId,
            notification.OccurredOnUtc), cancellationToken);

    public Task Handle(CourseRejectedDomainEvent notification, CancellationToken cancellationToken) =>
        moduleBus.Publish(new CourseRejectedIntegrationEvent(
            notification.Id,
            notification.TenantId,
            notification.CourseId,
            notification.CourseTitle,
            notification.SubmitterId,
            notification.RejectionReason,
            notification.OccurredOnUtc), cancellationToken);
}
