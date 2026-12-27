using System.Net;
using System.Net.Http.Json;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Infrastructure.Persistance;
using AlphaZero.Modules.Identity.Infrastructure.Models;
using AlphaZero.Modules.Tenants.Application.Queries;
using AlphaZero.Modules.Tenants.Presentation.Endpoints.CreateTenant;
using AlphaZero.Modules.Tenants.Tests.Integration.Abstractions;
using AlphaZero.Shared.Queries;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Tenants.Tests.Integration.Security;

[Collection("TenantsApi")]
public sealed class TenantsRealIamApiFactory : TenantsApiFactory
{
    protected override bool OwnsDatabase => false;
    protected override bool BypassIam => false;

    public void UseSharedDatabase(TenantsApiFactory primary)
    {
        var connectionString = primary.DbConnectionString;
        Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", connectionString);
        Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", connectionString);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Testing:BypassIAM", "false");
    }
}

[Collection("TenantsApi")]
public sealed class TenantsRealIamAndLifecycleTests : IClassFixture<TenantsRealIamApiFactory>
{
    private static readonly Guid TenantsManagerAccessPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000011");
    private static readonly Guid TenantAdminAccessPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000012");
    private static readonly Guid TenantSupportAccessPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000018");

    private readonly TenantsRealIamApiFactory _factory;
    private readonly HttpClient _client;

    public TenantsRealIamAndLifecycleTests(TenantsRealIamApiFactory factory, TenantsApiFactory primaryFactory)
    {
        _factory = factory;
        _factory.UseSharedDatabase(primaryFactory);
        _client = factory.CreateClient();
    }

    private async Task<Guid> SeedPrincipalAsync(string username, Guid tenantId, string scopePattern, Guid managedPolicyId)
    {
        var principalId = Guid.NewGuid();
        using var scope = _factory.Services.CreateScope();
        var identityDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var policy = await identityDb.ManagedPolicies.SingleAsync(p => p.Id == managedPolicyId);
        identityDb.Principals.Add(new PrincipalDataModel
        {
            Id = principalId,
            Username = $"{username}-{principalId:N}"[..32],
            PasswordHash = "unused-in-header-auth",
            Name = username,
            PrincipalType = PrincipalType.User,
            PrincipalScopePattern = scopePattern,
            TenantId = tenantId,
            ManagedPolicies = [policy]
        });

        await identityDb.SaveChangesAsync();
        return principalId;
    }

    private static HttpRequestMessage CreatePrincipalRequest(
        HttpMethod method,
        string url,
        Guid principalId,
        Guid? tenantIdClaim = null,
        object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Test-Auth-Method", "Principal");
        req.Headers.Add("X-Test-User-Id", principalId.ToString("D"));
        if (tenantIdClaim.HasValue)
            req.Headers.Add("X-Test-Tenant-Id", tenantIdClaim.Value.ToString("D"));
        if (body is not null)
            req.Content = JsonContent.Create(body);
        return req;
    }

    private async Task<(Guid TenantId, string Subdomain)> CreateTenantAsPlatformAsync(Guid platformPrincipalId, string prefix)
    {
        var subdomain = $"{prefix}-{Guid.NewGuid():N}"[..20];
        using var req = CreatePrincipalRequest(
            HttpMethod.Post,
            "/tenants",
            platformPrincipalId,
            tenantIdClaim: null,
            body: new { name = $"Academy {prefix}", subdomain, primaryColor = "#1E3A8A" });

        var res = await _client.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await res.Content.ReadFromJsonAsync<CreateTenantResponse>();
        return (created!.Id, subdomain);
    }

    [Fact]
    public async Task PlatformOperator_WithNoTenantClaimOrHeader_SucceedsOnListAndRouteIdEndpoints()
    {
        var platformId = await SeedPrincipalAsync("tenants-mgr", Guid.Empty, "az:*:*:*", TenantsManagerAccessPolicyId);
        var (tenantId, subdomain) = await CreateTenantAsPlatformAsync(platformId, "plat");

        using (var req = CreatePrincipalRequest(HttpMethod.Get, $"/tenants?q={subdomain}&page=1&perPage=10", platformId))
        {
            var res = await _client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.OK);
            var paged = await res.Content.ReadFromJsonAsync<PagedResult<TenantDto>>();
            paged!.Items.Should().ContainSingle(t => t.Id == tenantId);
        }

