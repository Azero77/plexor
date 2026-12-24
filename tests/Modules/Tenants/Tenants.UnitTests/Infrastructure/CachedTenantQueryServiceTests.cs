using AlphaZero.Modules.Tenants.Application.Queries;
using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Modules.Tenants.Infrastructure.Caching;
using AlphaZero.Shared.Infrastructure.Caching;
using AlphaZero.Shared.Queries;
using NSubstitute;

namespace AlphaZero.Modules.Tenants.UnitTests.Infrastructure;

public sealed class CachedTenantQueryServiceTests
{
    private static TenantDto CreateDto(string subdomain, TenantStatus status) => new(
        Guid.NewGuid(),
        "Test Academy",
        subdomain,
        null,
        "#1E3A8A",
        null,
        null,
        null,
        status.ToString(),
        DateTime.UtcNow);

    [Fact]
    public async Task GetBySubdomainAsync_NormalizesKeyTagAndUsesOneHourPolicy()
    {
        var inner = Substitute.For<ITenantQueryService>();
        var cache = new CapturingCachingService();
        var sut = new CachedTenantQueryService(inner, cache);
        var expected = CreateDto("my-academy", TenantStatus.Active);

        inner.GetBySubdomainAsync("my-academy", Arg.Any<CancellationToken>())
            .Returns(expected);

        var result = await sut.GetBySubdomainAsync("  My-Academy  ");

        result.Should().Be(expected);
        cache.LastKey.Should().Be(TenantCacheKeys.SubdomainKey("my-academy"));
        cache.LastPolicy!.TimeToLive.Should().Be(TimeSpan.FromHours(1));
        cache.LastTags.Should().Equal(TenantCacheKeys.BrandingTag("my-academy"));
        cache.LastShouldCache!(expected).Should().BeTrue();
        cache.LastShouldCache(CreateDto("my-academy", TenantStatus.Suspended)).Should().BeTrue();
    }

    [Fact]
    public async Task GetBySubdomainAsync_DoesNotCacheNullOrDeactivatedResults()
    {
        var inner = Substitute.For<ITenantQueryService>();
        var cache = new CapturingCachingService();
        var sut = new CachedTenantQueryService(inner, cache);

        inner.GetBySubdomainAsync("gone", Arg.Any<CancellationToken>())
            .Returns((TenantDto?)null);

        (await sut.GetBySubdomainAsync("gone")).Should().BeNull();
        cache.LastShouldCache!(null).Should().BeFalse();

        var deactivated = CreateDto("old", TenantStatus.Deactivated);
        inner.GetBySubdomainAsync("old", Arg.Any<CancellationToken>())
            .Returns(deactivated);

        (await sut.GetBySubdomainAsync("old")).Should().Be(deactivated);
        cache.LastShouldCache(deactivated).Should().BeFalse();
    }

    [Fact]
    public async Task GetByIdAsync_And_ListTenantsAsync_DelegateDirectlyWithoutCaching()
    {
        var inner = Substitute.For<ITenantQueryService>();
        var cache = new CapturingCachingService();
        var sut = new CachedTenantQueryService(inner, cache);
        var id = Guid.NewGuid();
        var expectedDto = CreateDto("direct", TenantStatus.Active);
        var expectedPage = new PagedResult<TenantDto>([expectedDto], 1, 1, 20);

        inner.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(expectedDto);
        inner.ListTenantsAsync("dir", 1, 20, Arg.Any<CancellationToken>()).Returns(expectedPage);

        (await sut.GetByIdAsync(id)).Should().Be(expectedDto);
        (await sut.ListTenantsAsync("dir", 1, 20)).Should().Be(expectedPage);
        cache.Calls.Should().Be(0);
    }

    private sealed class CapturingCachingService : ICachingService
    {
        public int Calls { get; private set; }
        public CacheKey LastKey { get; private set; }
        public CachePolicy? LastPolicy { get; private set; }
        public IReadOnlyCollection<CacheTag> LastTags { get; private set; } = [];
        public Func<TenantDto?, bool>? LastShouldCache { get; private set; }

        public Task<T> GetOrCreateAsync<T>(
            CacheKey key,
            CachePolicy policy,
            IReadOnlyCollection<CacheTag> tags,
            Func<CancellationToken, Task<T>> factory,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            LastKey = key;
            LastPolicy = policy;
            LastTags = tags;
            return factory(cancellationToken);
        }

        public Task<T> GetOrCreateAsync<T>(
            CacheKey key,
            CachePolicy policy,
            IReadOnlyCollection<CacheTag> tags,
            Func<CancellationToken, Task<T>> factory,
            Func<T, bool> shouldCache,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            LastKey = key;
            LastPolicy = policy;
            LastTags = tags;
            if (shouldCache is Func<TenantDto?, bool> typed)
                LastShouldCache = typed;
            return factory(cancellationToken);
        }

        public Task RemoveAsync(CacheKey key, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetAsync<T>(CacheKey key, T value, CachePolicy policy, IReadOnlyCollection<CacheTag> tags, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveByTagAsync(CacheTag tag, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Evict(CacheKey key) { }
        public void Evict(IEnumerable<CacheKey> keys) { }
        public void Evict(CacheTag tag) { }
        public void Evict(IEnumerable<CacheTag> tags) { }
    }
}
