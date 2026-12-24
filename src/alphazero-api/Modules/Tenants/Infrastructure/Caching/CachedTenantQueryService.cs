using AlphaZero.Modules.Tenants.Application.Queries;
using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Shared.Infrastructure.Caching;
using AlphaZero.Shared.Queries;

namespace AlphaZero.Modules.Tenants.Infrastructure.Caching;

/// <summary>
/// Read-through cache decorator for <see cref="ITenantQueryService"/>. Caches positive
/// non-<see cref="TenantStatus.Deactivated"/> subdomain lookups under
/// <c>tenant:subdomain:{normalizedSubdomain}</c> with tag <c>tenant-branding:{normalizedSubdomain}</c>
/// for 1 hour. Null misses and deactivated entries are never cached.
/// </summary>
public sealed class CachedTenantQueryService : ITenantQueryService
{
    private static readonly CachePolicy SubdomainPolicy = new(TimeSpan.FromHours(1));

    private readonly ITenantQueryService _inner;
    private readonly ICachingService _cache;

    public CachedTenantQueryService(ITenantQueryService inner, ICachingService cache)
    {
        _inner = inner;
        _cache = cache;
    }

    public Task<TenantDto?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        _inner.GetByIdAsync(id, cancellationToken);

    public async Task<TenantDto?> GetBySubdomainAsync(string subdomain, CancellationToken cancellationToken = default)
    {
        var normalized = Tenant.NormalizeSubdomain(subdomain);

        return await _cache.GetOrCreateAsync(
            TenantCacheKeys.SubdomainKey(normalized),
            SubdomainPolicy,
            [TenantCacheKeys.BrandingTag(normalized)],
            token => _inner.GetBySubdomainAsync(normalized, token),
            ShouldCache,
            cancellationToken);
    }

    public Task<PagedResult<TenantDto>> ListTenantsAsync(string? search, int page, int perPage, CancellationToken cancellationToken = default) =>
        _inner.ListTenantsAsync(search, page, perPage, cancellationToken);

    private static bool ShouldCache(TenantDto? dto) =>
        dto is not null && !string.Equals(dto.Status, nameof(TenantStatus.Deactivated), StringComparison.Ordinal);
}
