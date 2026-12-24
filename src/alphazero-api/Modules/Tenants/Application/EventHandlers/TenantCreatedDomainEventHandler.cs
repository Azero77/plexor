using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Modules.Tenants.IntegrationEvents;
using MassTransit;
using MediatR;

namespace AlphaZero.Modules.Tenants.Application.EventHandlers;

public sealed class TenantCreatedDomainEventHandler(IPublishEndpoint moduleBus)
    : INotificationHandler<TenantCreatedDomainEvent>
{
    public Task Handle(TenantCreatedDomainEvent notification, CancellationToken cancellationToken) =>
        moduleBus.Publish(new TenantCreatedIntegrationEvent(
            notification.Id,
            notification.TenantId,
            notification.Name,
            notification.Subdomain,
            notification.OccuredOn), cancellationToken);
}
