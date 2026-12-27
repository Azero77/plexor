using System.Net;
using System.Net.Http.Json;
using AlphaZero.Modules.Tenants.Application.Queries;
using AlphaZero.Modules.Tenants.Presentation.Endpoints.CreateTenant;
using AlphaZero.Modules.Tenants.Presentation.Endpoints.LookupTenant;
using AlphaZero.Modules.Tenants.Tests.Integration.Abstractions;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Queries;
using ErrorOr;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AlphaZero.Modules.Tenants.Tests.Integration.Security;

[Collection("TenantsApi")]
public sealed class TenantsSecurityApiFactory : TenantsApiFactory
{
    public FakePolicyEvaluatorService Evaluator { get; } = new();

    protected override bool OwnsDatabase => false;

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
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPolicyEvaluatorService>();
            services.AddSingleton<IPolicyEvaluatorService>(Evaluator);
        });
    }
}

public sealed class FakePolicyEvaluatorService : IPolicyEvaluatorService
{
    public Func<AuthorizationContext, ErrorOr<Success>> Handler { get; set; } = _ => Result.Success;
    public List<AuthorizationContext> EvaluatedContexts { get; } = [];

    public Task<ErrorOr<Success>> Authorize(AuthorizationContext context)
    {
        EvaluatedContexts.Add(context);
        return Task.FromResult(Handler(context));
    }
}

[Collection("TenantsApi")]
public sealed class TenantsPermissionTests : IClassFixture<TenantsSecurityApiFactory>, IDisposable
{
    private readonly TenantsSecurityApiFactory _factory;
    private readonly HttpClient _client;

    public TenantsPermissionTests(TenantsSecurityApiFactory factory, TenantsApiFactory primaryFactory)
    {
        _factory = factory;
        _factory.UseSharedDatabase(primaryFactory);
        _client = factory.CreateClient();
    }

    public void Dispose()
    {
        _factory.Evaluator.Handler = _ => Result.Success;
        _factory.Evaluator.EvaluatedContexts.Clear();
    }

