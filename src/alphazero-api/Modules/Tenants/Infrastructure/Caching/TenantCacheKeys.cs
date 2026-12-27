using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Shared.Infrastructure.Caching;

namespace AlphaZero.Modules.Tenants.Infrastructure.Caching;

public static class TenantCacheKeys
{
    public static CacheKey SubdomainKey(string subdomain) =>
        CacheKey.Create("tenant:subdomain", Tenant.NormalizeSubdomain(subdomain));

    public static CacheTag BrandingTag(string subdomain) =>
        CacheTag.Create("tenant-branding", Tenant.NormalizeSubdomain(subdomain));

    public static CacheKey StatusKey(Guid tenantId) =>
        CacheKey.Create("tenant:status", tenantId.ToString("D"));

    public static CacheTag StatusTag(Guid tenantId) =>
        CacheTag.Create("tenant-status", tenantId.ToString("D"));
}
