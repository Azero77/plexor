using System.Net;
using System.Net.Http.Json;
using AlphaZero.Modules.Tenants.Application;
using AlphaZero.Modules.Tenants.Application.Queries;
using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Modules.Tenants.Infrastructure.Persistance;
using AlphaZero.Modules.Tenants.Presentation.Endpoints.CreateTenant;
using AlphaZero.Modules.Tenants.Presentation.Endpoints.LookupTenant;
using AlphaZero.Modules.Tenants.Tests.Integration.Abstractions;
using Autofac;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Tenants.Tests.Integration;

[Collection("TenantsApi")]
public sealed class TenantLookupCacheTests(TenantsApiFactory factory)
{
    private static string UniqueSubdomain(string prefix) =>
        $"{prefix}-{Guid.NewGuid():N}"[..20].ToLowerInvariant();

    [Fact]
    public async Task LookupTenant_SecondRequest_ServesCachedEntryWithoutHittingDatabase()
    {
        using var client = factory.CreateClient();
        var subdomain = UniqueSubdomain("chit");
        var tenantId = await CreateTenantAsync(client, "Original Academy Name", subdomain);

        var first = await LookupAsync(client, subdomain);
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        first.Headers.CacheControl.Should().NotBeNull();
        first.Headers.CacheControl!.Public.Should().BeTrue();
        var firstBody = await first.Content.ReadFromJsonAsync<LookupTenantResponse>();
        firstBody!.Name.Should().Be("Original Academy Name");
        firstBody.Status.Should().Be("Active");

        // Mutate directly via SQL bypassing the repository decorator and eviction queue.
        await UpdateTenantNameDirectlyInDbAsync(tenantId, "Out-Of-Band DB Name");

        // Cache hit must still return the original name without reading the updated DB row.
        var second = await LookupAsync(client, subdomain.ToUpperInvariant());
        second.StatusCode.Should().Be(HttpStatusCode.OK);
        var secondBody = await second.Content.ReadFromJsonAsync<LookupTenantResponse>();
        secondBody!.Name.Should().Be("Original Academy Name");
        secondBody.Subdomain.Should().Be(subdomain);
    }

