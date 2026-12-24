using AlphaZero.Shared.Infrastructure.Caching;

namespace AlphaZero.Modules.Tenants.Infrastructure.Caching;

public static class TenantCacheKeys
{
    public static CacheKey SubdomainKey(string subdomain) =>
        CacheKey.Create("tenant:subdomain", subdomain.Trim().ToLowerInvariant());

    public static CacheTag BrandingTag(string subdomain) =>
        CacheTag.Create("tenant-branding", subdomain.Trim().ToLowerInvariant());
}