        using (var req = CreatePrincipalRequest(HttpMethod.Get, $"/tenants/{tenantId}", platformId))
        {
            var res = await _client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var req = CreatePrincipalRequest(HttpMethod.Put, $"/tenants/{tenantId}", platformId, body: new { name = "Updated By Platform" }))
        {
            var res = await _client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using (var req = CreatePrincipalRequest(HttpMethod.Patch, $"/tenants/{tenantId}/suspend", platformId))
        {
            var res = await _client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using (var req = CreatePrincipalRequest(HttpMethod.Patch, $"/tenants/{tenantId}/activate", platformId))
        {
            var res = await _client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using (var req = CreatePrincipalRequest(HttpMethod.Delete, $"/tenants/{tenantId}", platformId))
        {
            var res = await _client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
    }

    [Fact]
    public async Task TenantAdmin_And_TenantSupport_AreDeniedOnListAndOtherAcademy_AndAllowedOnOwnGetTenant()
    {
        var platformId = await SeedPrincipalAsync("tenants-mgr-2", Guid.Empty, "az:*:*:*", TenantsManagerAccessPolicyId);
        var (ownId, _) = await CreateTenantAsPlatformAsync(platformId, "own");
        var (otherId, _) = await CreateTenantAsPlatformAsync(platformId, "oth");

        var adminId = await SeedPrincipalAsync("tenant-admin", ownId, $"az:*:{ownId:D}:*", TenantAdminAccessPolicyId);
        var supportId = await SeedPrincipalAsync("tenant-supp", ownId, $"az:*:{ownId:D}:*", TenantSupportAccessPolicyId);

        foreach (var principalId in new[] { adminId, supportId })
        {
            // GET /tenants requires platform-only tenants:List
            using (var req = CreatePrincipalRequest(HttpMethod.Get, "/tenants?page=1&perPage=10", principalId, ownId))
            {
                (await _client.SendAsync(req)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            }

            // GET /tenants/{ownId} allowed
            using (var req = CreatePrincipalRequest(HttpMethod.Get, $"/tenants/{ownId}", principalId, ownId))
            {
                (await _client.SendAsync(req)).StatusCode.Should().Be(HttpStatusCode.OK);
            }

            // GET /tenants/{otherId} denied
            using (var req = CreatePrincipalRequest(HttpMethod.Get, $"/tenants/{otherId}", principalId, ownId))
            {
                (await _client.SendAsync(req)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            }
        }
    }

    [Fact]
    public async Task SuspendedAcademy_BlocksAuthAndAcademyPlane_With403_WhilePlatformCanActivate()
    {
        var platformId = await SeedPrincipalAsync("tenants-mgr-susp", Guid.Empty, "az:*:*:*", TenantsManagerAccessPolicyId);
        var (tenantId, _) = await CreateTenantAsPlatformAsync(platformId, "susp");
        var adminId = await SeedPrincipalAsync("admin-susp", tenantId, $"az:*:{tenantId:D}:*", TenantAdminAccessPolicyId);

        // Suspend as platform operator (no tenant header/claim)
        using (var req = CreatePrincipalRequest(HttpMethod.Patch, $"/tenants/{tenantId}/suspend", platformId))
        {
            (await _client.SendAsync(req)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        // POST /identity/auth/exchange-tenant-token -> 403 Tenant.Suspended
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/identity/auth/exchange-tenant-token"))
        {
            req.Headers.Add("X-Test-User-Id", Guid.NewGuid().ToString("D"));
            req.Content = JsonContent.Create(new
            {
                tenantId,
                publicKey = "pk-test",
                deviceName = "Test",
                platform = "Web"
            });
            var res = await _client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await res.Content.ReadAsStringAsync()).Should().Contain("Tenant.Suspended");
        }

        // POST /identity/auth/login-principal -> 403 Tenant.Suspended
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/identity/auth/login-principal"))
        {
            req.Headers.Add("X-Test-Anonymous", "true");
            req.Content = JsonContent.Create(new
            {
                tenantId,
                username = "any-user",
                password = "any-password"
            });
            var res = await _client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await res.Content.ReadAsStringAsync()).Should().Contain("Tenant.Suspended");
        }

        // Academy-plane request -> 403 Tenant.Suspended
        using (var req = CreatePrincipalRequest(HttpMethod.Get, "/courses/subjects", adminId, tenantId))
        {
            var res = await _client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await res.Content.ReadAsStringAsync()).Should().Contain("Tenant.Suspended");
        }

        // Platform route stays accessible to inspect and reactivate
        using (var req = CreatePrincipalRequest(HttpMethod.Get, $"/tenants/{tenantId}", platformId))
        {
            (await _client.SendAsync(req)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var req = CreatePrincipalRequest(HttpMethod.Patch, $"/tenants/{tenantId}/activate", platformId))
        {
            (await _client.SendAsync(req)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        // After reactivation, Academy-plane request is no longer blocked by Tenant.Suspended
        using (var req = CreatePrincipalRequest(HttpMethod.Get, "/courses/subjects", adminId, tenantId))
        {
            var res = await _client.SendAsync(req);
            (await res.Content.ReadAsStringAsync()).Should().NotContain("Tenant.Suspended");
        }
    }

    [Fact]
    public async Task DeactivatedAcademy_Returns404OnMutationsAuthAndAcademyPlane_AndReservesSubdomain()
    {
        var platformId = await SeedPrincipalAsync("tenants-mgr-deact", Guid.Empty, "az:*:*:*", TenantsManagerAccessPolicyId);
        var (tenantId, subdomain) = await CreateTenantAsPlatformAsync(platformId, "deact");
        var adminId = await SeedPrincipalAsync("admin-deact", tenantId, $"az:*:{tenantId:D}:*", TenantAdminAccessPolicyId);

        using (var req = CreatePrincipalRequest(HttpMethod.Patch, $"/tenants/{tenantId}/deactivate", platformId))
        {
            (await _client.SendAsync(req)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        // PUT/PATCH/DELETE -> 404 Tenant.NotFound
        using (var req = CreatePrincipalRequest(HttpMethod.Put, $"/tenants/{tenantId}", platformId, body: new { name = "Nope" }))
        {
            var res = await _client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await res.Content.ReadAsStringAsync()).Should().Contain("Tenant.NotFound");
        }

        foreach (var (method, path) in new[]
        {
            (HttpMethod.Patch, $"/tenants/{tenantId}/suspend"),
            (HttpMethod.Patch, $"/tenants/{tenantId}/activate"),
            (HttpMethod.Patch, $"/tenants/{tenantId}/deactivate"),
            (HttpMethod.Delete, $"/tenants/{tenantId}")
        })
        {
            using var req = CreatePrincipalRequest(method, path, platformId);
            var res = await _client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await res.Content.ReadAsStringAsync()).Should().Contain("Tenant.NotFound");
        }

        // Auth endpoints -> 404 Tenant.NotFound
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/identity/auth/exchange-tenant-token"))
        {
            req.Headers.Add("X-Test-User-Id", Guid.NewGuid().ToString("D"));
            req.Content = JsonContent.Create(new
            {
                tenantId,
                publicKey = "pk-deact",
                deviceName = "Test",
                platform = "Web"
            });
            var res = await _client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await res.Content.ReadAsStringAsync()).Should().Contain("Tenant.NotFound");
        }

        using (var req = new HttpRequestMessage(HttpMethod.Post, "/identity/auth/login-principal"))
        {
            req.Headers.Add("X-Test-Anonymous", "true");
            req.Content = JsonContent.Create(new
            {
                tenantId,
                username = "any-user",
                password = "any-password"
            });
            var res = await _client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await res.Content.ReadAsStringAsync()).Should().Contain("Tenant.NotFound");
        }

        // Academy-plane request -> 404 Tenant.NotFound
        using (var req = CreatePrincipalRequest(HttpMethod.Get, "/courses/subjects", adminId, tenantId))
        {
            var res = await _client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await res.Content.ReadAsStringAsync()).Should().Contain("Tenant.NotFound");
        }

        // Subdomain stays permanently reserved
        using (var req = CreatePrincipalRequest(HttpMethod.Post, "/tenants", platformId, body: new { name = "Reuse", subdomain, primaryColor = "#2563EB" }))
        {
            var res = await _client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await res.Content.ReadAsStringAsync()).Should().Contain("Tenant.SubdomainNotUnique");
        }
    }
}
