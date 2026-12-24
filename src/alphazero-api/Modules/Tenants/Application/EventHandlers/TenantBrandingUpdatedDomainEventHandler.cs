using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Modules.Tenants.IntegrationEvents;
using MassTransit;
using MediatR;

namespace AlphaZero.Modules.Tenants.Application.EventHandlers;

public sealed class TenantBrandingUpdatedDomainEventHandler(IPublishEndpoint moduleBus)
    : INotificationHandler<TenantBrandingUpdatedDomainEvent>
{
    public Task Handle(TenantBrandingUpdatedDomainEvent notification, CancellationToken cancellationToken) =>
        moduleBus.Publish(new TenantBrandingUpdatedIntegrationEvent(
            notification.Id,
            notification.TenantId,
            notification.Subdomain,
            notification.Branding.PrimaryColor,
            notification.Branding.SecondaryColor,
            notification.Branding.LogoUrl,
            notification.Branding.DarkModeLogoUrl,
            notification.Branding.FaviconUrl,
            notification.OccuredOn), cancellationToken);
}
