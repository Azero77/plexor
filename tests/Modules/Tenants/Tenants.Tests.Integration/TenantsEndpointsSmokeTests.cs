using System.Net;
using System.Net.Http.Json;
using AlphaZero.Modules.Tenants.Application;
using AlphaZero.Modules.Tenants.Application.Queries;
using AlphaZero.Modules.Tenants.Presentation.Endpoints.CreateTenant;
using AlphaZero.Modules.Tenants.Presentation.Endpoints.LookupTenant;
using AlphaZero.Modules.Tenants.Tests.Integration.Abstractions;
using AlphaZero.Shared.Queries;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Tenants.Tests.Integration;

[Collection("TenantsApi")]
public class TenantsEndpointsSmokeTests(TenantsApiFactory factory)
{
    [Fact]
    public void ServiceProvider_ResolvesITenantsModule()
    {
        using var scope = factory.Services.CreateScope();
        var module = scope.ServiceProvider.GetService<ITenantsModule>();

        module.Should().NotBeNull();
    }

    [Fact]
    public async Task AllSixTenantsEndpoints_WorkEndToEnd()
    {
        using var client = factory.CreateClient();
        var subdomain = $"smoke-{Guid.NewGuid():N}"[..20];

        // 1. POST /tenants
        var createResponse = await client.PostAsJsonAsync("/tenants", new
        {
            name = "Smoke Academy",
            subdomain,
            primaryColor = "#1E3A8A",
            secondaryColor = "#F59E0B",
            logoUrl = "https://cdn.example.com/logo.png",
            darkModeLogoUrl = "https://cdn.example.com/dark.png",
            faviconUrl = "https://cdn.example.com/favicon.ico"
        });
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResponse.Content.ReadFromJsonAsync<CreateTenantResponse>();
        created.Should().NotBeNull();
        var tenantId = created!.Id;
        tenantId.Should().NotBeEmpty();

        // 2. GET /tenants/{id}
        var getResponse = await client.GetAsync($"/tenants/{tenantId}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var tenantDto = await getResponse.Content.ReadFromJsonAsync<TenantDto>();
        tenantDto.Should().NotBeNull();
        tenantDto!.Id.Should().Be(tenantId);
        tenantDto.Name.Should().Be("Smoke Academy");
        tenantDto.Subdomain.Should().Be(subdomain);
        tenantDto.PrimaryColor.Should().Be("#1E3A8A");

        // 3. GET /tenants (list)
        var listResponse = await client.GetAsync($"/tenants?q={subdomain}&page=1&perPage=10");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var paged = await listResponse.Content.ReadFromJsonAsync<PagedResult<TenantDto>>();
        paged.Should().NotBeNull();
        paged!.Items.Should().Contain(t => t.Id == tenantId);

        // 4. GET /tenants/lookup?subdomain=... (anonymous)
        using var anonRequest = new HttpRequestMessage(HttpMethod.Get, $"/tenants/lookup?subdomain={subdomain}");
        anonRequest.Headers.Add("X-Test-Anonymous", "true");
        var lookupResponse = await client.SendAsync(anonRequest);
        lookupResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var lookup = await lookupResponse.Content.ReadFromJsonAsync<LookupTenantResponse>();
        lookup.Should().NotBeNull();
        lookup!.Id.Should().Be(tenantId);
        lookup.Subdomain.Should().Be(subdomain);
        lookup.Name.Should().Be("Smoke Academy");
        lookup.Branding.PrimaryColor.Should().Be("#1E3A8A");

        // 5. PUT /tenants/{id}
        var updateResponse = await client.PutAsJsonAsync($"/tenants/{tenantId}", new
        {
            name = "Smoke Academy Updated",
            primaryColor = "#059669",
            secondaryColor = "#F97316",
            logoUrl = "https://cdn.example.com/logo-v2.png",
            darkModeLogoUrl = "https://cdn.example.com/dark-v2.png",
            faviconUrl = "https://cdn.example.com/favicon-v2.ico"
        });
        updateResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var getAfterUpdate = await client.GetFromJsonAsync<TenantDto>($"/tenants/{tenantId}");
        getAfterUpdate.Should().NotBeNull();
        getAfterUpdate!.Name.Should().Be("Smoke Academy Updated");
        getAfterUpdate.PrimaryColor.Should().Be("#059669");

        // 6. DELETE /tenants/{id}
        var deleteResponse = await client.DeleteAsync($"/tenants/{tenantId}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var getAfterDelete = await client.GetAsync($"/tenants/{tenantId}");
        getAfterDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
