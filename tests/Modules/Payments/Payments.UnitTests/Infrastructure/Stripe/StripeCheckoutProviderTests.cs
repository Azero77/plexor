using System.Net;
using System.Web;
using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Payments.UnitTests.Infrastructure.Stripe;

public sealed class StripeCheckoutProviderTests
{
    [Fact]
    public void SupportsCurrencyRoute_respects_supported_settlement_currencies_and_presentment_modes()
    {
        var options = new StripeOptions
        {
            SuccessUrl = "https://app.alphazero.test/success?session_id={CHECKOUT_SESSION_ID}",
            CancelUrl = "https://app.alphazero.test/cancel"
        };
        var provider = CreateProvider(options, new StubHttpMessageHandler((_, _) => throw new InvalidOperationException()));

        provider.ProviderName.Should().Be("stripe");
        provider.SupportsCurrencyRoute("USD", "USD", PresentmentMode.Adaptive).Should().BeTrue();
        provider.SupportsCurrencyRoute("EUR", "EUR", PresentmentMode.Adaptive).Should().BeTrue();
        provider.SupportsCurrencyRoute("EUR", "EUR", PresentmentMode.Exact).Should().BeFalse();
        provider.SupportsCurrencyRoute("USD", "USD", PresentmentMode.Exact).Should().BeFalse();
        provider.SupportsCurrencyRoute("GBP", "GBP", PresentmentMode.Adaptive).Should().BeTrue();
        provider.SupportsCurrencyRoute("SYP", "SYP", PresentmentMode.Adaptive).Should().BeFalse();
        provider.SupportsCurrencyRoute("USD", "EUR", PresentmentMode.Adaptive).Should().BeFalse();
    }

