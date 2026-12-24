using AlphaZero.Shared.Infrastructure.Caching;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Tenants.UnitTests.Infrastructure;

public sealed class HybridCachingServiceTests
{
    private static ServiceProvider CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddHybridCache();
        services.AddScoped<ICachingService, HybridCachingService>();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task GetOrCreateAsync_WithShouldCache_CachesWhenPredicateReturnsTrue()
    {
        await using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var cache = scope.ServiceProvider.GetRequiredService<ICachingService>();
        var key = CacheKey.Create("test", Guid.NewGuid().ToString("N"));
        var policy = new CachePolicy(TimeSpan.FromMinutes(5));
        var calls = 0;

        var first = await cache.GetOrCreateAsync(
            key,
            policy,
            [],
            _ => { calls++; return Task.FromResult<string?>("hit"); },
            shouldCache: static v => v is not null);

        var second = await cache.GetOrCreateAsync(
            key,
            policy,
            [],
            _ => { calls++; return Task.FromResult<string?>("miss"); },
            shouldCache: static v => v is not null);

        first.Should().Be("hit");
        second.Should().Be("hit");
        calls.Should().Be(1);
    }

    [Fact]
    public async Task GetOrCreateAsync_WithShouldCache_DoesNotCacheWhenPredicateReturnsFalse()
    {
        await using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var cache = scope.ServiceProvider.GetRequiredService<ICachingService>();
        var key = CacheKey.Create("test", Guid.NewGuid().ToString("N"));
        var policy = new CachePolicy(TimeSpan.FromMinutes(5));
        var calls = 0;

        var first = await cache.GetOrCreateAsync(
            key,
            policy,
            [],
            _ => { calls++; return Task.FromResult<string?>(null); },
            shouldCache: static v => v is not null);

        var second = await cache.GetOrCreateAsync(
            key,
            policy,
            [],
            _ => { calls++; return Task.FromResult<string?>("created"); },
            shouldCache: static v => v is not null);

        first.Should().BeNull();
        second.Should().Be("created");
        calls.Should().Be(2);
    }

    [Fact]
    public async Task GetOrCreateAsync_WithShouldCache_CoalescesConcurrentMissesEvenWhenSkipped()
    {
        await using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var cache = scope.ServiceProvider.GetRequiredService<ICachingService>();
        var key = CacheKey.Create("test", Guid.NewGuid().ToString("N"));
        var policy = new CachePolicy(TimeSpan.FromMinutes(5));
        var calls = 0;
        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var task1 = cache.GetOrCreateAsync(
            key,
            policy,
            [],
            _ =>
            {
                Interlocked.Increment(ref calls);
                return gate.Task;
            },
            shouldCache: static v => v is not null);

        var task2 = cache.GetOrCreateAsync(
            key,
            policy,
            [],
            _ =>
            {
                Interlocked.Increment(ref calls);
                return gate.Task;
            },
            shouldCache: static v => v is not null);

        gate.SetResult(null);
        var results = await Task.WhenAll(task1, task2);

        results.Should().AllBeEquivalentTo((string?)null);
        calls.Should().Be(1);
    }

    [Fact]
    public async Task GetOrCreateAsync_WithShouldCache_ConcurrentNullMissesCoalesceAndDoNotCacheNull()
    {
        await using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var cache = scope.ServiceProvider.GetRequiredService<ICachingService>();
        var key = CacheKey.Create("test", Guid.NewGuid().ToString("N"));
        var policy = new CachePolicy(TimeSpan.FromMinutes(5));
        var calls = 0;
        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var task1 = cache.GetOrCreateAsync(
            key,
            policy,
            [],
            _ =>
            {
                Interlocked.Increment(ref calls);
                return gate.Task;
            },
            shouldCache: static v => v is not null);

        var task2 = cache.GetOrCreateAsync(
            key,
            policy,
            [],
            _ =>
            {
                Interlocked.Increment(ref calls);
                return gate.Task;
            },
            shouldCache: static v => v is not null);

        gate.SetResult(null);
        var concurrentResults = await Task.WhenAll(task1, task2);

        concurrentResults.Should().AllBeEquivalentTo((string?)null);
        calls.Should().Be(1);

        var subsequent = await cache.GetOrCreateAsync(
            key,
            policy,
            [],
            _ =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult<string?>("resolved");
            },
            shouldCache: static v => v is not null);

        subsequent.Should().Be("resolved");
        calls.Should().Be(2);
    }
}
