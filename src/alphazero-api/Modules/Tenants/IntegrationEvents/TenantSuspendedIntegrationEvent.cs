namespace AlphaZero.Modules.Tenants.IntegrationEvents;

public sealed record TenantSuspendedIntegrationEvent(
    Guid EventId,
    Guid TenantId,
    string Subdomain,
    DateTime OccurredAt);
