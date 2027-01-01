using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AlphaZero.Modules.Identity.Application.Auth.Commands.LoginAsTenantUser;
using AlphaZero.Modules.Identity.Application.Users.Queries.GetUserDevices;
using AlphaZero.Modules.Identity.Infrastructure.Persistance;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace Identity.Tests.Integration.Security;

public class StudentExchangeAndDeviceTests : IClassFixture<RealIamPrincipalApiFactory>
{
    private const string JwtSecret = "real-iam-test-jwt-secret-key-min-32-chars!";
    private const string JwtIssuer = "https://alphazero.test";
    private const string JwtAudience = "alphazero-api";
    private static readonly Guid StudentPrincipalId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly RealIamPrincipalApiFactory _factory;

    public StudentExchangeAndDeviceTests(RealIamPrincipalApiFactory factory)
    {
        _factory = factory;
    }

    private static string MintJwt(params Claim[] claims)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSecret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: JwtIssuer,
            audience: JwtAudience,
            claims: claims,
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private HttpClient CreateAuthedClient(string token, Guid? xTenantId = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (xTenantId.HasValue)
            client.DefaultRequestHeaders.Add("X-TenantId", xTenantId.Value.ToString());
        return client;
    }

    private async Task<string> LoginPrincipalAsync(HttpClient client, Guid tenantId, string username, string password)
    {
        var resp = await client.PostAsJsonAsync("/identity/auth/login-principal", new
        {
            tenantId,
            username,
            password
        });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var body = await resp.Content.ReadFromJsonAsync<TokenResponse>();
        body.Should().NotBeNull();
        return body!.Token;
    }

