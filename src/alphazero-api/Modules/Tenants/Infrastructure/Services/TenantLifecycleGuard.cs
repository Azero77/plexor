using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Modules.Tenants.Infrastructure.Caching;
using AlphaZero.Modules.Tenants.Infrastructure.Persistance;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure.Caching;
using ErrorOr;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Tenants.Infrastructure.Services;

/// <summary>
/// Cached implementation of <see cref="ITenantLifecycleGuard"/>.
/// Caches <see cref="TenantStatus.Active"/> and <see cref="TenantStatus.Suspended"/>
/// statuses under <c>tenant:status:{tenantId}</c> with tag <c>tenant-status:{tenantId}</c>
/// for 5 minutes; evicted post-commit by <see cref="CachingTenantRepositoryDecorator"/>.
/// </summary>
public sealed class TenantLifecycleGuard(
    AppDbContext dbContext,
    ICachingService cache) : ITenantLifecycleGuard
{
    private static readonly CachePolicy StatusPolicy = new(TimeSpan.FromMinutes(5));

    public async Task<ErrorOr<Success>> EnsureActiveAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        if (tenantId == Guid.Empty)
            return TenantLifecycleErrors.NotFound;

        var status = await cache.GetOrCreateAsync<string?>(
            TenantCacheKeys.StatusKey(tenantId),
            StatusPolicy,
            [TenantCacheKeys.StatusTag(tenantId)],
            async ct =>
            {
                var value = await dbContext.Set<Tenant>()
                    .AsNoTracking()
                    .Where(t => t.Id == tenantId)
                    .Select(t => (TenantStatus?)t.Status)
                    .FirstOrDefaultAsync(ct);

                return value?.ToString();
            },
            ShouldCache,
            cancellationToken);

        if (string.Equals(status, nameof(TenantStatus.Active), StringComparison.Ordinal))
            return Result.Success;

        if (string.Equals(status, nameof(TenantStatus.Suspended), StringComparison.Ordinal))
            return TenantLifecycleErrors.Suspended;

        return TenantLifecycleErrors.NotFound;
    }

    private static bool ShouldCache(string? status) =>
        string.Equals(status, nameof(TenantStatus.Active), StringComparison.Ordinal) ||
        string.Equals(status, nameof(TenantStatus.Suspended), StringComparison.Ordinal);
}
