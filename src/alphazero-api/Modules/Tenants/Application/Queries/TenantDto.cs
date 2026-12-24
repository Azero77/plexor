namespace AlphaZero.Modules.Tenants.Application.Queries;

public record TenantDto(
    Guid Id,
    string Name,
    string Subdomain,
    string? LogoUrl,
    string? PrimaryColor,
    string? SecondaryColor,
    string? DarkModeLogoUrl,
    string? FaviconUrl,
    string Status,
    DateTime CreatedAt);
