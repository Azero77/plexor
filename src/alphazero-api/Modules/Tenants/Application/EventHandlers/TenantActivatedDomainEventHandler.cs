using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Modules.Tenants.IntegrationEvents;
using MassTransit;
using MediatR;

namespace AlphaZero.Modules.Tenants.Application.EventHandlers;

public sealed class TenantActivatedDomainEventHandler(IPublishEndpoint moduleBus)
    : INotificationHandler<TenantActivatedDomainEvent>
{
    public Task Handle(TenantActivatedDomainEvent notification, CancellationToken cancellationToken) =>
        moduleBus.Publish(new TenantActivatedIntegrationEvent(
            notification.Id,
            notification.TenantId,
            notification.Subdomain,
            notification.OccuredOn), cancellationToken);
}
