namespace AlphaZero.Modules.Tenants.IntegrationEvents;

public sealed record TenantCreatedIntegrationEvent(
    Guid EventId,
    Guid TenantId,
    string Name,
    string Subdomain,
    DateTime OccurredAt);
