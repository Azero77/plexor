using System.Linq.Expressions;
using AlphaZero.Modules.Tenants.Application;
using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Shared.Infrastructure.Caching;

namespace AlphaZero.Modules.Tenants.Infrastructure.Caching;

/// <summary>
/// Write-side cache decorator for the Tenant aggregate. Queues eviction for
/// <c>tenant:subdomain:{normalizedSubdomain}</c> and tag <c>tenant-branding:{normalizedSubdomain}</c>
/// on updates and soft-deletes; EF Core interceptors flush strictly after DB commit and never on rollback.
/// </summary>
public sealed class CachingTenantRepositoryDecorator : ITenantRepository
{
    private readonly ITenantRepository _inner;
    private readonly IEvictionProvider _eviction;

    public CachingTenantRepositoryDecorator(ITenantRepository inner, IEvictionProvider eviction)
    {
        _inner = inner;
        _eviction = eviction;
    }

    public void Add(Tenant entity) => _inner.Add(entity);

    public void Update(Tenant entity)
    {
        QueueEviction(entity);
        _inner.Update(entity);
    }

    public void Remove(Tenant entity)
    {
        QueueEviction(entity);
        _inner.Remove(entity);
    }

    public Task<bool> IsSubdomainUniqueAsync(string subdomain, CancellationToken ct = default) =>
        _inner.IsSubdomainUniqueAsync(subdomain, ct);

    public Task<Tenant?> GetBySubdomainAsync(string subdomain, CancellationToken ct = default) =>
        _inner.GetBySubdomainAsync(subdomain, ct);

    public Task<Tenant?> GetFirst(Expression<Func<Tenant, bool>> filter, CancellationToken token = default) =>
        _inner.GetFirst(filter, token);

    public Task<IReadOnlyCollection<Tenant>> Get(Expression<Func<Tenant, bool>> filter, CancellationToken token = default) =>
        _inner.Get(filter, token);

    public Task<IReadOnlyCollection<Tenant>> GetAll(CancellationToken token = default) =>
        _inner.GetAll(token);

    public Task<bool> Any(Expression<Func<Tenant, bool>> filter, CancellationToken token = default) =>
        _inner.Any(filter, token);

    public Task<int> Count(Expression<Func<Tenant, bool>>? filter = null, CancellationToken token = default) =>
        _inner.Count(filter, token);

    public Task<Tenant?> GetById(Guid id, CancellationToken token = default) =>
        _inner.GetById(id, token);

    public void IgnoreQueryFilter() => _inner.IgnoreQueryFilter();

    private void QueueEviction(Tenant tenant)
    {
        if (tenant.Id != Guid.Empty)
        {
            _eviction.Evict(TenantCacheKeys.StatusKey(tenant.Id));
            _eviction.EvictTag(TenantCacheKeys.StatusTag(tenant.Id));
        }

        if (string.IsNullOrWhiteSpace(tenant.Subdomain))
            return;

        _eviction.Evict(TenantCacheKeys.SubdomainKey(tenant.Subdomain));
        _eviction.EvictTag(TenantCacheKeys.BrandingTag(tenant.Subdomain));
    }
}
