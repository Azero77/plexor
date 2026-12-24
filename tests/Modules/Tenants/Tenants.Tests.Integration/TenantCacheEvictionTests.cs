using System.Net;
using System.Net.Http.Json;
using AlphaZero.Modules.Tenants.Application;
using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Modules.Tenants.Infrastructure.Persistance;
using AlphaZero.Modules.Tenants.Presentation.Endpoints.CreateTenant;
using AlphaZero.Modules.Tenants.Tests.Integration.Abstractions;
using Autofac;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Tenants.Tests.Integration;

[Collection("TenantsApi")]
public sealed class TenantCacheEvictionTests(TenantsApiFactory factory)
{
    [Fact]
    public async Task UpdateTenant_FlushesSubdomainKeyAndBrandingTag_AfterCommit()
    {
        using var client = factory.CreateClient();
        var recorder = factory.Services.GetRequiredService<CacheEvictionRecorder>();
        var subdomain = $"evict-upd-{Guid.NewGuid():N}"[..20];
        var expectedKey = $"tenant:subdomain:{subdomain}";
        var expectedTag = $"tenant-branding:{subdomain}";

        var tenantId = await CreateTenantAsync(client, "Evict Update Academy", subdomain);

        recorder.RemovedKeys.Should().NotContain(expectedKey);
        recorder.RemovedTags.Should().NotContain(expectedTag);

        var updateResponse = await client.PutAsJsonAsync($"/tenants/{tenantId}", new
        {
            name = "Evict Update Academy v2",
            primaryColor = "#0EA5E9",
            secondaryColor = "#F59E0B"
        });
        updateResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        recorder.RemovedKeys.Should().ContainSingle(k => k == expectedKey);
        recorder.RemovedTags.Should().ContainSingle(t => t == expectedTag);
    }

    [Fact]
    public async Task DeleteTenant_SoftDeletesAndFlushesSubdomainKeyAndBrandingTag_AfterCommit()
    {
        using var client = factory.CreateClient();
        var recorder = factory.Services.GetRequiredService<CacheEvictionRecorder>();
        var subdomain = $"evict-del-{Guid.NewGuid():N}"[..20];
        var expectedKey = $"tenant:subdomain:{subdomain}";
        var expectedTag = $"tenant-branding:{subdomain}";

        var tenantId = await CreateTenantAsync(client, "Evict Delete Academy", subdomain);

        var deleteResponse = await client.DeleteAsync($"/tenants/{tenantId}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        recorder.RemovedKeys.Should().ContainSingle(k => k == expectedKey);
        recorder.RemovedTags.Should().ContainSingle(t => t == expectedTag);
    }

    [Fact]
    public async Task LifecycleEndpoints_SuspendActivateDeactivate_FlushSubdomainKeyAndBrandingTag_AfterCommit()
    {
        using var client = factory.CreateClient();
        var recorder = factory.Services.GetRequiredService<CacheEvictionRecorder>();
        var subdomain = $"evict-lcy-{Guid.NewGuid():N}"[..20];
        var expectedKey = $"tenant:subdomain:{subdomain}";
        var expectedTag = $"tenant-branding:{subdomain}";

        var tenantId = await CreateTenantAsync(client, "Evict Lifecycle Academy", subdomain);

        (await client.PatchAsync($"/tenants/{tenantId}/suspend", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        recorder.RemovedKeys.Count(k => k == expectedKey).Should().Be(1);
        recorder.RemovedTags.Count(t => t == expectedTag).Should().Be(1);

        (await client.PatchAsync($"/tenants/{tenantId}/activate", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        recorder.RemovedKeys.Count(k => k == expectedKey).Should().Be(2);
        recorder.RemovedTags.Count(t => t == expectedTag).Should().Be(2);

        (await client.PatchAsync($"/tenants/{tenantId}/deactivate", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        recorder.RemovedKeys.Count(k => k == expectedKey).Should().Be(3);
        recorder.RemovedTags.Count(t => t == expectedTag).Should().Be(3);
    }

    [Fact]
    public async Task ExplicitTransaction_DoesNotFlushBeforeCommit_AndFlushesAfterCommit()
    {
        using var client = factory.CreateClient();
        var recorder = factory.Services.GetRequiredService<CacheEvictionRecorder>();
        var subdomain = $"evict-txc-{Guid.NewGuid():N}"[..20];
        var expectedKey = $"tenant:subdomain:{subdomain}";
        var expectedTag = $"tenant-branding:{subdomain}";

        var tenantId = await CreateTenantAsync(client, "Evict Commit Academy", subdomain);

        var tenantsModule = factory.Services.GetRequiredService<ITenantsModule>();
        await using (var scope = tenantsModule.CreateScope())
        {
            var db = scope.Resolve<AppDbContext>();
            var repo = scope.Resolve<ITenantRepository>();

            await using var tx = await db.Database.BeginTransactionAsync();
            var tenant = await repo.GetById(tenantId);
            tenant.Should().NotBeNull();
            tenant!.UpdateBranding(TenantBranding.Create("#10B981", "#6366F1").Value);
            repo.Update(tenant);
            await db.SaveChangesAsync();

            // Strictly post-commit: SaveChangesAsync inside an open transaction must NOT flush.
            recorder.RemovedKeys.Should().NotContain(expectedKey);
            recorder.RemovedTags.Should().NotContain(expectedTag);

            await tx.CommitAsync();
        }

        recorder.RemovedKeys.Should().ContainSingle(k => k == expectedKey);
        recorder.RemovedTags.Should().ContainSingle(t => t == expectedTag);
    }

    [Fact]
    public async Task RolledBackTransaction_FlushesZeroKeysOrTags()
    {
        using var client = factory.CreateClient();
        var recorder = factory.Services.GetRequiredService<CacheEvictionRecorder>();
        var subdomain = $"evict-txr-{Guid.NewGuid():N}"[..20];
        var expectedKey = $"tenant:subdomain:{subdomain}";
        var expectedTag = $"tenant-branding:{subdomain}";

        var tenantId = await CreateTenantAsync(client, "Evict Rollback Academy", subdomain);

        var tenantsModule = factory.Services.GetRequiredService<ITenantsModule>();
        await using (var scope = tenantsModule.CreateScope())
        {
            var db = scope.Resolve<AppDbContext>();
            var repo = scope.Resolve<ITenantRepository>();

            await using var tx = await db.Database.BeginTransactionAsync();
            var tenant = await repo.GetById(tenantId);
            tenant.Should().NotBeNull();
            tenant!.UpdateBranding(TenantBranding.Create("#EF4444", "#111827").Value);
            repo.Update(tenant);
            await db.SaveChangesAsync();

            await tx.RollbackAsync();
        }

        recorder.RemovedKeys.Should().NotContain(expectedKey);
        recorder.RemovedTags.Should().NotContain(expectedTag);
    }

    private static async Task<Guid> CreateTenantAsync(HttpClient client, string name, string subdomain)
    {
        var createResponse = await client.PostAsJsonAsync("/tenants", new
        {
            name,
            subdomain,
            primaryColor = "#1E3A8A",
            secondaryColor = "#F59E0B"
        });
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResponse.Content.ReadFromJsonAsync<CreateTenantResponse>();
        return created!.Id;
    }
}
