using System.Security.Cryptography;
using System.Text;
using AlphaZero.API;
using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Stripe;
using Stripe.Checkout;
using Xunit;
using Xunit.Abstractions;

namespace Payments.Tests.Integration;

/// <summary>
/// Live Stripe Test-Mode smoke test (payments-slice-4-stripe.md &amp; ticket 04).
/// Loads credentials from AlphaZero.API UserSecretsId at discovery time with env-var fallback,
/// reporting BLOCKED via xUnit Skip when absent. Never logs or asserts raw secret strings.
/// </summary>
[Trait("Category", "Sandbox")]
public sealed class StripeTestSmokeTests(ITestOutputHelper output)
{
    [StripeTestFact]
    public async Task Live_stripe_test_mode_smoke_verifies_checkout_capture_refund_signatures_and_balance()
    {
        var apiKey = StripeTestCredentials.GetApiKey()!;
        var webhookSecret = StripeTestCredentials.GetWebhookSecret()!;

        var opts = new StripeOptions
        {
            SuccessUrl = "https://app.alphazero.local/payments/success?session_id={CHECKOUT_SESSION_ID}",
            CancelUrl = "https://app.alphazero.local/payments/cancel",
            MaxNetworkRetries = 2
        };

        using var httpClient = new HttpClient();
        var clientFactory = new SimpleStripeClientFactory(httpClient, opts);
        var clock = new SystemClock();
        var secrets = new InMemorySecretResolver(apiKey, webhookSecret);
        var lookup = new SmokeLookup();

        // 1. Live CheckoutSession Create + Idempotency + Retrieve + Expire cleanup
        var checkoutProvider = new StripeCheckoutProvider(
            secrets, clientFactory, opts, NullLogger<StripeCheckoutProvider>.Instance);
        var checkoutSessionId = Guid.NewGuid();
        var req = new HostedCheckoutRequest(
            lookup.AccountId,
            "stripe",
            ProviderEnvironment.Test,
            "acct_smoke",
            "stripe/test/api-key",
            Guid.NewGuid(),
            checkoutSessionId,
            Money.Create(25.00m, "USD").Value,
            "USD",
            "USD",
            PresentmentMode.Adaptive,
            "AlphaZero Live Smoke Course",
            null,
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid());

        var created1 = await checkoutProvider.CreateHostedCheckoutAsync(req, CancellationToken.None);
        created1.IsError.Should().BeFalse($"live Stripe Checkout create should succeed: {string.Join(", ", created1.Errors.Select(e => e.Description))}");
        created1.Value.ExternalCheckoutId.Should().StartWith("cs_test_");
        created1.Value.HostedUrl.Should().StartWith("https://checkout.stripe.com/");

        // Replay with same CheckoutSessionId (Idempotency-Key) without ExistingExternalCheckoutId
        var createdReplay = await checkoutProvider.CreateHostedCheckoutAsync(req, CancellationToken.None);
        createdReplay.IsError.Should().BeFalse();
        createdReplay.Value.ExternalCheckoutId.Should().Be(created1.Value.ExternalCheckoutId);

        // Retrieve existing pending session
        var retrieved = await checkoutProvider.CreateHostedCheckoutAsync(
            req with { ExistingExternalCheckoutId = created1.Value.ExternalCheckoutId }, CancellationToken.None);
        retrieved.IsError.Should().BeFalse();
        retrieved.Value.ExternalCheckoutId.Should().Be(created1.Value.ExternalCheckoutId);

        // Tidy up open session
        var stripeClient = clientFactory.Create(apiKey);
        await new SessionService(stripeClient).ExpireAsync(created1.Value.ExternalCheckoutId!);
        output.WriteLine($"Verified CheckoutSession lifecycle id={created1.Value.ExternalCheckoutId}");

        // 2. Live PaymentIntent confirm (pm_card_visa) + BalanceTransaction capture normalization + live Refund idempotency
        var piService = new PaymentIntentService(stripeClient);
        var pi = await piService.CreateAsync(new PaymentIntentCreateOptions
        {
            Amount = 2500,
            Currency = "usd",
            Confirm = true,
            PaymentMethod = "pm_card_visa",
            AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions
            {
                Enabled = true,
                AllowRedirects = "never"
            },
            Metadata = new Dictionary<string, string>
            {
                ["smoke_run_id"] = checkoutSessionId.ToString("D")
            },
            Expand = ["latest_charge.balance_transaction"]
        });

        pi.Status.Should().Be("succeeded");
        BalanceTransaction? captureBt = pi.LatestCharge?.BalanceTransaction;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (captureBt is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(300);
            var hydrated = await piService.GetAsync(
                pi.Id,
                new PaymentIntentGetOptions { Expand = ["latest_charge.balance_transaction"] });
            captureBt = hydrated.LatestCharge?.BalanceTransaction;
        }
        captureBt.Should().NotBeNull();
        captureBt!.Amount.Should().Be(2500);
        captureBt.Currency.Should().Be("usd");
        captureBt.Fee.Should().BeGreaterThan(0);
        output.WriteLine($"Verified PaymentIntent={pi.Id}, BalanceTransaction={captureBt.Id}, FeeMinor={captureBt.Fee}");

        var refundProvider = new StripeRefundProvider(
            secrets, clientFactory, NullLogger<StripeRefundProvider>.Instance);
        var localRefundId = Guid.NewGuid();
        var refundReq = new ProviderRefundRequest(
            lookup.AccountId,
            "stripe",
            ProviderEnvironment.Test,
            "acct_smoke",
            "stripe/test/api-key",
            localRefundId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            pi.Id,
            Money.Create(10.00m, "USD").Value,
            RefundReasonCode.RequestedByCustomer);

        var ref1 = await refundProvider.CreateRefundAsync(refundReq, CancellationToken.None);
        ref1.IsError.Should().BeFalse($"live Stripe Refund create should succeed: {string.Join(", ", ref1.Errors.Select(e => e.Description))}");
        ref1.Value.ExternalRefundId.Should().StartWith("re_");

        var refReplay = await refundProvider.CreateRefundAsync(refundReq, CancellationToken.None);
        refReplay.IsError.Should().BeFalse();
        refReplay.Value.ExternalRefundId.Should().Be(ref1.Value.ExternalRefundId);
        output.WriteLine($"Verified Refund create + Idempotency-Key id={ref1.Value.ExternalRefundId}");

        // 3. Live Balance + Payouts contract probe (livemode == false for Test keys)
        var balance = await new BalanceService(stripeClient).GetAsync();
        balance.Livemode.Should().BeFalse();
        var payouts = await new PayoutService(stripeClient).ListAsync(new PayoutListOptions { Limit = 5 });
        payouts.Should().NotBeNull();

        // 4. Signed webhook verification contract using configured webhook secret
        var normalizer = new StripeEventNormalizer(
            lookup, secrets, clientFactory, opts, clock, NullLogger<StripeEventNormalizer>.Instance);
        var testEventJson = $$"""
            {"id":"evt_smoke_{{Guid.NewGuid():N}}","object":"event","created":{{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}},"livemode":false,"type":"payment_intent.succeeded","data":{"object":{"id":"{{pi.Id}}","object":"payment_intent"} } }
            """;
        var validSig = SignStripePayload(testEventJson, webhookSecret, DateTimeOffset.UtcNow);
        var verified = await normalizer.VerifyAsync(
            new Dictionary<string, string> { ["Stripe-Signature"] = validSig },
            Encoding.UTF8.GetBytes(testEventJson),
            null,
            CancellationToken.None);
        verified.IsError.Should().BeFalse();
        verified.Value.Livemode.Should().BeFalse();
        verified.Value.ProviderAccountId.Should().Be(lookup.AccountId);
    }