    [Fact]
    public async Task LookupTenant_AfterUpdateSuspendActivateDeactivate_ReflectsFreshState()
    {
        using var client = factory.CreateClient();
        var subdomain = UniqueSubdomain("clife");
        var tenantId = await CreateTenantAsync(client, "Lifecycle v1", subdomain);

        // Prime cache
        var initial = await LookupAsync(client, subdomain);
        initial.StatusCode.Should().Be(HttpStatusCode.OK);
        (await initial.Content.ReadFromJsonAsync<LookupTenantResponse>())!.Name.Should().Be("Lifecycle v1");

        // Update evicts post-commit
        (await client.PutAsJsonAsync($"/tenants/{tenantId}", new
        {
            name = "Lifecycle v2",
            primaryColor = "#0EA5E9",
            secondaryColor = "#F59E0B"
        })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var afterUpdate = await LookupAsync(client, subdomain);
        afterUpdate.StatusCode.Should().Be(HttpStatusCode.OK);
        var afterUpdateBody = await afterUpdate.Content.ReadFromJsonAsync<LookupTenantResponse>();
        afterUpdateBody!.Name.Should().Be("Lifecycle v2");
        afterUpdateBody.Branding.PrimaryColor.Should().Be("#0EA5E9");

        // Suspend evicts post-commit; Suspended stays 200 with Cache-Control
        (await client.PatchAsync($"/tenants/{tenantId}/suspend", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var afterSuspend = await LookupAsync(client, subdomain);
        afterSuspend.StatusCode.Should().Be(HttpStatusCode.OK);
        afterSuspend.Headers.CacheControl.Should().NotBeNull();
        (await afterSuspend.Content.ReadFromJsonAsync<LookupTenantResponse>())!.Status.Should().Be("Suspended");

        // Activate evicts post-commit
        (await client.PatchAsync($"/tenants/{tenantId}/activate", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var afterActivate = await LookupAsync(client, subdomain);
        afterActivate.StatusCode.Should().Be(HttpStatusCode.OK);
        (await afterActivate.Content.ReadFromJsonAsync<LookupTenantResponse>())!.Status.Should().Be("Active");

        // Deactivate evicts post-commit; lookup returns 404 Tenant.NotFound
        (await client.PatchAsync($"/tenants/{tenantId}/deactivate", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var afterDeactivate = await LookupAsync(client, subdomain);
        afterDeactivate.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await afterDeactivate.Content.ReadAsStringAsync()).Should().Contain("Tenant.NotFound");
    }

    [Fact]
    public async Task LookupTenant_AfterDelete_EvictsAndReturns404()
    {
        using var client = factory.CreateClient();
        var subdomain = UniqueSubdomain("cdel");
        var tenantId = await CreateTenantAsync(client, "Delete Cache Academy", subdomain);

        (await LookupAsync(client, subdomain)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.DeleteAsync($"/tenants/{tenantId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var afterDelete = await LookupAsync(client, subdomain);
        afterDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await afterDelete.Content.ReadAsStringAsync()).Should().Contain("Tenant.NotFound");
    }

    [Fact]
    public async Task LookupTenant_AfterRolledBackUpdate_DoesNotEvictCachedEntry()
    {
        using var client = factory.CreateClient();
        var subdomain = UniqueSubdomain("crbk");
        var tenantId = await CreateTenantAsync(client, "Rollback Cache Academy", subdomain);

        // Prime cache
        var initial = await LookupAsync(client, subdomain);
        initial.StatusCode.Should().Be(HttpStatusCode.OK);
        (await initial.Content.ReadFromJsonAsync<LookupTenantResponse>())!.Branding.PrimaryColor.Should().Be("#1E3A8A");

        var recorder = factory.Services.GetRequiredService<CacheEvictionRecorder>();
        var expectedKey = $"tenant:subdomain:{subdomain}";
        var expectedTag = $"tenant-branding:{subdomain}";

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

        // Verify the cached entry is still served (not evicted).
        var afterRollback = await LookupAsync(client, subdomain);
        afterRollback.StatusCode.Should().Be(HttpStatusCode.OK);
        (await afterRollback.Content.ReadFromJsonAsync<LookupTenantResponse>())!.Branding.PrimaryColor.Should().Be("#1E3A8A");
    }

    [Fact]
    public async Task LookupTenant_NullMissIsNotCached_CreateAfter404Returns200()
    {
        using var client = factory.CreateClient();
        var subdomain = UniqueSubdomain("cmiss");

        var missing = await LookupAsync(client, subdomain);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await missing.Content.ReadAsStringAsync()).Should().Contain("Tenant.NotFound");

        await CreateTenantAsync(client, "Newly Created Academy", subdomain);

        var createdLookup = await LookupAsync(client, subdomain);
        createdLookup.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await createdLookup.Content.ReadFromJsonAsync<LookupTenantResponse>();
        body!.Name.Should().Be("Newly Created Academy");
        body.Status.Should().Be("Active");
    }

    private async Task UpdateTenantNameDirectlyInDbAsync(Guid tenantId, string newName)
    {
        var tenantsModule = factory.Services.GetRequiredService<ITenantsModule>();
        await using var scope = tenantsModule.CreateScope();
        var db = scope.Resolve<AppDbContext>();
        var updated = await db.Set<Tenant>()
            .Where(t => t.Id == tenantId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.Name, newName));
        updated.Should().Be(1);
    }

    private static async Task<HttpResponseMessage> LookupAsync(HttpClient client, string subdomain)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/tenants/lookup?subdomain={Uri.EscapeDataString(subdomain)}");
        request.Headers.Add("X-Test-Anonymous", "true");
        return await client.SendAsync(request);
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
