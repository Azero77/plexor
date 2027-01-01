using AlphaZero.API;
using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;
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
using Xunit;

namespace Payments.Tests.Integration.Abstractions;

[CollectionDefinition("PaymentsApi")]
public sealed class PaymentsApiCollection : ICollectionFixture<PaymentsApiFactory>;

public class PaymentsApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string ConfiguredShamCashSecretName = "shamcash/test/api-key";
    public const string ConfiguredShamCashSecretValue = "test-shamcash-secret-value";

    public PaymentsApiFactory()
    {
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
        Environment.SetEnvironmentVariable("Testing:BypassIAM", "true");
    }

    public string DbConnectionString => _dbContainer.GetConnectionString();
    public FakeShamCashCheckoutProvider ShamCashCheckoutProvider { get; } = new();

    private readonly PostgreSqlContainer _dbContainer = new PostgreSqlBuilder()
        .WithImage("postgres:16.1-alpine3.19")
        .WithDatabase("alphazero_payments_api_test")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private readonly string _busBaseAddress = $"loopback://alphazero-payments-{Guid.NewGuid():N}/";

    protected virtual bool OwnsDatabase => true;
    protected virtual bool RegisterFakeShamCashCheckout => true;

    public virtual async Task InitializeAsync()
    {
        if (OwnsDatabase)
        {
            await _dbContainer.StartAsync();
            Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", _dbContainer.GetConnectionString());
            Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", _dbContainer.GetConnectionString());
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("MassTransit:BaseAddress", _busBaseAddress);
        builder.UseSetting("Analytics:RefreshIntervalSeconds", "3600");
        builder.UseSetting($"Payments:Secrets:{ConfiguredShamCashSecretName}", ConfiguredShamCashSecretValue);
        builder.UseSetting("Payments:Secrets:shamcash/test/webhook-key", "test-shamcash-webhook");
        builder.UseSetting("Payments:Stripe:SuccessUrl", "https://localhost/payments/success?session_id={CHECKOUT_SESSION_ID}");
        builder.UseSetting("Payments:Stripe:CancelUrl", "https://localhost/payments/cancel");

        builder.ConfigureTestServices(services =>
        {
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = "TestScheme";
                options.DefaultChallengeScheme = "TestScheme";
            }).AddScheme<AuthenticationSchemeOptions, PaymentsTestAuthHandler>("TestScheme", _ => { });

            services.AddAuthorizationBuilder()
                .SetDefaultPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder("TestScheme")
                    .RequireAuthenticatedUser()
                    .Build());

            services.RemoveAll<ITenantProvider>();
            services.AddHttpContextAccessor();
            services.AddScoped<PaymentsTestTenantProvider>();
            services.AddScoped<HttpTenantProvider>();
            services.AddScoped<ITenantProvider>(sp =>
            {
                var httpContext = sp.GetRequiredService<IHttpContextAccessor>().HttpContext;
                return httpContext?.Request.Headers.ContainsKey("X-Test-Anonymous") == true
                    ? sp.GetRequiredService<HttpTenantProvider>()
                    : sp.GetRequiredService<PaymentsTestTenantProvider>();
            });

            if (Environment.GetEnvironmentVariable("Testing:BypassIAM") == "true")
            {
                services.RemoveAll<IPolicyEvaluatorService>();
                services.AddScoped<IPolicyEvaluatorService, BypassPolicyEvaluatorService>();
            }

            // Non-Tenants integration tests use synthetic TenantIds without seeding Tenants rows.
            services.RemoveAll<ITenantLifecycleGuard>();
            services.AddSingleton<ITenantLifecycleGuard, AllowAllTenantLifecycleGuard>();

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

            // Ensure non-outbox modules (e.g., Courses) publish to the in-memory IBus rather than SQS in tests;
            // PaymentsModule.RegisterPrivate still overrides IPublishEndpoint with its EF Outbox scoped provider.
            services.AddScoped<MassTransit.IPublishEndpoint>(sp => sp.GetRequiredService<MassTransit.IBus>());

            if (RegisterFakeShamCashCheckout)
            {
                var shamCashCheckoutDescriptors = services
                    .Where(descriptor => descriptor.ServiceType == typeof(ICheckoutProvider)
                        && descriptor.ImplementationType == typeof(ShamCashCheckoutProvider))
                    .ToArray();
                foreach (var descriptor in shamCashCheckoutDescriptors)
                    services.Remove(descriptor);

                services.AddScoped<ICheckoutProvider>(sp =>
                {
                    ShamCashCheckoutProvider.SecretResolver = sp.GetRequiredService<IPaymentSecretResolver>();
                    return ShamCashCheckoutProvider;
                });
            }
        });
    }

    public new virtual async Task DisposeAsync()
    {
        if (OwnsDatabase)
            await _dbContainer.DisposeAsync();
        await base.DisposeAsync();
    }
}

public sealed class FakeShamCashCheckoutProvider : ICheckoutProvider
{
    public List<HostedCheckoutRequest> Requests { get; } = [];
    public IPaymentSecretResolver? SecretResolver { get; set; }
    public Func<HostedCheckoutRequest, ErrorOr<HostedCheckoutResult>>? CustomHandler { get; set; }

    public string ProviderName => "sham-cash";

    public bool SupportsCurrencyRoute(
        string integrationCurrency,
        string settlementCurrency,
        PresentmentMode presentmentMode) =>
        presentmentMode == PresentmentMode.Exact
        && integrationCurrency == settlementCurrency
        && integrationCurrency is "SYP" or "USD";

    public async Task<ErrorOr<HostedCheckoutResult>> CreateHostedCheckoutAsync(
        HostedCheckoutRequest request,
        CancellationToken cancellationToken)
    {
        Requests.Add(request);

        if (SecretResolver is not null)
        {
            var secret = await SecretResolver.ResolveAsync(
                request.CredentialSecretName,
                cancellationToken: cancellationToken);
            if (secret.IsError)
                return secret.Errors;
        }

        if (CustomHandler is not null)
            return CustomHandler(request);

        return new HostedCheckoutResult(
            $"sc-inv-{request.CheckoutSessionId:N}",
            $"https://shamcash.example/pay/{request.CheckoutSessionId:N}",
            DateTime.UtcNow.AddMinutes(30),
            new ProviderCheckoutMetadata(
                $"AZ1-{request.CheckoutSessionId.ToString("N")[..10].ToUpperInvariant()}",
                request.ExternalAccountId,
                "AlphaZero Academy"));
    }
}

public sealed class PaymentsTestTenantProvider(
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

public sealed class AllowAllTenantLifecycleGuard : ITenantLifecycleGuard
{
    public Task<ErrorOr<Success>> EnsureActiveAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
        Task.FromResult<ErrorOr<Success>>(Result.Success);
}

public sealed class BypassPolicyEvaluatorService : IPolicyEvaluatorService
{
    public Task<ErrorOr<Success>> Authorize(AuthorizationContext context) =>
        Task.FromResult<ErrorOr<Success>>(Result.Success);
}