    private static string SignStripePayload(string payload, string secret, DateTimeOffset timestamp)
    {
        var ts = timestamp.ToUnixTimeSeconds();
        var signed = $"{ts}.{payload}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes(signed)));
        return $"t={ts},v1={hash}";
    }

    private sealed class SimpleStripeClientFactory(HttpClient httpClient, StripeOptions options) : IStripeClientFactory
    {
        public IStripeClient Create(string apiKey) =>
            new StripeClient(apiKey, httpClient: new SystemNetHttpClient(httpClient, Math.Max(0, options.MaxNetworkRetries)));
    }

    private sealed class InMemorySecretResolver(string apiKey, string webhookSecret) : IPaymentSecretResolver
    {
        public Task<ErrorOr<string>> ResolveAsync(string secretName, bool bypassCache = false, CancellationToken cancellationToken = default) =>
            Task.FromResult<ErrorOr<string>>(secretName switch
            {
                "stripe/test/api-key" => apiKey,
                "stripe/test/webhook-secret" => webhookSecret,
                _ => Error.NotFound("Secret.NotFound", "Unknown secret reference.")
            });
    }

    private sealed class SmokeLookup : IStripeWebhookLookup
    {
        public Guid AccountId { get; } = Guid.NewGuid();

        public Task<IReadOnlyList<StripeAccountSnapshot>> GetStripeAccountsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<StripeAccountSnapshot>>(
            [
                new(AccountId, ProviderEnvironment.Test, "acct_smoke", ProviderAccountStatus.Active,
                    "stripe/test/webhook-secret", "stripe/test/api-key")
            ]);

        public Task<StripeSessionExpectation?> GetSessionExpectationAsync(Guid? checkoutSessionId, Guid providerAccountId, string? externalCheckoutId, CancellationToken cancellationToken) =>
            Task.FromResult<StripeSessionExpectation?>(null);

        public Task<StripePurchaseLookupResult?> FindPurchaseByPaymentIntentOrChargeAsync(Guid providerAccountId, string? paymentIntentId, string? chargeId, CancellationToken cancellationToken) =>
            Task.FromResult<StripePurchaseLookupResult?>(null);
    }

    private sealed class SystemClock : IClock
    {
        public DateTime Now => DateTime.UtcNow;
    }
}

internal sealed class StripeTestFactAttribute : FactAttribute
{
    public StripeTestFactAttribute()
    {
        if (!StripeTestCredentials.AreConfigured())
        {
            Skip = "BLOCKED: Stripe Test Mode credentials not configured in AlphaZero.API user-secrets (Payments:Secrets:stripe/test/api-key, Payments:Secrets:stripe/test/webhook-secret) or STRIPE_TEST_* env vars.";
        }
    }
}

internal static class StripeTestCredentials
{
    private static readonly Lazy<IConfigurationRoot> Config = new(() =>
        new ConfigurationBuilder()
            .AddUserSecrets(typeof(Program).Assembly, optional: true)
            .AddEnvironmentVariables()
            .Build());

    public static string? GetApiKey() =>
        FirstNonEmpty(
            Config.Value["Payments:Secrets:stripe/test/api-key"],
            Environment.GetEnvironmentVariable("STRIPE_TEST_API_KEY"));

    public static string? GetWebhookSecret() =>
        FirstNonEmpty(
            Config.Value["Payments:Secrets:stripe/test/webhook-secret"],
            Environment.GetEnvironmentVariable("STRIPE_TEST_WEBHOOK_SECRET"));

    public static bool AreConfigured() =>
        !string.IsNullOrWhiteSpace(GetApiKey()) &&
        !string.IsNullOrWhiteSpace(GetWebhookSecret());

    private static string? FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
}
