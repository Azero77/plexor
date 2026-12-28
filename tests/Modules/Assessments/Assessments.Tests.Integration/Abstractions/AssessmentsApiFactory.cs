using System.Security.Claims;
using System.Text.Encodings.Web;
using AlphaZero.API;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure.Tenats;
using Amazon;
using Amazon.Runtime;
using Amazon.SimpleSystemsManagement;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Testcontainers.PostgreSql;

namespace AlphaZero.Modules.Assessments.Tests.Integration.Abstractions;

[CollectionDefinition("AssessmentsApi")]
public sealed class AssessmentsApiCollection : ICollectionFixture<AssessmentsApiFactory>;

public class AssessmentsApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public AssessmentsApiFactory()
    {
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
        Environment.SetEnvironmentVariable("Testing:BypassIAM", "false");
    }

    public string DbConnectionString => _dbContainer.GetConnectionString();

    private readonly PostgreSqlContainer _dbContainer = new PostgreSqlBuilder()
        .WithImage("postgres:16.1-alpine3.19")
        .WithDatabase("alphazero_assessments_api_test")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private readonly string _busBaseAddress = $"loopback://alphazero-assessments-{Guid.NewGuid():N}/";

    public async Task InitializeAsync()
    {
        await _dbContainer.StartAsync();
        Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", _dbContainer.GetConnectionString());
        Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", _dbContainer.GetConnectionString());
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("Testing:BypassIAM", "false");
        builder.UseSetting("MassTransit:BaseAddress", _busBaseAddress);
        builder.UseSetting("Analytics:RefreshIntervalSeconds", "3600");

        builder.ConfigureTestServices(services =>
        {
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = "TestScheme";
                options.DefaultChallengeScheme = "TestScheme";
            }).AddScheme<AuthenticationSchemeOptions, AssessmentsTestAuthHandler>("TestScheme", _ => { });

            services.AddAuthorizationBuilder()
                .SetDefaultPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder("TestScheme")
                    .RequireAuthenticatedUser()
                    .Build());

            services.RemoveAll<IAmazonSimpleSystemsManagement>();
            services.AddSingleton<IAmazonSimpleSystemsManagement>(_ =>
                new AmazonSimpleSystemsManagementClient(
                    new AnonymousAWSCredentials(),
                    new AmazonSimpleSystemsManagementConfig
                    {
                        RegionEndpoint = RegionEndpoint.USEast1
                    }));

            services.AddSingleton(new Aspire.Shared.AWSResources
            {
                VideoProgressQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue" },
                VideoFailedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-failed" },
                VideoPublishedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-pub" },
                DocumentUploadedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-doc" },
                DocumentProcessingCompletedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-doc-completed" },
                DocumentProcessingFailedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-doc-failed" }
            });

            services.AddSingleton(new AlphaZero.Shared.Infrastructure.Messaging.MassTransitHostSettings
            {
                BaseAddress = _busBaseAddress
            });

            services.AddScoped<MassTransit.IPublishEndpoint>(sp => sp.GetRequiredService<MassTransit.IBus>());
            services.AddSingleton<AlphaZero.Shared.Authorization.ITenantLifecycleGuard, AllowAllTenantLifecycleGuard>();
        });
    }

    public new async Task DisposeAsync()
    {
        await _dbContainer.DisposeAsync();
        await base.DisposeAsync();
    }
}

public sealed class AllowAllTenantLifecycleGuard : AlphaZero.Shared.Authorization.ITenantLifecycleGuard
{
    public Task<ErrorOr.ErrorOr<ErrorOr.Success>> EnsureActiveAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
        Task.FromResult<ErrorOr.ErrorOr<ErrorOr.Success>>(ErrorOr.Result.Success);
}

public sealed class AssessmentsTestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Context.Request.Headers.ContainsKey("X-Test-Anonymous"))
            return Task.FromResult(AuthenticateResult.NoResult());

        var userId = Context.Request.Headers.TryGetValue("X-Test-User-Id", out var pinnedUserId)
            ? pinnedUserId.ToString()
            : Guid.NewGuid().ToString();

        var authMethod = Context.Request.Headers.TryGetValue("X-Test-Auth-Method", out var methodHeader)
            ? methodHeader.ToString()
            : "Principal";

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new("sub", userId),
            new("name", "Assessments Test User"),
            new("auth_method", authMethod),
            new("sid", Guid.NewGuid().ToString())
        };

        if (!string.Equals(authMethod, "Principal", StringComparison.OrdinalIgnoreCase))
            claims.Add(new Claim(CustomClaimTypes.IdentityId, "test-identity"));

        if (Context.Request.Headers.TryGetValue("X-Test-Tenant-Id", out var pinnedTenantId)
            && !string.IsNullOrWhiteSpace(pinnedTenantId))
        {
            claims.Add(new Claim("tid", pinnedTenantId.ToString()));
        }

        var identity = new ClaimsIdentity(claims, "TestScheme");
        var principal = new ClaimsPrincipal(identity);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, "TestScheme")));
    }
}
