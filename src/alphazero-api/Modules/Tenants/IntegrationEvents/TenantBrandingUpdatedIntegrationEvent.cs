namespace AlphaZero.Modules.Tenants.IntegrationEvents;

public sealed record TenantBrandingUpdatedIntegrationEvent(
    Guid EventId,
    Guid TenantId,
    string Subdomain,
    string PrimaryColor,
    string? SecondaryColor,
    string? LogoUrl,
    string? DarkModeLogoUrl,
    string? FaviconUrl,
    DateTime OccurredAt);
