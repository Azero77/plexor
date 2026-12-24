using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Modules.Tenants.IntegrationEvents;
using MassTransit;
using MediatR;

namespace AlphaZero.Modules.Tenants.Application.EventHandlers;

public sealed class TenantSuspendedDomainEventHandler(IPublishEndpoint moduleBus)
    : INotificationHandler<TenantSuspendedDomainEvent>
{
    public Task Handle(TenantSuspendedDomainEvent notification, CancellationToken cancellationToken) =>
        moduleBus.Publish(new TenantSuspendedIntegrationEvent(
            notification.Id,
            notification.TenantId,
            notification.Subdomain,
            notification.OccuredOn), cancellationToken);
}