    [Theory]
    [InlineData("USD", 29.99, "2999", PresentmentMode.Adaptive, "true")]
    [InlineData("JPY", 4500, "4500", PresentmentMode.Adaptive, "true")]
    [InlineData("KWD", 12.345, "12345", PresentmentMode.Adaptive, "true")]
    public async Task CreateHostedCheckoutAsync_sends_idempotency_key_minor_units_metadata_and_adaptive_pricing(
        string currency, decimal amount, string expectedUnitAmount, PresentmentMode mode, string expectedAdaptive)
    {
        var options = new StripeOptions
        {
            SuccessUrl = "https://app.alphazero.test/success?session_id={CHECKOUT_SESSION_ID}",
            CancelUrl = "https://app.alphazero.test/cancel",
            SupportedSettlementCurrencies = ["USD", "JPY", "KWD"],
            MaxNetworkRetries = 0
        };

        var handler = new StubHttpMessageHandler((_, _) => StubHttpMessageHandler.JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": "cs_test_a1b2c3",
              "object": "checkout.session",
              "status": "open",
              "url": "https://checkout.stripe.com/c/pay/cs_test_a1b2c3",
              "expires_at": 1797600000
            }
            """));

        var provider = CreateProvider(options, handler);
        var sessionId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var priceId = Guid.NewGuid();

        var result = await provider.CreateHostedCheckoutAsync(
            new HostedCheckoutRequest(
                Guid.NewGuid(),
                "stripe",
                ProviderEnvironment.Test,
                "acct_123",
                "stripe/test/api-key",
                Guid.NewGuid(),
                sessionId,
                Money.Create(amount, currency).Value,
                currency,
                currency,
                mode,
                "Clean Architecture Course",
                null,
                tenantId,
                userId,
                productId,
                priceId),
            CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.ExternalCheckoutId.Should().Be("cs_test_a1b2c3");
        result.Value.HostedUrl.Should().Be("https://checkout.stripe.com/c/pay/cs_test_a1b2c3");
        result.Value.IsExpiredAtProvider.Should().BeFalse();

        handler.Requests.Should().ContainSingle();
        var req = handler.Requests[0];
        req.Method.Should().Be(HttpMethod.Post);
        req.PathAndQuery.Should().Be("/v1/checkout/sessions");
        req.Headers["Idempotency-Key"].Should().Be(sessionId.ToString("D"));

        var form = HttpUtility.ParseQueryString(req.Body!);
        form["mode"].Should().Be("payment");
        form["client_reference_id"].Should().Be(sessionId.ToString("D"));
        form["success_url"].Should().Be(options.SuccessUrl);
        form["cancel_url"].Should().Be(options.CancelUrl);
        form["adaptive_pricing[enabled]"].Should().Be(expectedAdaptive);
        form["line_items[0][price_data][currency]"].Should().Be(currency.ToLowerInvariant());
        form["line_items[0][price_data][unit_amount]"].Should().Be(expectedUnitAmount);
        form["line_items[0][price_data][product_data][name]"].Should().Be("Clean Architecture Course");
        form["line_items[0][quantity]"].Should().Be("1");
        form["metadata[checkout_session_id]"].Should().Be(sessionId.ToString("D"));
        form["metadata[tenant_id]"].Should().Be(tenantId.ToString("D"));
        form["metadata[user_id]"].Should().Be(userId.ToString("D"));
        form["metadata[product_id]"].Should().Be(productId.ToString("D"));
        form["metadata[price_id]"].Should().Be(priceId.ToString("D"));
    }

    [Theory]
    [InlineData("open", false, false, null)]
    [InlineData("expired", false, true, null)]
    [InlineData("complete", true, false, "Checkout.ProviderSessionAlreadyCompleted")]
    public async Task CreateHostedCheckoutAsync_retrieves_existing_external_session_and_handles_status(
        string stripeStatus, bool expectError, bool expectExpired, string? expectedErrorCode)
    {
        var options = new StripeOptions
        {
            SuccessUrl = "https://app.alphazero.test/success?session_id={CHECKOUT_SESSION_ID}",
            CancelUrl = "https://app.alphazero.test/cancel",
            MaxNetworkRetries = 0
        };
        var handler = new StubHttpMessageHandler((_, _) => StubHttpMessageHandler.JsonResponse(
            HttpStatusCode.OK,
            $$"""
            {
              "id": "cs_test_existing",
              "object": "checkout.session",
              "status": "{{stripeStatus}}",
              "url": {{(stripeStatus == "open" ? "\"https://checkout.stripe.com/c/pay/cs_test_existing\"" : "null")}},
              "expires_at": 1797600000
            }
            """));

        var provider = CreateProvider(options, handler);
        var result = await provider.CreateHostedCheckoutAsync(
            new HostedCheckoutRequest(
                Guid.NewGuid(), "stripe", ProviderEnvironment.Test, "acct_123", "stripe/test/api-key",
                Guid.NewGuid(), Guid.NewGuid(), Money.Create(25m, "USD").Value, "USD", "USD",
                PresentmentMode.Adaptive, "Course", ExistingExternalCheckoutId: "cs_test_existing"),
            CancellationToken.None);

        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Method.Should().Be(HttpMethod.Get);
        handler.Requests[0].PathAndQuery.Should().Be("/v1/checkout/sessions/cs_test_existing");

        if (expectError)
        {
            result.IsError.Should().BeTrue();
            result.FirstError.Code.Should().Be(expectedErrorCode);
        }
        else
        {
            result.IsError.Should().BeFalse();
            result.Value.IsExpiredAtProvider.Should().Be(expectExpired);
        }
    }

    [Fact]
    public async Task CreateHostedCheckoutAsync_maps_definitive_4xx_to_ProviderContract_and_5xx_to_transient()
    {
        var options = new StripeOptions
        {
            SuccessUrl = "https://app.alphazero.test/success?session_id={CHECKOUT_SESSION_ID}",
            CancelUrl = "https://app.alphazero.test/cancel",
            MaxNetworkRetries = 0
        };

        var contractHandler = new StubHttpMessageHandler((_, _) => StubHttpMessageHandler.JsonResponse(
            HttpStatusCode.BadRequest,
            """
            {
              "error": {
                "type": "invalid_request_error",
                "code": "currency_not_supported",
                "message": "Invalid currency."
              }
            }
            """));

        var contractResult = await CreateProvider(options, contractHandler).CreateHostedCheckoutAsync(
            SampleRequest(), CancellationToken.None);
        contractResult.IsError.Should().BeTrue();
        contractResult.FirstError.Code.Should().StartWith("Checkout.ProviderContract.");

        var transientHandler = new StubHttpMessageHandler((_, _) => StubHttpMessageHandler.JsonResponse(
            HttpStatusCode.ServiceUnavailable,
            """
            {
              "error": {
                "type": "api_error",
                "message": "Service temporarily unavailable."
              }
            }
            """));

        var transientResult = await CreateProvider(options, transientHandler).CreateHostedCheckoutAsync(
            SampleRequest(), CancellationToken.None);
        transientResult.IsError.Should().BeTrue();
        transientResult.FirstError.Code.Should().Be("Checkout.ProviderTransient");
    }

    [Theory]
    [InlineData(null, "https://app.alphazero.test/cancel")]
    [InlineData("https://app.alphazero.test/success", "https://app.alphazero.test/cancel")]
    [InlineData("/relative?session_id={CHECKOUT_SESSION_ID}", "https://app.alphazero.test/cancel")]
    [InlineData("https://app.alphazero.test/success?session_id={CHECKOUT_SESSION_ID}", "not-a-url")]
    public void StripeOptions_rejects_invalid_checkout_urls(string? successUrl, string? cancelUrl)
    {
        var options = new StripeOptions
        {
            SuccessUrl = successUrl,
            CancelUrl = cancelUrl
        };

        var validation = options.ValidateCheckoutUrls();
        validation.IsError.Should().BeTrue();
        validation.FirstError.Code.Should().Be("Checkout.StripeConfigurationInvalid");
    }

    [Theory]
    [InlineData("USD")]
    [InlineData("EUR")]
    [InlineData("GBP")]
    public async Task ValidateAccountSettlementCurrencyAsync_allows_default_balance_and_external_account_currencies(string currency)
    {
        var handler = new StubHttpMessageHandler((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/v1/account" => StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "acct_123",
                  "object": "account",
                  "default_currency": "usd",
                  "external_accounts": {
                    "object": "list",
                    "data": [
                      { "id": "ba_1", "object": "bank_account", "currency": "gbp" }
                    ]
                  }
                }
                """),
            "/v1/balance" => StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                {
                  "object": "balance",
                  "livemode": false,
                  "available": [{ "amount": 1000, "currency": "usd" }],
                  "pending": [{ "amount": 500, "currency": "eur" }]
                }
                """),
            _ => StubHttpMessageHandler.JsonResponse(HttpStatusCode.NotFound, """{"error":{"message":"unexpected"}}""")
        });

        var provider = CreateProvider(new StripeOptions { MaxNetworkRetries = 0 }, handler);
        var result = await provider.ValidateAccountSettlementCurrencyAsync(
            ProviderEnvironment.Test, "acct_123", "stripe/test/api-key", currency, CancellationToken.None);

        result.IsError.Should().BeFalse();
    }

    [Fact]
    public async Task ValidateAccountSettlementCurrencyAsync_rejects_unsupported_currency_with_409_code()
    {
        var handler = new StubHttpMessageHandler((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/v1/account" => StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                { "id": "acct_123", "object": "account", "default_currency": "usd" }
                """),
            "/v1/balance" => StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                {
                  "object": "balance",
                  "livemode": false,
                  "available": [{ "amount": 0, "currency": "usd" }],
                  "pending": [{ "amount": 0, "currency": "usd" }]
                }
                """),
            _ => StubHttpMessageHandler.JsonResponse(HttpStatusCode.NotFound, """{"error":{"message":"unexpected"}}""")
        });

        var provider = CreateProvider(new StripeOptions { MaxNetworkRetries = 0 }, handler);
        var result = await provider.ValidateAccountSettlementCurrencyAsync(
            ProviderEnvironment.Test, "acct_123", "stripe/test/api-key", "GBP", CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Conflict);
        result.FirstError.Code.Should().Be("ProviderCurrencyRoute.SettlementCurrencyUnsupportedByAccount");
    }

    [Fact]
    public async Task ValidateAccountSettlementCurrencyAsync_fails_closed_on_transient_errors_auth_errors_and_empty_currencies()
    {
        var transientHandler = new StubHttpMessageHandler((_, _) => StubHttpMessageHandler.JsonResponse(
            HttpStatusCode.ServiceUnavailable,
            """{"error":{"type":"api_error","message":"temporarily unavailable"}}"""));
        var transientResult = await CreateProvider(new StripeOptions { MaxNetworkRetries = 0 }, transientHandler)
            .ValidateAccountSettlementCurrencyAsync(
                ProviderEnvironment.Test, "acct_123", "stripe/test/api-key", "USD", CancellationToken.None);
        transientResult.IsError.Should().BeTrue();
        transientResult.FirstError.Type.Should().Be(ErrorType.Conflict);
        transientResult.FirstError.Code.Should().Be("ProviderCurrencyRoute.AccountValidationUnavailable");

        var networkHandler = new StubHttpMessageHandler((_, _) => throw new HttpRequestException("connection reset"));
        var networkResult = await CreateProvider(new StripeOptions { MaxNetworkRetries = 0 }, networkHandler)
            .ValidateAccountSettlementCurrencyAsync(
                ProviderEnvironment.Test, "acct_123", "stripe/test/api-key", "USD", CancellationToken.None);
        networkResult.IsError.Should().BeTrue();
        networkResult.FirstError.Code.Should().Be("ProviderCurrencyRoute.AccountValidationUnavailable");

        var authHandler = new StubHttpMessageHandler((_, _) => StubHttpMessageHandler.JsonResponse(
            HttpStatusCode.Unauthorized,
            """{"error":{"type":"authentication_error","message":"Invalid API key"}}"""));
        var authResult = await CreateProvider(new StripeOptions { MaxNetworkRetries = 0 }, authHandler)
            .ValidateAccountSettlementCurrencyAsync(
                ProviderEnvironment.Test, "acct_123", "stripe/test/api-key", "USD", CancellationToken.None);
        authResult.IsError.Should().BeTrue();
        authResult.FirstError.Code.Should().Be("ProviderCurrencyRoute.ProviderAuthFailed");

        var emptyHandler = new StubHttpMessageHandler((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/v1/account" => StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"id":"acct_123","object":"account"}"""),
            "/v1/balance" => StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"object":"balance","livemode":false,"available":[],"pending":[]}"""),
            _ => StubHttpMessageHandler.JsonResponse(HttpStatusCode.NotFound, """{"error":{"message":"unexpected"}}""")
        });
        var emptyResult = await CreateProvider(new StripeOptions { MaxNetworkRetries = 0 }, emptyHandler)
            .ValidateAccountSettlementCurrencyAsync(
                ProviderEnvironment.Test, "acct_123", "stripe/test/api-key", "USD", CancellationToken.None);
        emptyResult.IsError.Should().BeTrue();
        emptyResult.FirstError.Code.Should().Be("ProviderCurrencyRoute.SettlementCurrencyUnsupportedByAccount");
    }

    private static StripeCheckoutProvider CreateProvider(StripeOptions options, StubHttpMessageHandler handler) =>
        new(
            new StubSecretResolver("sk_test_123"),
            new StripeClientFactory(new StubHttpClientFactory(handler), options),
            options,
            NullLogger<StripeCheckoutProvider>.Instance);

    private static HostedCheckoutRequest SampleRequest() => new(
        Guid.NewGuid(), "stripe", ProviderEnvironment.Test, "acct_123", "stripe/test/api-key",
        Guid.NewGuid(), Guid.NewGuid(), Money.Create(25m, "USD").Value, "USD", "USD",
        PresentmentMode.Adaptive, "Course");

    private sealed class StubSecretResolver(string secret) : IPaymentSecretResolver
    {
        public Task<ErrorOr<string>> ResolveAsync(string secretName, bool bypassCache = false, CancellationToken cancellationToken = default) =>
            Task.FromResult<ErrorOr<string>>(secret);
    }
}
