namespace AlphaZero.Modules.Tenants.IntegrationEvents;

/// <summary>
/// Cross-module read-only query to fetch cached Academy branding fields (D0.7 / D4.1)
/// without referencing Tenants internals.
/// </summary>
public record GetTenantBrandingRequest(Guid TenantId);

/// <summary>
/// Academy branding response returned to calling modules (e.g., thin Notifications).
/// </summary>
public record TenantBrandingResponse(
    Guid TenantId,
    bool Found,
    string Name,
    string? LogoUrl,
    string PrimaryColor);