    private async Task<Guid> CreatePrincipalAsync(HttpClient client, string username, string password, string scope, string name)
    {
        var resp = await client.PostAsJsonAsync("/identity/principals", new
        {
            username,
            password,
            principalType = "User",
            principalScope = scope,
            name
        });
        resp.StatusCode.Should().Be(HttpStatusCode.Created, await resp.Content.ReadAsStringAsync());
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return doc.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task FullFlow_ExchangeWithNonGuidSub_BaselineAssignment_DeviceList_And_ResetMainCooldown()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var anonClient = _factory.CreateClient();

        // Provision TenantAdmin A and TenantAdmin B
        var opsToken = await LoginPrincipalAsync(
            anonClient,
            Guid.Empty,
            RealIamPrincipalApiFactory.BootstrapUsername,
            RealIamPrincipalApiFactory.BootstrapPassword);

        var opsClientA = CreateAuthedClient(opsToken, tenantA);
        var adminAId = await CreatePrincipalAsync(opsClientA, $"t05-admin-a-{Guid.NewGuid():N}", "StrongPass1!", $"az:*:{tenantA}:*", "Admin A");
        (await opsClientA.PostAsJsonAsync($"/identity/principals/{adminAId}/policies/managed/{RealIamPrincipalApiFactory.TenantAdminAccessPolicyId}", new { }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        var adminAUsername = await GetUsernameAsync(adminAId);
        var adminAToken = await LoginPrincipalAsync(anonClient, tenantA, adminAUsername, "StrongPass1!");
        var adminAClient = CreateAuthedClient(adminAToken, tenantA);

        var opsClientB = CreateAuthedClient(opsToken, tenantB);
        var adminBId = await CreatePrincipalAsync(opsClientB, $"t05-admin-b-{Guid.NewGuid():N}", "StrongPass1!", $"az:*:{tenantB}:*", "Admin B");
        (await opsClientB.PostAsJsonAsync($"/identity/principals/{adminBId}/policies/managed/{RealIamPrincipalApiFactory.TenantAdminAccessPolicyId}", new { }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        var adminBUsername = await GetUsernameAsync(adminBId);
        var adminBToken = await LoginPrincipalAsync(anonClient, tenantB, adminBUsername, "StrongPass1!");
        var adminBClient = CreateAuthedClient(adminBToken, tenantB);

        // 1. External IDP JWT with NON-GUID sub succeeds at exchange-tenant-token
        var studentExternalSub = $"keycloak|student-{Guid.NewGuid():N}";
        var externalToken = MintJwt(
            new Claim("sub", studentExternalSub),
            new Claim("name", "Tariq Student"));
        var externalClient = CreateAuthedClient(externalToken);

        // Empty / whitespace publicKey -> 400
        var badExchange = await externalClient.PostAsJsonAsync("/identity/auth/exchange-tenant-token", new
        {
            tenantId = tenantA,
            publicKey = "   ",
            deviceName = "Bad Phone",
            platform = "Android"
        });
        badExchange.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // First exchange creates TenantUser, registers main device, assigns StudentAccess at ForTenant(tenantA)
        var exchange1Resp = await externalClient.PostAsJsonAsync("/identity/auth/exchange-tenant-token", new
        {
            tenantId = tenantA,
            publicKey = $"pub-key-1-{Guid.NewGuid():N}",
            deviceName = "Phone 1",
            platform = "Android"
        });
        exchange1Resp.StatusCode.Should().Be(HttpStatusCode.OK, await exchange1Resp.Content.ReadAsStringAsync());
        var exchange1 = (await exchange1Resp.Content.ReadFromJsonAsync<TokenResponse>())!;
        exchange1.TenantUserId.Should().NotBeEmpty();
        exchange1.DeviceId.Should().NotBeNull();

        // Repeated exchange is idempotent (no duplicate Student assignment)
        var exchange2Resp = await externalClient.PostAsJsonAsync("/identity/auth/exchange-tenant-token", new
        {
            tenantId = tenantA,
            publicKey = $"pub-key-2-{Guid.NewGuid():N}",
            deviceName = "Laptop",
            platform = "Web"
        });
        exchange2Resp.StatusCode.Should().Be(HttpStatusCode.OK, await exchange2Resp.Content.ReadAsStringAsync());
        var exchange2 = (await exchange2Resp.Content.ReadFromJsonAsync<TokenResponse>())!;
        exchange2.TenantUserId.Should().Be(exchange1.TenantUserId);

        var expectedTenantArn = ResourceArn.ForTenant(tenantA).Value;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var assignments = await db.TenantPrincipalAssignments
                .IgnoreQueryFilters()
                .Where(a => a.TenantUserId == exchange1.TenantUserId && a.PrincipalId == StudentPrincipalId)
                .ToListAsync();
            assignments.Should().HaveCount(1);
            assignments[0].Resource.Value.Should().Be(expectedTenantArn);
            assignments[0].TenantId.Should().Be(tenantA);
        }

        // Another student in the same tenant (to verify GET /identity/users/devices returns only caller's devices)
        var otherExternalToken = MintJwt(
            new Claim("sub", $"keycloak|other-{Guid.NewGuid():N}"),
            new Claim("name", "Other Student"));
        var otherExchangeResp = await CreateAuthedClient(otherExternalToken).PostAsJsonAsync("/identity/auth/exchange-tenant-token", new
        {
            tenantId = tenantA,
            publicKey = $"other-pub-key-{Guid.NewGuid():N}",
            deviceName = "Other Phone",
            platform = "Ios"
        });
        otherExchangeResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // 2. GET /identity/users/devices returns only caller's devices
        var studentClient = CreateAuthedClient(exchange1.Token, tenantA);
        var devicesResp = await studentClient.GetAsync("/identity/users/devices");
        devicesResp.StatusCode.Should().Be(HttpStatusCode.OK, await devicesResp.Content.ReadAsStringAsync());
        var devices = await devicesResp.Content.ReadFromJsonAsync<List<UserDeviceDto>>();
        devices.Should().NotBeNull();
        devices!.Should().HaveCount(2);
        devices.Select(d => d.DeviceName).Should().BeEquivalentTo(["Phone 1", "Laptop"]);
        devices.Single(d => d.Id == exchange1.DeviceId!.Value).IsMainDevice.Should().BeTrue();

        // 3. Hardening: non-TenantUser -> 403, malformed sub GUID -> 401
        (await adminAClient.PostAsJsonAsync("/identity/users/devices", new
        {
            deviceName = "Admin Device",
            platform = "Web",
            publicKey = $"admin-key-{Guid.NewGuid():N}"
        })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await adminAClient.PostAsJsonAsync("/identity/users/devices/main", new
        {
            deviceId = exchange2.DeviceId
        })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var malformedSubToken = MintJwt(
            new Claim("sub", "not-a-valid-guid"),
            new Claim("auth_method", nameof(AuthenticationMethod.TenantUser)));
        var malformedClient = CreateAuthedClient(malformedSubToken, tenantA);
        (await malformedClient.PostAsJsonAsync("/identity/users/devices", new
        {
            deviceName = "Bad Sub Device",
            platform = "Web",
            publicKey = $"bad-sub-key-{Guid.NewGuid():N}"
        })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await malformedClient.PostAsJsonAsync("/identity/users/devices/main", new
        {
            deviceId = exchange2.DeviceId
        })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // 4. Cooldown enforcement & support reset-main recovery
        var switchWhileInCooldown = await studentClient.PostAsJsonAsync("/identity/users/devices/main", new
        {
            deviceId = exchange2.DeviceId
        });
        switchWhileInCooldown.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Student cannot reset own cooldown -> 403
        (await studentClient.PostAsync($"/identity/users/{exchange1.TenantUserId}/devices/reset-main", null))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Cross-tenant admin cannot reset -> 404
        (await adminBClient.PostAsync($"/identity/users/{exchange1.TenantUserId}/devices/reset-main", null))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Same-tenant admin resets cooldown -> 204
        var resetResp = await adminAClient.PostAsync($"/identity/users/{exchange1.TenantUserId}/devices/reset-main", null);
        resetResp.StatusCode.Should().Be(HttpStatusCode.NoContent, await resetResp.Content.ReadAsStringAsync());

        // Student can now switch main device immediately -> 204
        var switchAfterReset = await studentClient.PostAsJsonAsync("/identity/users/devices/main", new
        {
            deviceId = exchange2.DeviceId
        });
        switchAfterReset.StatusCode.Should().Be(HttpStatusCode.NoContent, await switchAfterReset.Content.ReadAsStringAsync());
    }

    private async Task<string> GetUsernameAsync(Guid principalId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var p = await db.Principals.IgnoreQueryFilters().FirstAsync(x => x.Id == principalId);
        return p.Username;
    }
}
