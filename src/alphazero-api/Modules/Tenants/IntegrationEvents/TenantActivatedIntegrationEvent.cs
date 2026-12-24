namespace AlphaZero.Modules.Tenants.IntegrationEvents;

public sealed record TenantActivatedIntegrationEvent(
    Guid EventId,
    Guid TenantId,
    string Subdomain,
    DateTime OccurredAt);
