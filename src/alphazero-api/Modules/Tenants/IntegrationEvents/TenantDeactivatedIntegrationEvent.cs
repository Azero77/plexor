namespace AlphaZero.Modules.Tenants.IntegrationEvents;

public sealed record TenantDeactivatedIntegrationEvent(
    Guid EventId,
    Guid TenantId,
    string Subdomain,
    DateTime OccurredAt);
