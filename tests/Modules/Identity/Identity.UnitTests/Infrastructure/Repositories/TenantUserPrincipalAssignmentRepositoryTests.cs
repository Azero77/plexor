using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Infrastructure.Persistance;
using AlphaZero.Modules.Identity.Infrastructure.Repositories;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Caching;
using AlphaZero.Shared.Infrastructure.Tenats;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace AlphaZero.Modules.Identity.UnitTests.Infrastructure.Repositories;

public class TenantUserPrincipalAssignmentRepositoryTests : IDisposable
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly AppDbContext _dbContext;
    private readonly PrincipalRepository _principalRepository;
    private readonly TenantUserPrincipalAssignmentRepository _assignmentRepository;

    public TenantUserPrincipalAssignmentRepositoryTests()
    {
        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.GetTenant().Returns(_tenantId);

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"identity-repo-{Guid.NewGuid()}")
            .Options;

        _dbContext = new TestIdentityDbContext(options, tenantProvider);
        _principalRepository = new PrincipalRepository(_dbContext);
        _assignmentRepository = new TenantUserPrincipalAssignmentRepository(_dbContext, _principalRepository);
    }

    public void Dispose() => _dbContext.Dispose();

    [Fact]
    public async Task GetAssignmentAsync_Should_MatchExactPrincipal_AndLeaveSiblingAssignmentIntact()
    {
        var user = TenantUser.Create(_tenantId, "sub-1", "Student").Value;
        var p1 = Principal.Create(Guid.NewGuid(), "p1", "hash", "P1", PrincipalType.Role, null, _tenantId).Value;
        var p2 = Principal.Create(Guid.NewGuid(), "p2", "hash", "P2", PrincipalType.Role, null, _tenantId).Value;

        _dbContext.TenantUsers.Add(user);
        _principalRepository.Add(p1);
        _principalRepository.Add(p2);

        var courseArn = $"az:course:{_tenantId}:courses/course/{Guid.NewGuid()}";
        var a1 = TenantUserPrincipalAssignment.Create(_tenantId, user, p1, courseArn, DateTime.UtcNow.AddMinutes(-5)).Value;
        var a2 = TenantUserPrincipalAssignment.Create(_tenantId, user, p2, courseArn, DateTime.UtcNow).Value;
        _assignmentRepository.Add(a1);
        _assignmentRepository.Add(a2);
        await _dbContext.SaveChangesAsync();

        var found = await _assignmentRepository.GetAssignmentAsync(user.Id, courseArn, p1.Id);
        found.Should().NotBeNull();
        found!.Id.Should().Be(a1.Id);

        _assignmentRepository.Remove(found);
        await _dbContext.SaveChangesAsync();

        var remaining = await _dbContext.TenantPrincipalAssignments.ToListAsync();
        remaining.Should().ContainSingle(a => a.Id == a2.Id && a.PrincipalId == p2.Id);
    }

    [Fact]
    public async Task GetActiveAssignment_Should_StillReturnAssignment_WhenPrincipalIsSoftDeleted()
    {
        var user = TenantUser.Create(_tenantId, "sub-2", "Student").Value;
        var retired = Principal.Create(Guid.NewGuid(), "retired", "hash", "Retired", PrincipalType.Role, null, _tenantId, isDeleted: true).Value;
        _dbContext.TenantUsers.Add(user);
        _principalRepository.Add(retired);

        var courseArn = $"az:course:{_tenantId}:courses/course/{Guid.NewGuid()}";
        var assignment = TenantUserPrincipalAssignment.Create(_tenantId, user, retired, courseArn, DateTime.UtcNow).Value;
        _assignmentRepository.Add(assignment);
        await _dbContext.SaveChangesAsync();

        var active = await _assignmentRepository.GetActiveAssignment(user.Id, courseArn);
        active.Should().NotBeNull();
        active!.Principal.Should().NotBeNull();
        active.Principal.IsDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task CachingRepository_Should_DenyExpiredAssignment_WhenClockAdvancesInsideCacheTtl()
    {
        var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        var clock = Substitute.For<IClock>();
        clock.Now.Returns(_ => now);

        var user = TenantUser.Create(_tenantId, "sub-cache", "CachedStudent").Value;
        var role = Principal.Create(Guid.NewGuid(), "cached-role", "hash", "CachedRole", PrincipalType.Role, null, _tenantId).Value;
        _dbContext.TenantUsers.Add(user);
        _principalRepository.Add(role);

        var courseArn = $"az:course:{_tenantId}:courses/course/{Guid.NewGuid()}";
        var expiresAt = new DateTimeOffset(now.AddMinutes(5), TimeSpan.Zero);
        var assignment = TenantUserPrincipalAssignment.Create(_tenantId, user, role, courseArn, now, expiresAt).Value;
        _assignmentRepository.Add(assignment);
        await _dbContext.SaveChangesAsync();

        var cache = new InMemoryCachingService();
        var cachingRepo = new CachingTenantUserPrincipalAssignmentRepository(
            _dbContext, _principalRepository, _assignmentRepository, cache, clock);

        // Warm cache while active
        var beforeExpiry = await cachingRepo.GetActiveAssignment(user.Id, courseArn);
        beforeExpiry.Should().NotBeNull();
        beforeExpiry!.ExpiresAt.Should().Be(expiresAt);

        // Advance clock past expiry but still inside 30-min cache TTL
        now = now.AddMinutes(6);

        var afterExpiry = await cachingRepo.GetActiveAssignment(user.Id, courseArn);
        afterExpiry.Should().BeNull();
    }

    private sealed class InMemoryCachingService : ICachingService
    {
        private readonly Dictionary<string, object?> _store = new();

        public async Task<T> GetOrCreateAsync<T>(
            CacheKey key,
            CachePolicy policy,
            IReadOnlyCollection<CacheTag> tags,
            Func<CancellationToken, Task<T>> factory,
            CancellationToken cancellationToken = default)
        {
            if (_store.TryGetValue(key.Value, out var existing))
                return (T)existing!;

            var value = await factory(cancellationToken);
            _store[key.Value] = value;
            return value;
        }

        public Task SetAsync<T>(CacheKey key, T value, CachePolicy policy, IReadOnlyCollection<CacheTag> tags, CancellationToken cancellationToken = default)
        {
            _store[key.Value] = value;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(CacheKey key, CancellationToken cancellationToken = default)
        {
            _store.Remove(key.Value);
            return Task.CompletedTask;
        }

        public Task RemoveByTagAsync(CacheTag tag, CancellationToken cancellationToken = default)
        {
            _store.Clear();
            return Task.CompletedTask;
        }

        public void Evict(CacheKey key) => _store.Remove(key.Value);
        public void Evict(IEnumerable<CacheKey> keys) { foreach (var k in keys) _store.Remove(k.Value); }
        public void Evict(CacheTag tag) => _store.Clear();
        public void Evict(IEnumerable<CacheTag> tags) => _store.Clear();
    }

    private sealed class TestIdentityDbContext(DbContextOptions<AppDbContext> options, ITenantProvider tenantProvider)
        : AppDbContext(options, tenantProvider)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<AlphaZero.Modules.Identity.Infrastructure.Models.ConditionDefinition>()
                .Ignore(c => c.InnerCondition);
            modelBuilder.Entity<ManagedPolicy>().Ignore(m => m.Statements);
        }
    }
}
