using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain.Catalog;
using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Settings;
using AlphaZero.Modules.Payments.Infrastructure.Providers;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace Payments.UnitTests.Application;

public sealed class CheckoutApplicationTests
{
    [Fact]
    public async Task Available_methods_fail_closed_when_Courses_cannot_answer()
    {
        var fixture = new CheckoutFixture();
        var handler = new GetAvailableCheckoutMethodsHandler(fixture.Repository,
            new StubPayableEligibilityChecker(Error.Conflict("Checkout.EnrollmentCheckUnavailable", "Unavailable")));

        var result = await handler.Handle(fixture.Query, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Checkout.EnrollmentCheckUnavailable");
    }

    [Fact]
    public async Task Available_methods_reject_active_enrollment_and_return_compatible_route_otherwise()
    {
        var fixture = new CheckoutFixture();
        var enrolled = await new GetAvailableCheckoutMethodsHandler(fixture.Repository,
                new StubPayableEligibilityChecker(true))
            .Handle(fixture.Query, CancellationToken.None);
        var eligible = await new GetAvailableCheckoutMethodsHandler(fixture.Repository,
                new StubPayableEligibilityChecker(false))
            .Handle(fixture.Query, CancellationToken.None);

        enrolled.FirstError.Code.Should().Be("Checkout.AlreadyEnrolled");
        eligible.Value.Methods.Should().ContainSingle()
            .Which.ProviderCurrencyRouteId.Should().Be(fixture.RouteId);
        eligible.Value.HasActiveEntitlement.Should().BeFalse();
    }

    [Fact]
    public async Task Available_methods_fail_closed_for_unknown_item_type_without_calling_eligibility_checker()
    {
        var fixture = new CheckoutFixture(itemType: "UnregisteredItem");
        var checker = new StubPayableEligibilityChecker(false);
        var handler = new GetAvailableCheckoutMethodsHandler(fixture.Repository, checker);

        var result = await handler.Handle(fixture.Query, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Checkout.UnsupportedItemType");
        checker.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task Available_methods_exclude_test_provider_routes_when_allow_test_providers_is_false()
    {
        var fixture = new CheckoutFixture();
        var handler = new GetAvailableCheckoutMethodsHandler(
            fixture.Repository,
            new StubPayableEligibilityChecker(false),
            new CheckoutEnvironmentOptions { AllowTestProviders = false });

        var result = await handler.Handle(fixture.Query, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Checkout.NoCompatibleRoute");
    }

    [Fact]
    public async Task Create_checkout_session_fails_before_creating_intent_when_checkout_capability_is_missing()
    {
        var fixture = new CheckoutFixture(providerName: "sham-cash", currency: "SYP");
        await using var sp = fixture.BuildServiceProvider(checkoutProvider: null);
        var sender = sp.GetRequiredService<ISender>();

        var result = await sender.Send(new CreateCheckoutSession(
            fixture.Product.TenantId,
            fixture.Query.UserId,
            fixture.Product.Id,
            fixture.Price.Id,
            fixture.RouteId));

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Payments.ProviderCapabilityUnavailable");
        fixture.Repository.Sessions.Should().BeEmpty();
    }

    [Fact]
    public async Task Create_checkout_session_returns_transient_hosted_result_and_stamps_external_id()
    {
        var fixture = new CheckoutFixture(providerName: "sham-cash", currency: "SYP");
        var expiresAt = fixture.Clock.Now.AddMinutes(30);
        var fakeProvider = new FakeCheckoutProvider("sham-cash", (req, _) =>
            new HostedCheckoutResult(
                $"inv-{req.CheckoutSessionId:N}",
                $"https://shamcash.example/pay/{req.CheckoutSessionId:N}",
                expiresAt,
                new ProviderCheckoutMetadata("AZ1-ABCDEFGHJK", "wallet-123", "AlphaZero Academy")));

        await using var sp = fixture.BuildServiceProvider(fakeProvider);
        var sender = sp.GetRequiredService<ISender>();

        var result = await sender.Send(new CreateCheckoutSession(
            fixture.Product.TenantId,
            fixture.Query.UserId,
            fixture.Product.Id,
            fixture.Price.Id,
            fixture.RouteId));

        result.IsError.Should().BeFalse();
        result.Value.Session.Status.Should().Be(nameof(CheckoutSessionStatus.Pending));
        result.Value.Session.ExternalCheckoutId.Should().Be($"inv-{result.Value.Session.Id:N}");
        result.Value.Hosted.HostedUrl.Should().Be($"https://shamcash.example/pay/{result.Value.Session.Id:N}");
        result.Value.Hosted.ExpiresAt.Should().Be(expiresAt);
        result.Value.Hosted.Metadata.PaymentNote.Should().Be("AZ1-ABCDEFGHJK");
        result.Value.Hosted.Metadata.ReceiverAddress.Should().Be("wallet-123");
        result.Value.Hosted.Metadata.ReceiverName.Should().Be("AlphaZero Academy");

        fakeProvider.Requests.Should().ContainSingle();
        var capturedReq = fakeProvider.Requests[0];
        capturedReq.ProviderAccountId.Should().Be(fixture.ProviderAccount.Id);
        capturedReq.CredentialSecretName.Should().Be("credential");
        capturedReq.LockedPrice.Should().Be(fixture.Price.Amount);
        capturedReq.ProductTitle.Should().Be("Plan");
    }

    [Fact]
    public async Task Create_checkout_session_rolls_forward_expired_at_provider_pending_session_once()
    {
        var fixture = new CheckoutFixture(providerName: "sham-cash", currency: "SYP");
        var staleSession = CheckoutSession.Create(
            Guid.NewGuid(),
            fixture.Product.TenantId,
            fixture.Query.UserId,
            fixture.Product.Id,
            fixture.Price.Id,
            fixture.RouteId,
            fixture.Clock.Now.AddMinutes(-35)).Value;
        staleSession.StampProviderSession("inv-stale");
        fixture.Repository.Sessions.Add(staleSession);

        var calls = 0;
        var fakeProvider = new FakeCheckoutProvider("sham-cash", (req, _) =>
        {
            calls++;
            if (calls == 1)
            {
                return new HostedCheckoutResult(
                    "inv-stale",
                    "https://shamcash.example/pay/stale",
                    fixture.Clock.Now.AddMinutes(-5),
                    new ProviderCheckoutMetadata("AZ1-STALE", "wallet-123", "AlphaZero Academy"),
                    IsExpiredAtProvider: true);
            }

            return new HostedCheckoutResult(
                $"inv-fresh-{req.CheckoutSessionId:N}",
                $"https://shamcash.example/pay/{req.CheckoutSessionId:N}",
                fixture.Clock.Now.AddMinutes(30),
                new ProviderCheckoutMetadata("AZ1-FRESH", "wallet-123", "AlphaZero Academy"),
                IsExpiredAtProvider: false);
        });

        await using var sp = fixture.BuildServiceProvider(fakeProvider);
        var sender = sp.GetRequiredService<ISender>();

        var result = await sender.Send(new CreateCheckoutSession(
            fixture.Product.TenantId,
            fixture.Query.UserId,
            fixture.Product.Id,
            fixture.Price.Id,
            fixture.RouteId));

        result.IsError.Should().BeFalse();
        staleSession.Status.Should().Be(CheckoutSessionStatus.Expired);
        result.Value.Session.Id.Should().NotBe(staleSession.Id);
        result.Value.Session.Status.Should().Be(nameof(CheckoutSessionStatus.Pending));
        result.Value.Session.ExternalCheckoutId.Should().StartWith("inv-fresh-");
        result.Value.Hosted.Metadata.PaymentNote.Should().Be("AZ1-FRESH");
        fixture.Repository.Sessions.Should().HaveCount(2);
    }

    [Fact]
    public async Task Create_checkout_session_retains_pending_intent_when_provider_call_fails()
    {
        var fixture = new CheckoutFixture(providerName: "sham-cash", currency: "SYP");
        var fakeProvider = new FakeCheckoutProvider("sham-cash", (_, _) =>
            Error.Conflict("ShamCash.Timeout", "Upstream timeout"));

        await using var sp = fixture.BuildServiceProvider(fakeProvider);
        var sender = sp.GetRequiredService<ISender>();

        var result = await sender.Send(new CreateCheckoutSession(
            fixture.Product.TenantId,
            fixture.Query.UserId,
            fixture.Product.Id,
            fixture.Price.Id,
            fixture.RouteId));

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("ShamCash.Timeout");
        fixture.Repository.Sessions.Should().ContainSingle();
        var pending = fixture.Repository.Sessions[0];
        pending.Status.Should().Be(CheckoutSessionStatus.Pending);
        pending.ExternalCheckoutId.Should().BeNull();
    }

    private sealed class CheckoutFixture
    {
        public CheckoutFixture(string providerName = "stripe", string currency = "USD", string itemType = "CoursePlan")
        {
            var now = DateTime.UtcNow;
            Clock = new FakeClock(now);
            Product = AlphaZero.Modules.Payments.Domain.Catalog.Product.Create(Guid.NewGuid(), Guid.NewGuid(),
                itemType, Guid.NewGuid(), Guid.NewGuid(), "az:course:tenant:courses/course/id/plan/id", "Plan",
                SourceAvailability.Available, 1, now).Value;
            Price = AlphaZero.Modules.Payments.Domain.Catalog.Price.Create(Guid.NewGuid(), Product.TenantId,
                Product.Id, Money.Create(20m, currency).Value, Guid.NewGuid(), now).Value;
            Settings = AcademyPaymentSettings.CreatePolicy(Guid.NewGuid(), Product.TenantId, true, .25m, null,
                Guid.NewGuid(), now).Value;
            ProviderAccount = ProviderConfiguration.ConfigureAccount(Guid.NewGuid(), ProviderName.Create(providerName).Value,
                ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active, "credential", "webhook", now).Value;
            RouteId = Guid.NewGuid();
            var isStripe = string.Equals(providerName, "stripe", StringComparison.Ordinal);
            ProviderAccount.ConfigureCurrencyRoute(
                RouteId,
                currency,
                currency,
                isStripe ? PresentmentMode.Adaptive : PresentmentMode.Exact,
                true,
                shortHoldDays: isStripe ? (short)14 : (short)0,
                reserveRate: isStripe ? 0.10m : 0m,
                disputeHoldDays: isStripe ? (short)120 : (short)0,
                false,
                true,
                now);
            Repository = new StubCheckoutRepository(Product, Price, Settings, [ProviderAccount]);
            Query = new GetAvailableCheckoutMethods(Product.TenantId, Guid.NewGuid(), Product.Id, Price.Id);
        }

        public FakeClock Clock { get; }
        public Product Product { get; }
        public Price Price { get; }
        public AcademyPaymentSettings Settings { get; }
        public ProviderConfiguration ProviderAccount { get; }
        public Guid RouteId { get; }
        public StubCheckoutRepository Repository { get; }
        public GetAvailableCheckoutMethods Query { get; }

        public ServiceProvider BuildServiceProvider(ICheckoutProvider? checkoutProvider)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IClock>(Clock);
            services.AddSingleton<ICheckoutRepository>(Repository);
            services.AddSingleton<ICheckoutSessionLifecycleRepository>(Repository);
            services.AddSingleton<IPayableEligibilityChecker>(new StubPayableEligibilityChecker(false));
            if (checkoutProvider is not null)
                services.AddSingleton(checkoutProvider);
            services.AddScoped<IProviderCapabilityRegistry, ProviderCapabilityRegistry>();
            services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(IPaymentsModule).Assembly));
            return services.BuildServiceProvider();
        }
    }

    private sealed class FakeClock(DateTime now) : IClock
    {
        public DateTime Now { get; set; } = now;
    }

    private sealed class FakeCheckoutProvider(
        string providerName,
        Func<HostedCheckoutRequest, CancellationToken, ErrorOr<HostedCheckoutResult>> handler) : ICheckoutProvider
    {
        public List<HostedCheckoutRequest> Requests { get; } = [];
        public string ProviderName => providerName;

        public bool SupportsCurrencyRoute(string integrationCurrency, string settlementCurrency, PresentmentMode presentmentMode) =>
            presentmentMode == PresentmentMode.Exact;

        public Task<ErrorOr<HostedCheckoutResult>> CreateHostedCheckoutAsync(HostedCheckoutRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(handler(request, cancellationToken));
        }
    }

    private sealed class StubPayableEligibilityChecker(ErrorOr<bool> result) : IPayableEligibilityChecker
    {
        public int CallCount { get; private set; }

        public Task<ErrorOr<bool>> HasActiveEntitlementAsync(Guid tenantId, Guid userId, string itemType,
            string targetResourceArn, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(result);
        }
    }

    private sealed class StubCheckoutRepository(Product product, Price price, AcademyPaymentSettings settings,
        IReadOnlyList<ProviderConfiguration> providers) : ICheckoutRepository, ICheckoutSessionLifecycleRepository
    {
        public List<CheckoutSession> Sessions { get; } = [];

        public Task<Product?> GetProductAsync(Guid tenantId, Guid productId, CancellationToken cancellationToken) =>
            Task.FromResult<Product?>(product);

        public Task<Price?> GetActivePriceAsync(Guid tenantId, Guid productId, Guid priceId,
            CancellationToken cancellationToken) => Task.FromResult<Price?>(price);

        public Task<AcademyPaymentSettings?> GetSettingsAsync(Guid tenantId,
            CancellationToken cancellationToken) => Task.FromResult<AcademyPaymentSettings?>(settings);

        public Task<IReadOnlyList<ProviderConfiguration>> GetProviderConfigurationsAsync(
            CancellationToken cancellationToken) => Task.FromResult(providers);

        public Task<CheckoutSession?> GetPendingSessionAsync(Guid userId, Guid productId,
            CancellationToken cancellationToken) =>
            Task.FromResult(Sessions.SingleOrDefault(s =>
                s.UserId == userId && s.ProductId == productId && s.Status == CheckoutSessionStatus.Pending));

        public Task AddSessionAsync(CheckoutSession session, CancellationToken cancellationToken)
        {
            Sessions.Add(session);
            return Task.CompletedTask;
        }

        public Task UpdateSessionAsync(CheckoutSession session, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<CheckoutSession?> GetSessionAsync(Guid sessionId, CancellationToken cancellationToken) =>
            Task.FromResult(Sessions.SingleOrDefault(s => s.Id == sessionId));

        public Task UpdateAsync(CheckoutSession session, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
