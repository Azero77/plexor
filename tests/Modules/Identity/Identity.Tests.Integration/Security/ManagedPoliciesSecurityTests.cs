using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AlphaZero.Modules.Identity.Application.Auth.Commands.LoginAsTenantUser;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Domain.Services;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Identity.Tests.Integration.Security;

public class ManagedPoliciesSecurityTests : IClassFixture<RealIamPrincipalApiFactory>
{
    private readonly RealIamPrincipalApiFactory _factory;

    public ManagedPoliciesSecurityTests(RealIamPrincipalApiFactory factory)
    {
        _factory = factory;
    }

    private static async Task<string> LoginPrincipalAsync(HttpClient client, Guid tenantId, string username, string password)
    {
        var resp = await client.PostAsJsonAsync("/identity/auth/login-principal", new
        {
            tenantId,
            username,
            password
        });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var token = await resp.Content.ReadFromJsonAsync<TokenResponse>();
        token.Should().NotBeNull();
        return token!.Token;
    }

    private static HttpClient CreateAuthedClient(RealIamPrincipalApiFactory factory, string token, Guid? xTenantId = null)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (xTenantId.HasValue)
            client.DefaultRequestHeaders.Add("X-TenantId", xTenantId.Value.ToString());
        return client;
    }

    private static async Task<Guid> CreatePrincipalAsync(
        HttpClient client,
        string username,
        string password,
        string principalScope,
        string name)
    {
        var resp = await client.PostAsJsonAsync("/identity/principals", new
        {
            username,
            password,
            principalType = "User",
            principalScope,
            name
        });
        resp.StatusCode.Should().Be(HttpStatusCode.Created, await resp.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task DiscoveryAndClassification_EnforcesPlatformVsTenantScopingAndRejectsPlatformActions()
    {
        var tenantId = Guid.NewGuid();
        var anonClient = _factory.CreateClient();

        // Platform caller logs in
        var opsToken = await LoginPrincipalAsync(
            anonClient,
            Guid.Empty,
            RealIamPrincipalApiFactory.BootstrapUsername,
            RealIamPrincipalApiFactory.BootstrapPassword);
        var opsClient = CreateAuthedClient(_factory, opsToken);
        var opsClientForTenant = CreateAuthedClient(_factory, opsToken, tenantId);

        // Provision TenantAdmin and Teacher in tenantId
        var adminUsername = "mp-admin-" + Guid.NewGuid().ToString("N")[..6];
        var adminId = await CreatePrincipalAsync(opsClientForTenant, adminUsername, "AdminPass123!", $"az:*:{tenantId}:*", "MP Admin");
        (await opsClientForTenant.PostAsJsonAsync($"/identity/principals/{adminId}/policies/managed/{RealIamPrincipalApiFactory.TenantAdminAccessPolicyId}", new { }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var teacherUsername = "mp-teacher-" + Guid.NewGuid().ToString("N")[..6];
        var teacherId = await CreatePrincipalAsync(opsClientForTenant, teacherUsername, "TeacherPass123!", $"az:*:{tenantId}:*", "MP Teacher");
        (await opsClientForTenant.PostAsJsonAsync($"/identity/principals/{teacherId}/policies/managed/{RealIamPrincipalApiFactory.TeacherAccessPolicyId}", new { }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var adminToken = await LoginPrincipalAsync(anonClient, tenantId, adminUsername, "AdminPass123!");
        var adminClient = CreateAuthedClient(_factory, adminToken);

        var teacherToken = await LoginPrincipalAsync(anonClient, tenantId, teacherUsername, "TeacherPass123!");
        var teacherClient = CreateAuthedClient(_factory, teacherToken);

        // 1. Platform caller gets ALL policies (both TenantAssignable and Platform)
        var opsListResp = await opsClient.GetAsync("/identity/policies/managed");
        opsListResp.StatusCode.Should().Be(HttpStatusCode.OK, await opsListResp.Content.ReadAsStringAsync());
        using (var doc = JsonDocument.Parse(await opsListResp.Content.ReadAsStringAsync()))
        {
            var names = doc.RootElement.EnumerateArray().Select(e => e.GetProperty("name").GetString()).ToList();
            names.Should().Contain(["SuperAdminAccess", "PlatformFinanceAccess", "TenantAdminAccess", "TeacherAccess", "CourseWorkerAccess"]);
        }

        // 2. TenantAdmin caller gets ONLY TenantAssignable policies
        var adminListResp = await adminClient.GetAsync("/identity/policies/managed");
        adminListResp.StatusCode.Should().Be(HttpStatusCode.OK, await adminListResp.Content.ReadAsStringAsync());
        using (var doc = JsonDocument.Parse(await adminListResp.Content.ReadAsStringAsync()))
        {
            var items = doc.RootElement.EnumerateArray().ToList();
            items.Should().NotBeEmpty();
            items.Should().OnlyContain(e => e.GetProperty("classification").GetInt32() == (int)ManagedPolicyClassification.TenantAssignable);
            var names = items.Select(e => e.GetProperty("name").GetString()).ToList();
            names.Should().Contain(["TenantAdminAccess", "TeacherAccess", "CourseWorkerAccess"]);
            names.Should().NotContain(["SuperAdminAccess", "PlatformFinanceAccess", "TenantsManagerAccess", "AppSupportAccess"]);
        }

        // 3. Unprivileged caller (Teacher) is forbidden
        var teacherListResp = await teacherClient.GetAsync("/identity/policies/managed");
        teacherListResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 4. CreateManagedPolicy rejects Platform action or wildcard inside TenantAssignable (default and explicit)
        var badDefaultResp = await opsClient.PostAsJsonAsync("/identity/policies/managed", new
        {
            name = "BadDefault-" + Guid.NewGuid().ToString("N")[..6],
            statements = new[] { new { sid = "AllowTenants", actions = new[] { "tenants:Manage" }, effect = true } }
        });
        badDefaultResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var badWildcardResp = await opsClient.PostAsJsonAsync("/identity/policies/managed", new
        {
            name = "BadWildcard-" + Guid.NewGuid().ToString("N")[..6],
            classification = ManagedPolicyClassification.TenantAssignable,
            statements = new[] { new { sid = "AllowTenantsWildcard", actions = new[] { "tenants:*" }, effect = true } }
        });
        badWildcardResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 5. CreateManagedPolicy allows Platform action when Classification is Platform
        var platformPolicyName = "CustomPlatform-" + Guid.NewGuid().ToString("N")[..6];
        var okPlatformResp = await opsClient.PostAsJsonAsync("/identity/policies/managed", new
        {
            name = platformPolicyName,
            classification = ManagedPolicyClassification.Platform,
            statements = new[] { new { sid = "AllowTenants", actions = new[] { "tenants:Manage" }, effect = true } }
        });
        okPlatformResp.StatusCode.Should().Be(HttpStatusCode.Created, await okPlatformResp.Content.ReadAsStringAsync());

        // Verify TenantAdmin still cannot see the newly created Platform policy
        var adminListRespAfter = await adminClient.GetAsync("/identity/policies/managed");
        adminListRespAfter.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await adminListRespAfter.Content.ReadAsStringAsync()))
        {
            var names = doc.RootElement.EnumerateArray().Select(e => e.GetProperty("name").GetString()).ToList();
            names.Should().NotContain(platformPolicyName);
        }

        // 6. Verify updated seeded authoring permissions via PolicyEvaluationEngine
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext>();
        var engine = new PolicyEvaluationEngine(new ConditionEvaluatorService(null!, []));
        var videoArn = ResourceArn.ForVideo(tenantId, Guid.NewGuid());
        var docArn = ResourceArn.ForDocument(tenantId, Guid.NewGuid());

        async Task<bool> PolicyAllows(string policyName, string permission, ResourceArn targetArn)
        {
            var policy = await db.ManagedPolicies.SingleAsync(p => p.Name == policyName);
            var statements = policy.GetPolicyStatements($"az:*:{tenantId}:*", tenantId).Value;
            var ctx = new AuthorizationContext { AuthenticationMethod = "Principal", TenantId = tenantId, RequiredPermission = permission };
            return !(await engine.Evaluate(statements, ctx, targetArn)).IsError;
        }

        (await PolicyAllows("CourseWorkerAccess", "video:Stream", videoArn)).Should().BeTrue();
        (await PolicyAllows("TeacherAccess", "video:Stream", videoArn)).Should().BeTrue();
        (await PolicyAllows("TeacherAccess", "video:Upload", videoArn)).Should().BeTrue();
        (await PolicyAllows("TeacherAccess", "documents:Upload", docArn)).Should().BeTrue();
        (await PolicyAllows("TenantAdminAccess", "video:Stream", videoArn)).Should().BeFalse();
    }
}
