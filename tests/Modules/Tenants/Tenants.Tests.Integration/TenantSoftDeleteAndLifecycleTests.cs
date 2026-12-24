using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Modules.Tenants.Infrastructure.Persistance;
using AlphaZero.Modules.Tenants.Presentation.Endpoints.CreateTenant;
using AlphaZero.Modules.Tenants.Tests.Integration.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Tenants.Tests.Integration;

[Collection("TenantsApi")]
public sealed class TenantSoftDeleteAndLifecycleTests(TenantsApiFactory factory)
{
    private const string ExpectedCacheControl =
        "public, max-age=300, s-maxage=86400, stale-while-revalidate=86400";

    [Fact]
    public async Task DeleteTenant_SoftDeletesAndDeactivates_AndPermanentlyReservesSubdomain()
    {
        using var client = factory.CreateClient();
        var subdomain = $"softdel-{Guid.NewGuid():N}"[..20];

        var createResponse = await client.PostAsJsonAsync("/tenants", new
        {
            name = "Soft Delete Academy",
            subdomain,
            primaryColor = "#1E3A8A",
            secondaryColor = "#F59E0B"
        });
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResponse.Content.ReadFromJsonAsync<CreateTenantResponse>();
        var tenantId = created!.Id;

        var deleteResponse = await client.DeleteAsync($"/tenants/{tenantId}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Deleted tenant is excluded from GET /tenants/{id} and public lookup.
        var getResponse = await client.GetAsync($"/tenants/{tenantId}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var lookupRequest = new HttpRequestMessage(HttpMethod.Get, $"/tenants/lookup?subdomain={subdomain}");
        lookupRequest.Headers.Add("X-Test-Anonymous", "true");
        var lookupResponse = await client.SendAsync(lookupRequest);
        lookupResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Row remains persisted with soft-delete metadata, Deactivated status, and intact branding.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var persisted = await db.Tenants
                .IgnoreQueryFilters()
                .AsNoTracking()
                .SingleOrDefaultAsync(t => t.Id == tenantId);

            persisted.Should().NotBeNull();
            persisted!.IsDeleted.Should().BeTrue();
            persisted.OnDeleted.Should().NotBeNull();
            persisted.Status.Should().Be(TenantStatus.Deactivated);
            persisted.Branding.PrimaryColor.Should().Be("#1E3A8A");
            persisted.Branding.SecondaryColor.Should().Be("#F59E0B");
        }

        // Subdomain stays permanently reserved.
        var reuseResponse = await client.PostAsJsonAsync("/tenants", new
        {
            name = "Reused Subdomain Academy",
            subdomain,
            primaryColor = "#2563EB"
        });
        reuseResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var reuseBody = await reuseResponse.Content.ReadAsStringAsync();
        reuseBody.Should().Contain("Tenant.SubdomainNotUnique");
    }

    [Fact]
    public async Task Migrations_PreserveOutboxTablesAndKeepSubdomainIndexUnfiltered()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var tables = await db.Database
            .SqlQueryRaw<string>(
                """
                SELECT table_name AS "Value"
                FROM information_schema.tables
                WHERE table_schema = 'Tenants'
                """)
            .ToListAsync();

        tables.Should().Contain(["Tenants", "InboxState", "OutboxMessage", "OutboxState"]);

        var indexDef = await db.Database
            .SqlQueryRaw<string>(
                """
                SELECT indexdef AS "Value"
                FROM pg_indexes
                WHERE schemaname = 'Tenants' AND indexname = 'IX_Tenants_Subdomain'
                """)
            .SingleAsync();

        indexDef.Should().Contain("UNIQUE INDEX");
        indexDef.Should().NotContain("WHERE");
    }

    [Fact]
    public async Task LookupTenant_ReturnsStatusAndCacheControl_ForActiveAndSuspended_And404ForDeactivated()
    {
        using var client = factory.CreateClient();
        var subdomain = $"lookup-{Guid.NewGuid():N}"[..20];

        var createResponse = await client.PostAsJsonAsync("/tenants", new
        {
            name = "Lookup Lifecycle Academy",
            subdomain,
            primaryColor = "#059669"
        });
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResponse.Content.ReadFromJsonAsync<CreateTenantResponse>();
        var tenantId = created!.Id;

        // Active -> 200 with status = "Active" and preserved Cache-Control header.
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"/tenants/lookup?subdomain={subdomain}"))
        {
            req.Headers.Add("X-Test-Anonymous", "true");
            var res = await client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.OK);
            res.Headers.CacheControl?.ToString().Should().Be(ExpectedCacheControl);
            var json = await res.Content.ReadFromJsonAsync<JsonElement>();
            json.GetProperty("status").GetString().Should().Be("Active");
            json.GetProperty("branding").GetProperty("primaryColor").GetString().Should().Be("#059669");
        }

        // Suspended -> 200 with status = "Suspended" and preserved Cache-Control header.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var tenant = await db.Tenants.SingleAsync(t => t.Id == tenantId);
            tenant.Suspend().IsError.Should().BeFalse();
            await db.SaveChangesAsync();
        }

        using (var req = new HttpRequestMessage(HttpMethod.Get, $"/tenants/lookup?subdomain={subdomain}"))
        {
            req.Headers.Add("X-Test-Anonymous", "true");
            var res = await client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.OK);
            res.Headers.CacheControl?.ToString().Should().Be(ExpectedCacheControl);
            var json = await res.Content.ReadFromJsonAsync<JsonElement>();
            json.GetProperty("status").GetString().Should().Be("Suspended");
            json.GetProperty("branding").GetProperty("primaryColor").GetString().Should().Be("#059669");
        }

        // Deactivated (even if not soft-deleted) -> 404.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var tenant = await db.Tenants.SingleAsync(t => t.Id == tenantId);
            tenant.Deactivate().IsError.Should().BeFalse();
            await db.SaveChangesAsync();
        }

        using (var req = new HttpRequestMessage(HttpMethod.Get, $"/tenants/lookup?subdomain={subdomain}"))
        {
            req.Headers.Add("X-Test-Anonymous", "true");
            var res = await client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
    }
}
