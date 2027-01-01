using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Modules.Identity.Infrastructure.Persistance;
using AlphaZero.Modules.Identity.Infrastructure.Serialization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Caching;

namespace AlphaZero.Modules.Identity.Infrastructure.Repositories;

public class CachingTenantUserPrincipalAssignmentRepository : TenantUserPrincipalAssignmentRepository
{
    private static readonly CachePolicy Policy = new(TimeSpan.FromMinutes(30));

    private readonly ICachingService _cache;
    private readonly ITenantUserPrincipalAssignmentRepository _inner;
    private readonly IClock _clock;

    public CachingTenantUserPrincipalAssignmentRepository(
        AppDbContext context, 
        IPrincipalRepository principalRepository, 
        ITenantUserPrincipalAssignmentRepository inner,
        ICachingService cache,
        IClock? clock = null) 
        : base(context, principalRepository)
    {
        _inner = inner;
        _cache = cache;
        _clock = clock ?? new Clock();
    }

    public override async Task<TenantUserPrincipalAssignment?> GetActiveAssignment(Guid tenantUserId, string? resourceArn = null, CancellationToken ct = default)
    {
        // HybridCache serialises even L1 entries, so the cached value is a JSON-safe projection
        // which is rehydrated into the domain aggregates on every read.
        var cached = await _cache.GetOrCreateAsync(
            IdentityCacheKeys.UserAssignments(tenantUserId.ToString()),
            Policy,
            [],
            async token => CachedAssignmentMapper.ToCache(await _inner.GetAllAssignmentsEagerAsync(tenantUserId, token)),
            ct);

        var assignments = CachedAssignmentMapper.ToDomain(cached);

        if (assignments.Count == 0) return null;

        var selected = resourceArn is null
            ? assignments.FirstOrDefault()
            : TenantUserPrincipalAssignmentRepository.SelectActiveAssignment(assignments, resourceArn);

        if (selected is null) return null;

        // Always re-check ExpiresAt against IClock after cache rehydration (never trust cache TTL).
        var nowUtc = new DateTimeOffset(DateTime.SpecifyKind(_clock.Now, DateTimeKind.Utc));
        if (selected.ExpiresAt is { } expiresAt && nowUtc >= expiresAt)
            return null;

        return selected;
    }

    public override Task<TenantUserPrincipalAssignment?> GetAssignmentAsync(
        Guid tenantUserId,
        string resourceArn,
        Guid principalId,
        CancellationToken ct = default)
        => _inner.GetAssignmentAsync(tenantUserId, resourceArn, principalId, ct);

    public override void Add(TenantUserPrincipalAssignment entity)
    {
        _inner.Add(entity);
        _cache.Evict(IdentityCacheKeys.UserAssignments(entity.TenantUserId.ToString())); //evict key
    }

    public override void Remove(TenantUserPrincipalAssignment entity)
    {
        _inner.Remove(entity);
        _cache.Evict(IdentityCacheKeys.UserAssignments(entity.TenantUserId.ToString())); //evict key
    }
}
