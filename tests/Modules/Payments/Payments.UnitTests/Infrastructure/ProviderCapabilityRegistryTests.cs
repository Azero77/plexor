using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Infrastructure.Providers;
using ErrorOr;
using FluentAssertions;

namespace Payments.UnitTests.Infrastructure;

public sealed class ProviderCapabilityRegistryTests
{
    [Fact]
    public void Resolves_registered_capabilities_by_immutable_provider_name_and_fails_closed_when_missing()
    {
        var shamCash = ProviderName.Create("sham-cash").Value;
        var stripe = ProviderName.Create("stripe").Value;

        var checkout = new StubCheckoutProvider("sham-cash", supportsSypExact: true);
        var normalizer = new StubNormalizer("sham-cash");
        var reconciler = new StubReconciler("sham-cash");
        var refund = new StubRefundProvider("stripe");

        var registry = new ProviderCapabilityRegistry(
            [checkout],
            [normalizer],
            [reconciler],
            [refund]);

        registry.IsProviderRegistered("sham-cash").Should().BeTrue();
        registry.IsProviderRegistered("stripe").Should().BeTrue();
        registry.IsProviderRegistered("unknown").Should().BeFalse();

        registry.ResolveCheckoutProvider(shamCash).Value.Should().BeSameAs(checkout);
        registry.ResolveEventNormalizer(shamCash).Value.Should().BeSameAs(normalizer);
        registry.ResolveReconciler(shamCash).Value.Should().BeSameAs(reconciler);
        registry.ResolveRefundProvider(stripe).Value.Should().BeSameAs(refund);

        var missingRefund = registry.ResolveRefundProvider(shamCash);
        missingRefund.IsError.Should().BeTrue();
        missingRefund.FirstError.Code.Should().Be("Payments.ProviderCapabilityUnavailable");

        var missingCheckout = registry.ResolveCheckoutProvider(stripe);
        missingCheckout.IsError.Should().BeTrue();
        missingCheckout.FirstError.Code.Should().Be("Payments.ProviderCapabilityUnavailable");

        registry.SupportsCurrencyRoute(shamCash, "SYP", "SYP", PresentmentMode.Exact).Should().BeTrue();
        registry.SupportsCurrencyRoute(shamCash, "EUR", "EUR", PresentmentMode.Exact).Should().BeFalse();
        registry.SupportsCurrencyRoute(shamCash, "SYP", "SYP", PresentmentMode.Adaptive).Should().BeFalse();
        registry.SupportsCurrencyRoute(stripe, "USD", "USD", PresentmentMode.Exact).Should().BeFalse();
    }

    private sealed class StubCheckoutProvider(string providerName, bool supportsSypExact) : ICheckoutProvider
    {
        public string ProviderName => providerName;

        public bool SupportsCurrencyRoute(string integrationCurrency, string settlementCurrency, PresentmentMode presentmentMode) =>
            supportsSypExact && integrationCurrency == "SYP" && settlementCurrency == "SYP" && presentmentMode == PresentmentMode.Exact;

        public Task<ErrorOr<HostedCheckoutResult>> CreateHostedCheckoutAsync(HostedCheckoutRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult<ErrorOr<HostedCheckoutResult>>(new HostedCheckoutResult(
                "ext-1",
                "https://checkout.example/ext-1",
                DateTime.UtcNow.AddMinutes(30),
                new ProviderCheckoutMetadata("AZ1-NOTE", "addr", "Academy")));
    }

    private sealed class StubNormalizer(string providerName) : IProviderEventNormalizer
    {
        public string ProviderName => providerName;

        public Task<ErrorOr<VerifiedProviderWebhook>> VerifyAsync(IReadOnlyDictionary<string, string> headers,
            ReadOnlyMemory<byte> rawBody, string? callbackEventType, CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>> NormalizeAsync(StoredProviderWebhook webhook,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();
    }

    private sealed class StubReconciler(string providerName) : IProviderReconciler
    {
        public string ProviderName => providerName;

        public Task<ErrorOr<ProviderReconciliationOutcome>> ReconcileAsync(
            Guid providerAccountId,
            AlphaZero.Modules.Payments.Domain.Reconciliation.ReconciliationRunKind kind,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();
    }

    private sealed class StubRefundProvider(string providerName) : IRefundProvider
    {
        public string ProviderName => providerName;

        public Task<ErrorOr<ProviderRefundResult>> CreateRefundAsync(
            ProviderRefundRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult<ErrorOr<ProviderRefundResult>>(new ProviderRefundResult($"re_{request.RefundId:N}"));
    }
}
