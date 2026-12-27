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
        foreach (var badScope in new[] { "az:*:*:*", $"az:*:{tenantB}:*", "az:platform:global:root" })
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
}
