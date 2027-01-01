using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AlphaZero.API;
using AlphaZero.Modules.Courses.Infrastructure.Persistance;
using AlphaZero.Modules.Identity.Application.Auth.Commands.LoginAsTenantUser;
using AlphaZero.Modules.Identity.Application.Principals.Queries.ListPrincipals;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Infrastructure.Persistance.Seeding;
using AlphaZero.Shared.Queries;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;

namespace Identity.Tests.Integration.Security;

public class RealIamPrincipalApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string BootstrapUsername = "prod-ops-admin";
    public const string BootstrapPassword = "OpsStrongPassword123!";
    private const string JwtSecret = "real-iam-test-jwt-secret-key-min-32-chars!";
    private const string JwtIssuer = "https://alphazero.test";
    private const string JwtAudience = "alphazero-api";

    public static readonly Guid TenantAdminAccessPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000012");
    public static readonly Guid TeacherAccessPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000004");
    public static readonly Guid SuperAdminAccessPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000005");
    public static readonly Guid TenantsManagerAccessPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000011");
    public static readonly Guid AppSupportAccessPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000019");

    private readonly PostgreSqlContainer _dbContainer = new PostgreSqlBuilder()
        .WithImage("postgres:16.1-alpine3.19")
        .WithDatabase("alphazero_identity_real_iam_test")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    public RealIamPrincipalApiFactory()
    {
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Production");
        Environment.SetEnvironmentVariable("DOTNET_USE_POLLING_FILE_WATCHER", "1");
    }

    public async Task InitializeAsync()
    {
        await _dbContainer.StartAsync();
        var identityOpts = new DbContextOptionsBuilder<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext>()
            .UseNpgsql(_dbContainer.GetConnectionString(), h =>
            {
                h.MigrationsAssembly(typeof(AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext).Assembly.FullName);
                h.MigrationsHistoryTable("__IdentityMigrationHistory");
            })
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning))
            .Options;
        await using (var identityDb = new AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext(identityOpts, new AlphaZero.Shared.Infrastructure.Tenats.FakeTenantProvider()))
        {
            await identityDb.Database.MigrateAsync();
        }
        await AlphaZero.Modules.Payments.Infrastructure.Persistence.Migrations.PaymentsSqlMigrationRunner.ApplyAsync(_dbContainer.GetConnectionString());
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("Testing:BypassIAM", "false");
        builder.UseSetting("DatabaseSettings:ConnectionString", _dbContainer.GetConnectionString());
        builder.UseSetting("Jwt:Secret", JwtSecret);
        builder.UseSetting("Jwt:Issuer", JwtIssuer);
        builder.UseSetting("Jwt:Audience", JwtAudience);
        builder.UseSetting("Authentication:InternalIssuer", JwtIssuer);
        builder.UseSetting("Authentication:InternalAudience", JwtAudience);
        builder.UseSetting("Authentication:Authority", JwtIssuer);
        builder.UseSetting("Authentication:Audience", JwtAudience);
        builder.UseSetting("Cloudflare:PlaybackTicketSecret", "iam-test-prod-secret-min-32-chars-long!!!");
        builder.UseSetting("AccessTicket:Secret", "iam-test-prod-access-secret-min-32-chars!");
        builder.UseSetting("Identity:BootstrapOperator:Username", BootstrapUsername);
        builder.UseSetting("Identity:BootstrapOperator:Password", BootstrapPassword);
        builder.UseSetting("Identity:BootstrapOperator:Name", "Prod Ops Admin");
        builder.UseSetting("Identity:BootstrapOperator:PolicyName", "SuperAdminAccess");

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(new Aspire.Shared.AWSResources
            {
                VideoProgressQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue" },
                VideoFailedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-failed" },
                VideoPublishedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-pub" },
                DocumentUploadedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-doc" },
                DocumentProcessingCompletedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-doc-completed" },
                DocumentProcessingFailedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-doc-failed" }
            });

            services.RemoveAll<DbContextOptions<AppDbContext>>();
            services.RemoveAll<DbContextOptions>();
            services.RemoveAll<AppDbContext>();

            var connectionString = _dbContainer.GetConnectionString();
            services.AddDbContext<AppDbContext>((sp, opts) =>
            {
                opts.UseNpgsql(connectionString, h =>
                {
                    h.MigrationsAssembly(typeof(AppDbContext).Assembly.FullName);
                    h.MigrationsHistoryTable("__CoursesMigrationHistory", AppDbContext.Schema);
                });
                opts.AddInterceptors(sp.GetRequiredService<AlphaZero.Shared.Infrastructure.SoftDelete.SoftDeleteInterceptor>());
                opts.ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning));
            });

            services.AddScoped<MassTransit.IPublishEndpoint>(sp => sp.GetRequiredService<MassTransit.IBus>());
            services.RemoveAll<AlphaZero.Shared.Authorization.ITenantLifecycleGuard>();
            services.AddSingleton<AlphaZero.Shared.Authorization.ITenantLifecycleGuard, Identity.Tests.Integration.Abstractions.AllowAllTenantLifecycleGuard>();
        });
    }

    public new async Task DisposeAsync()
    {
        await _dbContainer.StopAsync();
    }
}

