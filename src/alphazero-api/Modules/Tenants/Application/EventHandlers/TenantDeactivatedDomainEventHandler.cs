using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Modules.Tenants.IntegrationEvents;
using MassTransit;
using MediatR;

namespace AlphaZero.Modules.Tenants.Application.EventHandlers;

public sealed class TenantDeactivatedDomainEventHandler(IPublishEndpoint moduleBus)
    : INotificationHandler<TenantDeactivatedDomainEvent>
{
    public Task Handle(TenantDeactivatedDomainEvent notification, CancellationToken cancellationToken) =>
        moduleBus.Publish(new TenantDeactivatedIntegrationEvent(
            notification.Id,
            notification.TenantId,
            notification.Subdomain,
            notification.OccuredOn), cancellationToken);
}