    private async Task<(Guid TenantId, string Subdomain)> CreateTenantAsync()
    {
        var subdomain = $"auth-{Guid.NewGuid():N}"[..20];
        _factory.Evaluator.Handler = _ => Result.Success;

        var response = await _client.PostAsJsonAsync("/tenants", new
        {
            name = "Auth Matrix Academy",
            subdomain,
            primaryColor = "#2563eb",
            secondaryColor = "#0ea5e9",
            logoUrl = "https://cdn.example.com/logo.png",
            darkModeLogoUrl = "https://cdn.example.com/dark.png",
            faviconUrl = "https://cdn.example.com/favicon.ico"
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await response.Content.ReadFromJsonAsync<CreateTenantResponse>();
        created.Should().NotBeNull();

        _factory.Evaluator.EvaluatedContexts.Clear();
        return (created!.Id, subdomain);
    }

    [Fact]
    public async Task AllTenantsEndpoints_EnforceExpectedPermissionsAndResourceArns()
    {
        _factory.Evaluator.Handler = _ => Error.Forbidden("Access.Denied", "Denied");
        var randomId = Guid.NewGuid();

        var checks = new List<(string Route, HttpResponseMessage Response, string ExpectedAction, string ExpectedType, string ExpectedPath)>
        {
            ("GET /tenants", await _client.GetAsync("/tenants?page=1&perPage=10"),
                "tenants:View", "platform", "root"),
            ("GET /tenants/{id}", await _client.GetAsync($"/tenants/{randomId}"),
                "tenants:View", "tenant", $"tenant/{randomId:D}"),
            ("POST /tenants", await _client.PostAsJsonAsync("/tenants", new { name = "Blocked", subdomain = $"blk-{Guid.NewGuid():N}"[..16] }),
                "tenants:Manage", "platform", "root"),
            ("PUT /tenants/{id}", await _client.PutAsJsonAsync($"/tenants/{randomId}", new { name = "Blocked" }),
                "tenants:Manage", "tenant", $"tenant/{randomId:D}"),
            ("PATCH /tenants/{id}/suspend", await _client.PatchAsync($"/tenants/{randomId}/suspend", content: null),
                "tenants:Manage", "tenant", $"tenant/{randomId:D}"),
            ("PATCH /tenants/{id}/activate", await _client.PatchAsync($"/tenants/{randomId}/activate", content: null),
                "tenants:Manage", "tenant", $"tenant/{randomId:D}"),
            ("PATCH /tenants/{id}/deactivate", await _client.PatchAsync($"/tenants/{randomId}/deactivate", content: null),
                "tenants:Manage", "tenant", $"tenant/{randomId:D}"),
            ("DELETE /tenants/{id}", await _client.DeleteAsync($"/tenants/{randomId}"),
                "tenants:Manage", "tenant", $"tenant/{randomId:D}")
        };

        _factory.Evaluator.EvaluatedContexts.Should().HaveCount(checks.Count);

        for (var i = 0; i < checks.Count; i++)
        {
            var (route, response, expectedAction, expectedType, expectedPath) = checks[i];
            var ctx = _factory.Evaluator.EvaluatedContexts[i];

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, because: $"{route} should deny without permission");
            ctx.RequiredPermission.Should().Be(expectedAction, because: $"{route} action mismatch");
            ctx.ResourceType.Should().Be(expectedType, because: $"{route} resource type mismatch");
            ctx.ResourcePath.Should().Be(expectedPath, because: $"{route} resource path mismatch");
        }
    }

    [Fact]
    public async Task ViewOnlyPermission_AllowsReadsAndDeniesMutations()
    {
        var (tenantId, subdomain) = await CreateTenantAsync();

        _factory.Evaluator.Handler = ctx =>
            ctx.RequiredPermission == "tenants:View"
                ? Result.Success
                : Error.Forbidden("Access.Denied", "Requires tenants:Manage");

        // Reads allowed
        var getResponse = await _client.GetAsync($"/tenants/{tenantId}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = await getResponse.Content.ReadFromJsonAsync<TenantDto>();
        dto.Should().NotBeNull();
        dto!.Id.Should().Be(tenantId);
        dto.Name.Should().Be("Auth Matrix Academy");
        dto.Subdomain.Should().Be(subdomain);
        dto.PrimaryColor.Should().Be("#2563eb");

        var listResponse = await _client.GetAsync($"/tenants?q={subdomain}&page=1&perPage=10");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var paged = await listResponse.Content.ReadFromJsonAsync<PagedResult<TenantDto>>();
        paged.Should().NotBeNull();
        paged!.Items.Should().ContainSingle(t => t.Id == tenantId && t.PrimaryColor == "#2563eb");

        // Mutations denied
        var createResponse = await _client.PostAsJsonAsync("/tenants", new { name = "New", subdomain = $"new-{Guid.NewGuid():N}"[..16] });
        createResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var updateResponse = await _client.PutAsJsonAsync($"/tenants/{tenantId}", new { name = "Nope" });
        updateResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var deleteResponse = await _client.DeleteAsync($"/tenants/{tenantId}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var suspendResponse = await _client.PatchAsync($"/tenants/{tenantId}/suspend", content: null);
        suspendResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var activateResponse = await _client.PatchAsync($"/tenants/{tenantId}/activate", content: null);
        activateResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var deactivateResponse = await _client.PatchAsync($"/tenants/{tenantId}/deactivate", content: null);
        deactivateResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ManagePermission_AllowsMutations_AndLookupRemainsAnonymous()
    {
        var (tenantId, subdomain) = await CreateTenantAsync();

        // Anonymous lookup succeeds even when policy evaluator denies everything
        _factory.Evaluator.Handler = _ => Error.Forbidden("Access.Denied", "Denied");
        using var anonRequest = new HttpRequestMessage(HttpMethod.Get, $"/tenants/lookup?subdomain={subdomain.ToUpperInvariant()}");
        anonRequest.Headers.Add("X-Test-Anonymous", "true");
        var lookupResponse = await _client.SendAsync(anonRequest);
        lookupResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        _factory.Evaluator.EvaluatedContexts.Should().BeEmpty();

        var lookup = await lookupResponse.Content.ReadFromJsonAsync<LookupTenantResponse>();
        lookup.Should().NotBeNull();
        lookup!.Id.Should().Be(tenantId);
        lookup.Subdomain.Should().Be(subdomain);
        lookup.Branding.PrimaryColor.Should().Be("#2563eb");

        // Manage permission allows mutations
        _factory.Evaluator.Handler = ctx =>
            ctx.RequiredPermission == "tenants:Manage"
                ? Result.Success
                : Error.Forbidden("Access.Denied", "Requires tenants:Manage");

        var updateResponse = await _client.PutAsJsonAsync($"/tenants/{tenantId}", new { name = "Managed Update" });
        updateResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var deleteResponse = await _client.DeleteAsync($"/tenants/{tenantId}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }
}