public class PrincipalSecurityTests : IClassFixture<RealIamPrincipalApiFactory>
{
    private readonly RealIamPrincipalApiFactory _factory;

    public PrincipalSecurityTests(RealIamPrincipalApiFactory factory)
    {
        _factory = factory;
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
        string principalType,
        string? principalScope,
        string name)
    {
        var resp = await client.PostAsJsonAsync("/identity/principals", new
        {
            username,
            password,
            principalType,
            principalScope,
            name
        });
        resp.StatusCode.Should().Be(HttpStatusCode.Created, await resp.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task FullFlow_BootstrapOperator_ProvisionsTenantAdmin_AndEnforcesIdorAndEscalationGuards()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var anonClient = _factory.CreateClient();

        // 1. Verify bootstrap operator works in non-Development environment (env/config-driven, no dev users)
        var opsToken = await LoginPrincipalAsync(
            anonClient,
            Guid.Empty,
            RealIamPrincipalApiFactory.BootstrapUsername,
            RealIamPrincipalApiFactory.BootstrapPassword);

        // 2. Platform operator creates TenantAdmin for Academy A & Academy B
        var opsClientA = CreateAuthedClient(_factory, opsToken, tenantA);
        var adminAId = await CreatePrincipalAsync(opsClientA, "admin-a", "AdminPass123!", "User", $"az:*:{tenantA}:*", "Admin A");
        (await opsClientA.PostAsJsonAsync($"/identity/principals/{adminAId}/policies/managed/{RealIamPrincipalApiFactory.TenantAdminAccessPolicyId}", new { }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var opsClientB = CreateAuthedClient(_factory, opsToken, tenantB);
        var adminBId = await CreatePrincipalAsync(opsClientB, "admin-b", "AdminPass123!", "User", $"az:*:{tenantB}:*", "Admin B");
        (await opsClientB.PostAsJsonAsync($"/identity/principals/{adminBId}/policies/managed/{RealIamPrincipalApiFactory.TenantAdminAccessPolicyId}", new { }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Find PlatformFinanceAccess policy ID from DB
        Guid platformFinancePolicyId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext>();
            platformFinancePolicyId = (await db.ManagedPolicies.SingleAsync(p => p.Name == "PlatformFinanceAccess")).Id;
        }

        // 3. TenantAdmin A logs in
        var adminAToken = await LoginPrincipalAsync(anonClient, tenantA, "admin-a", "AdminPass123!");
        var adminAClient = CreateAuthedClient(_factory, adminAToken);

        // 4. Happy path: TenantAdmin A creates same-tenant staff principal and attaches TeacherAccess
        var teacherId = await CreatePrincipalAsync(adminAClient, "teacher-a", "TeacherPass123!", "User", $"az:*:{tenantA}:*", "Teacher A");
        (await adminAClient.PostAsJsonAsync($"/identity/principals/{teacherId}/policies/managed/{RealIamPrincipalApiFactory.TeacherAccessPolicyId}", new { }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        // 5. Escalation protection (403): out-of-scope principal creation
        foreach (var badScope in new[] { "az:*:*:*", $"az:*:{tenantB}:*", "az:platform:global:platform/root" })
        {
            var escalateResp = await adminAClient.PostAsJsonAsync("/identity/principals", new
            {
                username = "esc-" + Guid.NewGuid().ToString("N")[..6],
                password = "Password123!",
                principalType = "User",
                principalScope = badScope,
                name = "Escalated"
            });
            escalateResp.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"scope '{badScope}' must be rejected");
        }

        // 6. Escalation protection (403): attaching Platform managed policies
        foreach (var platformPolicyId in new[]
        {
            RealIamPrincipalApiFactory.TenantsManagerAccessPolicyId,
            RealIamPrincipalApiFactory.SuperAdminAccessPolicyId,
            platformFinancePolicyId,
            RealIamPrincipalApiFactory.AppSupportAccessPolicyId
        })
        {
            var attachResp = await adminAClient.PostAsJsonAsync($"/identity/principals/{teacherId}/policies/managed/{platformPolicyId}", new { });
            attachResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        // 7. Escalation protection (403): out-of-scope inline policy statement
        var inlineEscalateResp = await adminAClient.PostAsJsonAsync($"/identity/principals/{teacherId}/policies/inline", new
        {
            policyName = "BadInline",
            statements = new[]
            {
                new
                {
                    sid = "EscalateSid",
                    effect = true,
                    actions = new[] { "courses:View" },
                    resources = new[] { "az:*:*:*" }
                }
            }
        });
        inlineEscalateResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 8. Cross-tenant IDOR (404 Principal.NotFound) on all principal-by-id routes
        (await adminAClient.GetAsync($"/identity/principals/{adminBId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await adminAClient.DeleteAsync($"/identity/principals/{adminBId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await adminAClient.GetAsync($"/identity/principals/{adminBId}/policies")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await adminAClient.PostAsJsonAsync($"/identity/principals/{adminBId}/policies/inline", new
        {
            policyName = "IdorInline",
            statements = new[]
            {
                new
                {
                    sid = "IdorSid",
                    effect = true,
                    actions = new[] { "courses:View" },
                    resources = new[] { $"az:course:{tenantA}:*" }
                }
            }
        })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await adminAClient.DeleteAsync($"/identity/principals/{adminBId}/policies/inline/{Guid.NewGuid()}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await adminAClient.PostAsJsonAsync($"/identity/principals/{adminBId}/policies/managed/{RealIamPrincipalApiFactory.TeacherAccessPolicyId}", new { }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await adminAClient.DeleteAsync($"/identity/principals/{adminBId}/policies/managed/{RealIamPrincipalApiFactory.TenantAdminAccessPolicyId}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        // 9. GET /identity/principals: filtering, soft-delete, paging bounds
        var deletedId = await CreatePrincipalAsync(adminAClient, "deleted-a", "Password123!", "User", $"az:*:{tenantA}:*", "Deleted A");
        (await adminAClient.DeleteAsync($"/identity/principals/{deletedId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var listActive = await adminAClient.GetFromJsonAsync<PagedResult<PrincipalDto>>("/identity/principals?page=1&perPage=25");
        listActive.Should().NotBeNull();
        listActive!.Items.Should().Contain(p => p.Username == "teacher-a");
        listActive.Items.Should().NotContain(p => p.Username == "admin-b");
        listActive.Items.Should().NotContain(p => p.Username == "deleted-a");

        var listWithDeleted = await adminAClient.GetFromJsonAsync<PagedResult<PrincipalDto>>("/identity/principals?includeDeleted=true&search=deleted");
        listWithDeleted!.Items.Should().ContainSingle(p => p.Username == "deleted-a" && p.IsDeleted);

        (await adminAClient.GetAsync("/identity/principals?page=0")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await adminAClient.GetAsync("/identity/principals?perPage=101")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await adminAClient.GetAsync("/identity/principals?principalType=Bogus")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 10. Removed stub endpoint returns 404
        (await adminAClient.GetAsync($"/identity/resources/course/{Guid.NewGuid()}/principals")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ResetPassword_EnforcesAuthScopeTypeAndCrossTenantGuards_AndRegisterStudentIsRemoved()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var anonClient = _factory.CreateClient();

        // Obsolete register-student endpoint is removed (404)
        var registerResp = await anonClient.PostAsJsonAsync("/identity/auth/register-student", new
        {
            tenantId = tenantA,
            username = "obsolete-student",
            password = "Password123!",
            name = "Obsolete Student"
        });
        registerResp.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Bootstrap platform operator
        var opsToken = await LoginPrincipalAsync(
            anonClient,
            Guid.Empty,
            RealIamPrincipalApiFactory.BootstrapUsername,
            RealIamPrincipalApiFactory.BootstrapPassword);

        // Provision TenantAdmin A & B
        var opsClientA = CreateAuthedClient(_factory, opsToken, tenantA);
        var adminAId = await CreatePrincipalAsync(opsClientA, "reset-admin-a", "AdminPass123!", "User", $"az:*:{tenantA}:*", "Reset Admin A");
        (await opsClientA.PostAsJsonAsync($"/identity/principals/{adminAId}/policies/managed/{RealIamPrincipalApiFactory.TenantAdminAccessPolicyId}", new { }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var opsClientB = CreateAuthedClient(_factory, opsToken, tenantB);
        var adminBId = await CreatePrincipalAsync(opsClientB, "reset-admin-b", "AdminPass123!", "User", $"az:*:{tenantB}:*", "Reset Admin B");
        (await opsClientB.PostAsJsonAsync($"/identity/principals/{adminBId}/policies/managed/{RealIamPrincipalApiFactory.TenantAdminAccessPolicyId}", new { }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        // TenantAdmin A logs in and creates local user, managed user, role principal, and teacher without ManagePrincipals
        var adminAToken = await LoginPrincipalAsync(anonClient, tenantA, "reset-admin-a", "AdminPass123!");
        var adminAClient = CreateAuthedClient(_factory, adminAToken);

        var localUserId = await CreatePrincipalAsync(adminAClient, "reset-user-a", "OldPassword123!", "User", $"az:course:{tenantA}:*", "Reset User A");
        var managedUserId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext>();
            db.Principals.Add(new AlphaZero.Modules.Identity.Infrastructure.Models.PrincipalDataModel
            {
                Id = managedUserId,
                Username = "reset-managed-a",
                PasswordHash = "hashed",
                Name = "Managed User A",
                PrincipalType = PrincipalType.User,
                PrincipalScopePattern = null,
                TenantId = tenantA
            });
            await db.SaveChangesAsync();
        }
        var roleId = await CreatePrincipalAsync(adminAClient, "reset-role-a", "RolePass123!", "Role", $"az:*:{tenantA}:*", "Role A");
        var teacherId = await CreatePrincipalAsync(adminAClient, "reset-teacher-a", "TeacherPass123!", "User", $"az:*:{tenantA}:*", "Teacher A");
        (await adminAClient.PostAsJsonAsync($"/identity/principals/{teacherId}/policies/managed/{RealIamPrincipalApiFactory.TeacherAccessPolicyId}", new { }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Unauthenticated -> 401
        (await anonClient.PostAsJsonAsync($"/identity/users/{localUserId}/reset-password", new { newPassword = "NewPassword123!" }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Missing ManagePrincipals permission -> 403
        var teacherToken = await LoginPrincipalAsync(anonClient, tenantA, "reset-teacher-a", "TeacherPass123!");
        var teacherClient = CreateAuthedClient(_factory, teacherToken);
        (await teacherClient.PostAsJsonAsync($"/identity/users/{localUserId}/reset-password", new { newPassword = "NewPassword123!" }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Validation error (empty / < 8 chars) -> 400
        (await adminAClient.PostAsJsonAsync($"/identity/users/{localUserId}/reset-password", new { newPassword = "" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await adminAClient.PostAsJsonAsync($"/identity/users/{localUserId}/reset-password", new { newPassword = "short" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Cross-tenant & unknown -> 404 Principal.NotFound
        (await adminAClient.PostAsJsonAsync($"/identity/users/{adminBId}/reset-password", new { newPassword = "NewPassword123!" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await adminAClient.PostAsJsonAsync($"/identity/users/{Guid.NewGuid()}/reset-password", new { newPassword = "NewPassword123!" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Role or managed principal -> 409 Principal.ManagedOrRole
        var roleResetResp = await adminAClient.PostAsJsonAsync($"/identity/users/{roleId}/reset-password", new { newPassword = "NewPassword123!" });
        roleResetResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await roleResetResp.Content.ReadAsStringAsync()).Should().Contain("Principal.ManagedOrRole");

        var managedResetResp = await adminAClient.PostAsJsonAsync($"/identity/users/{managedUserId}/reset-password", new { newPassword = "NewPassword123!" });
        managedResetResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await managedResetResp.Content.ReadAsStringAsync()).Should().Contain("Principal.ManagedOrRole");

        // Narrow-scoped caller attempting to reset broader target -> 403
        var narrowUserId = await CreatePrincipalAsync(adminAClient, "narrow-mgr-a", "NarrowPass123!", "User", $"az:course:{tenantA}:*", "Narrow Mgr A");
        (await adminAClient.PostAsJsonAsync($"/identity/principals/{narrowUserId}/policies/inline", new
        {
            policyName = "NarrowManagePrincipals",
            statements = new[]
            {
                new
                {
                    sid = "ManagePrincipalsTenant",
                    effect = true,
                    actions = new[] { "identity:ManagePrincipals" },
                    resources = new[] { $"az:tenant:{tenantA}:tenants/tenant/{tenantA}" }
                }
            }
        })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var narrowToken = await LoginPrincipalAsync(anonClient, tenantA, "narrow-mgr-a", "NarrowPass123!");
        var narrowClient = CreateAuthedClient(_factory, narrowToken);
        (await narrowClient.PostAsJsonAsync($"/identity/users/{adminAId}/reset-password", new { newPassword = "NewPassword123!" }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Happy path: TenantAdmin resets local User password -> 204
        var resetResp = await adminAClient.PostAsJsonAsync($"/identity/users/{localUserId}/reset-password", new { newPassword = "NewPassword123!" });
        resetResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Old password fails, new password succeeds via login-principal
        var oldLoginResp = await anonClient.PostAsJsonAsync("/identity/auth/login-principal", new
        {
            tenantId = tenantA,
            username = "reset-user-a",
            password = "OldPassword123!"
        });
        oldLoginResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        await LoginPrincipalAsync(anonClient, tenantA, "reset-user-a", "NewPassword123!");

        // Platform operator can also reset a tenant user's password
        (await opsClientA.PostAsJsonAsync($"/identity/users/{localUserId}/reset-password", new { newPassword = "OpsResetPassword123!" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        await LoginPrincipalAsync(anonClient, tenantA, "reset-user-a", "OpsResetPassword123!");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CreatePrincipal_UserWithNullOrEmptyScope_IsRejected(string? scope)
    {
        var tenantA = Guid.NewGuid();
        var anonClient = _factory.CreateClient();
        var opsToken = await LoginPrincipalAsync(
            anonClient,
            Guid.Empty,
            RealIamPrincipalApiFactory.BootstrapUsername,
            RealIamPrincipalApiFactory.BootstrapPassword);
        var opsClientA = CreateAuthedClient(_factory, opsToken, tenantA);

        var resp = await opsClientA.PostAsJsonAsync("/identity/principals", new
        {
            username = "no-scope-" + Guid.NewGuid().ToString("N")[..6],
            password = "Password123!",
            principalType = "User",
            principalScope = scope,
            name = "No Scope User"
        });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task CreatePrincipal_WithManagedAndInlinePolicies_CommitsAtomically_AndAllowsImmediateLoginAndAuth()
    {
        var tenantA = Guid.NewGuid();
        var anonClient = _factory.CreateClient();
        var opsToken = await LoginPrincipalAsync(
            anonClient,
            Guid.Empty,
            RealIamPrincipalApiFactory.BootstrapUsername,
            RealIamPrincipalApiFactory.BootstrapPassword);
        var opsClientA = CreateAuthedClient(_factory, opsToken, tenantA);

        var adminAId = await CreatePrincipalAsync(opsClientA, "onestep-admin-a", "AdminPass123!", "User", $"az:*:{tenantA}:*", "OneStep Admin A");
        (await opsClientA.PostAsJsonAsync($"/identity/principals/{adminAId}/policies/managed/{RealIamPrincipalApiFactory.TenantAdminAccessPolicyId}", new { }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var adminAToken = await LoginPrincipalAsync(anonClient, tenantA, "onestep-admin-a", "AdminPass123!");
        var adminAClient = CreateAuthedClient(_factory, adminAToken);

        var createResp = await adminAClient.PostAsJsonAsync("/identity/principals", new
        {
            username = "onestep-user-a",
            password = "OneStepPassword123!",
            principalType = "User",
            principalScope = $"az:*:{tenantA}:*",
            name = "OneStep User A",
            managedPolicyIds = new[] { RealIamPrincipalApiFactory.TeacherAccessPolicyId },
            inlinePolicies = new[]
            {
                new
                {
                    name = "InlineManagePrincipals",
                    statements = new[]
                    {
                        new
                        {
                            sid = "AllowManage",
                            effect = true,
                            actions = new[] { "identity:ManagePrincipals" },
                            resources = new[] { $"az:tenant:{tenantA}:tenants/tenant/{tenantA}" }
                        }
                    }
                }
            }
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.Created, await createResp.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
        var newId = doc.RootElement.GetProperty("id").GetGuid();

        var policiesResp = await adminAClient.GetAsync($"/identity/principals/{newId}/policies");
        policiesResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var policiesBody = await policiesResp.Content.ReadAsStringAsync();
        policiesBody.Should().Contain("TeacherAccess");
        policiesBody.Should().Contain("InlineManagePrincipals");
        policiesBody.Should().Contain("AllowManage");

        var newUserToken = await LoginPrincipalAsync(anonClient, tenantA, "onestep-user-a", "OneStepPassword123!");
        var newUserClient = CreateAuthedClient(_factory, newUserToken);
        var listResp = await newUserClient.GetAsync("/identity/principals");
        listResp.StatusCode.Should().Be(HttpStatusCode.OK, await listResp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task CreatePrincipal_WithInvalidOrEscalatingPolicies_RollsBackAtomically_LeavingNoOrphanPrincipal()
    {
        var tenantA = Guid.NewGuid();
        var anonClient = _factory.CreateClient();
        var opsToken = await LoginPrincipalAsync(
            anonClient,
            Guid.Empty,
            RealIamPrincipalApiFactory.BootstrapUsername,
            RealIamPrincipalApiFactory.BootstrapPassword);
        var opsClientA = CreateAuthedClient(_factory, opsToken, tenantA);

        var adminAId = await CreatePrincipalAsync(opsClientA, "atomic-admin-a", "AdminPass123!", "User", $"az:*:{tenantA}:*", "Atomic Admin A");
        (await opsClientA.PostAsJsonAsync($"/identity/principals/{adminAId}/policies/managed/{RealIamPrincipalApiFactory.TenantAdminAccessPolicyId}", new { }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var adminAToken = await LoginPrincipalAsync(anonClient, tenantA, "atomic-admin-a", "AdminPass123!");
        var adminAClient = CreateAuthedClient(_factory, adminAToken);

        // 1. Missing managed policy ID -> 404, no principal created
        var missingUser = "orphan-missing-" + Guid.NewGuid().ToString("N")[..6];
        var missingResp = await adminAClient.PostAsJsonAsync("/identity/principals", new
        {
            username = missingUser,
            password = "Password123!",
            principalType = "User",
            principalScope = $"az:*:{tenantA}:*",
            name = "Orphan Missing",
            managedPolicyIds = new[] { RealIamPrincipalApiFactory.TeacherAccessPolicyId, Guid.NewGuid() }
        });
        missingResp.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // 2. Platform managed policy attached by tenant admin -> 403, no principal created
        var platformUser = "orphan-platform-" + Guid.NewGuid().ToString("N")[..6];
        var platformResp = await adminAClient.PostAsJsonAsync("/identity/principals", new
        {
            username = platformUser,
            password = "Password123!",
            principalType = "User",
            principalScope = $"az:*:{tenantA}:*",
            name = "Orphan Platform",
            managedPolicyIds = new[] { RealIamPrincipalApiFactory.TeacherAccessPolicyId, RealIamPrincipalApiFactory.SuperAdminAccessPolicyId }
        });
        platformResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 3. Valid managed policy + out-of-scope inline policy -> 403, no principal created
        var inlineScopeUser = "orphan-scope-" + Guid.NewGuid().ToString("N")[..6];
        var inlineScopeResp = await adminAClient.PostAsJsonAsync("/identity/principals", new
        {
            username = inlineScopeUser,
            password = "Password123!",
            principalType = "User",
            principalScope = $"az:*:{tenantA}:*",
            name = "Orphan Scope",
            managedPolicyIds = new[] { RealIamPrincipalApiFactory.TeacherAccessPolicyId },
            inlinePolicies = new[]
            {
                new
                {
                    name = "BadScope",
                    statements = new[]
                    {
                        new
                        {
                            sid = "Escalate",
                            effect = true,
                            actions = new[] { "courses:View" },
                            resources = new[] { "az:*:*:*" }
                        }
                    }
                }
            }
        });
        inlineScopeResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 4. Valid managed policy + platform-scoped action in inline policy -> 403, no principal created
        var inlineActionUser = "orphan-action-" + Guid.NewGuid().ToString("N")[..6];
        var inlineActionResp = await adminAClient.PostAsJsonAsync("/identity/principals", new
        {
            username = inlineActionUser,
            password = "Password123!",
            principalType = "User",
            principalScope = $"az:*:{tenantA}:*",
            name = "Orphan Action",
            managedPolicyIds = new[] { RealIamPrincipalApiFactory.TeacherAccessPolicyId },
            inlinePolicies = new[]
            {
                new
                {
                    name = "BadAction",
                    statements = new[]
                    {
                        new
                        {
                            sid = "PlatformAction",
                            effect = true,
                            actions = new[] { "identity:ManagePolicies" },
                            resources = new[] { $"az:*:{tenantA}:*" }
                        }
                    }
                }
            }
        });
        inlineActionResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Confirm zero orphaned principals exist in DB
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext>();
        var usernames = new[] { missingUser, platformUser, inlineScopeUser, inlineActionUser };
        (await db.Principals.AnyAsync(p => p.TenantId == tenantA && usernames.Contains(p.Username))).Should().BeFalse();
    }
}
