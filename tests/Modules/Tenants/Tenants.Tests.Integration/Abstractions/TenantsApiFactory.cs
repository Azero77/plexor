using AlphaZero.API;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure.Tenats;
using Amazon;
using Amazon.Runtime;
using Amazon.SimpleSystemsManagement;
using ErrorOr;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;

namespace AlphaZero.Modules.Tenants.Tests.Integration.Abstractions;

[CollectionDefinition("TenantsApi")]
public sealed class TenantsApiCollection : ICollectionFixture<TenantsApiFactory>;

public class TenantsApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public TenantsApiFactory()
    {
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
        Environment.SetEnvironmentVariable("Testing:BypassIAM", "true");
    }

    protected virtual bool OwnsDatabase => true;

    public string DbConnectionString => _dbContainer.GetConnectionString();

    private readonly PostgreSqlContainer _dbContainer = new PostgreSqlBuilder()
        .WithImage("postgres:16.1-alpine3.19")
        .WithDatabase("alphazero_tenants_api_test")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private readonly string _busBaseAddress = $"loopback://alphazero-tenants-{Guid.NewGuid():N}/";

    public async Task InitializeAsync()
    {
        if (!OwnsDatabase)
            return;

        await _dbContainer.StartAsync();
        Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", _dbContainer.GetConnectionString());
        Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", _dbContainer.GetConnectionString());
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("MassTransit:BaseAddress", _busBaseAddress);
        builder.UseSetting("Analytics:RefreshIntervalSeconds", "3600");

        builder.ConfigureTestServices(services =>
        {
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = "TestScheme";
                options.DefaultChallengeScheme = "TestScheme";
            }).AddScheme<AuthenticationSchemeOptions, TenantsTestAuthHandler>("TestScheme", _ => { });

            services.AddAuthorizationBuilder()
                .SetDefaultPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder("TestScheme")
                    .RequireAuthenticatedUser()
                    .Build());

            services.RemoveAll<ITenantProvider>();
            services.AddHttpContextAccessor();
            services.AddScoped<TenantsTestTenantProvider>();
            services.AddScoped<HttpTenantProvider>();
            services.AddScoped<ITenantProvider>(sp =>
            {
                var httpContext = sp.GetRequiredService<IHttpContextAccessor>().HttpContext;
                return httpContext?.Request.Headers.ContainsKey("X-Test-Anonymous") == true
                    ? sp.GetRequiredService<HttpTenantProvider>()
                    : sp.GetRequiredService<TenantsTestTenantProvider>();
            });

            if (Environment.GetEnvironmentVariable("Testing:BypassIAM") == "true")
            {
                services.RemoveAll<IPolicyEvaluatorService>();
                services.AddScoped<IPolicyEvaluatorService, BypassPolicyEvaluatorService>();
            }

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
        });
    }

    public new async Task DisposeAsync()
    {
        if (OwnsDatabase)
            await _dbContainer.DisposeAsync();
        await base.DisposeAsync();
    }
}

public sealed class TenantsTestTenantProvider(
    IHttpContextAccessor httpContextAccessor,
    IAmbientTenantContext ambientTenant) : ITenantProvider
{
    public Guid? GetTenant()
    {
        var context = httpContextAccessor.HttpContext;
        var tidClaim = context?.User?.FindFirst("tid")?.Value;
        if (Guid.TryParse(tidClaim, out var claimTenantId) && claimTenantId != Guid.Empty)
            return claimTenantId;

        if (context != null && context.Request.Headers.TryGetValue("X-TenantId", out var tenantIdStr)
            && Guid.TryParse(tenantIdStr, out var headerTenantId) && headerTenantId != Guid.Empty)
        {
            return headerTenantId;
        }

        return ambientTenant.TenantId;
    }
}

public sealed class BypassPolicyEvaluatorService : IPolicyEvaluatorService
{
    public Task<ErrorOr<Success>> Authorize(AuthorizationContext context) =>
        Task.FromResult<ErrorOr<Success>>(Result.Success);
}
