using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Settings;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Migrations;
using AlphaZero.Modules.Payments.Infrastructure.Providers;
using AlphaZero.Shared.Authorization;
using Autofac;
using ErrorOr;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Payments.UnitTests.Infrastructure;

public sealed class PaymentsStartupValidationTests
{
    [Fact]
    public async Task Startup_validation_aborts_when_enabled_provider_lacks_registered_adapter()
    {
        var handler = new ValidateEnabledPaymentProvidersHandler(
            new StubConfigRepo(["sham-cash", "stripe"]),
            new ProviderCapabilityRegistry(
                [new StubCheckout("sham-cash")],
                [],
                [],
                []));

        var service = new PaymentsStartupValidationHostedService(
            new StubPaymentsModule(handler),
            NullLogger<PaymentsStartupValidationHostedService>.Instance);

        var act = () => service.StartAsync(CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*stripe*");
    }

    [Fact]
    public async Task Startup_validation_succeeds_when_all_enabled_providers_have_registered_adapters()
    {
        var handler = new ValidateEnabledPaymentProvidersHandler(
            new StubConfigRepo(["sham-cash"]),
            new ProviderCapabilityRegistry(
                [new StubCheckout("sham-cash")],
                [],
                [],
                []));

        var service = new PaymentsStartupValidationHostedService(
            new StubPaymentsModule(handler),
            NullLogger<PaymentsStartupValidationHostedService>.Instance);

        await service.StartAsync(CancellationToken.None);
    }

    [Fact]
    public void ParseEnabledProviders_normalizes_trims_deduplicates_and_ignores_blanks()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Payments:EnabledProviders:0"] = "  Sham-Cash ",
                ["Payments:EnabledProviders:1"] = "",
                ["Payments:EnabledProviders:2"] = "   ",
                ["Payments:EnabledProviders:3"] = "sham-cash",
                ["Payments:EnabledProviders:4"] = "STRIPE",
                ["Payments:EnabledProviders:5"] = " stripe "
            })
            .Build();

        var parsed = PaymentsSqlMigrationRunner.ParseEnabledProviders(configuration);

        parsed.Should().Equal("sham-cash", "stripe");
    }

    private sealed class StubCheckout(string providerName) : ICheckoutProvider
    {
        public string ProviderName => providerName;
        public bool SupportsCurrencyRoute(string integrationCurrency, string settlementCurrency, PresentmentMode presentmentMode) => true;
        public Task<ErrorOr<HostedCheckoutResult>> CreateHostedCheckoutAsync(HostedCheckoutRequest request, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
    }

    private sealed class StubPaymentsModule(ValidateEnabledPaymentProvidersHandler handler) : IPaymentsModule
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            request is ValidateEnabledPaymentProviders cmd
                ? (Task<TResponse>)(object)handler.Handle(cmd, cancellationToken)
                : throw new NotSupportedException();

        public Task<TResponse> Send<TRequest, TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) where TRequest : IRequest<TResponse> => throw new NotImplementedException();
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, AuthorizationContext? callerContext, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task Send(IRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task Send(IRequest request, AuthorizationContext? callerContext, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public void RegisterPrivate(IServiceCollection services, ContainerBuilder builder) => throw new NotImplementedException();
        public void RegisterGlobal(IServiceCollection services) => throw new NotImplementedException();
        public void Initialize(ILifetimeScope scope) => throw new NotImplementedException();
        public void ConfigureModuleBus(MassTransit.IBusRegistrationConfigurator configuration) => throw new NotImplementedException();
        public Microsoft.Extensions.Configuration.IConfiguration? Configuration { get; set; }
        public ILifetimeScope CreateScope() => throw new NotImplementedException();
        public T Resolve<T>() where T : notnull => throw new NotImplementedException();
    }

    private sealed class StubConfigRepo(IReadOnlyList<string> enabledProviders) : IPaymentConfigurationRepository
    {
        public Task<IReadOnlyList<string>> GetEnabledProviderNamesAsync(CancellationToken cancellationToken) =>
            Task.FromResult(enabledProviders);
        public Task<AcademyPaymentSettings?> GetSettingsAsync(Guid tenantId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task AddSettingsAsync(AcademyPaymentSettings settings, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task UpdateSettingsAsync(AcademyPaymentSettings settings, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task EnsureAcademyPayableAccountsAsync(Guid tenantId, DateTime now, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<bool> ProviderExistsAsync(ProviderName provider, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<ProviderConfiguration?> GetProviderConfigurationAsync(Guid providerAccountId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task AddProviderConfigurationAsync(ProviderConfiguration configuration, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task UpdateProviderConfigurationAsync(ProviderConfiguration configuration, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task EnsureStructuralLedgerAccountsAsync(Guid providerAccountId, ProviderName provider, string currency, DateTime now, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<Guid> AddAuditAsync(Guid? tenantId, Guid aggregateId, string action, string payloadJson, DateTime occurredAt, CancellationToken cancellationToken) => throw new NotImplementedException();
    }
}
