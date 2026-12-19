using System.Net;
using System.Web;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Payments.UnitTests.Infrastructure.Stripe;

public sealed class StripeRefundProviderTests
{
    [Theory]
    [InlineData("USD", 25.50, "2550", RefundReasonCode.RequestedByCustomer, "requested_by_customer")]
    [InlineData("JPY", 1500, "1500", RefundReasonCode.Duplicate, "duplicate")]
    [InlineData("KWD", 5.125, "5125", RefundReasonCode.Fraudulent, "fraudulent")]
    [InlineData("EUR", 10.00, "1000", RefundReasonCode.Other, null)]
    public async Task CreateRefundAsync_sends_idempotency_key_minor_units_reason_and_metadata(
        string currency, decimal amount, string expectedMinor, RefundReasonCode reasonCode, string? expectedStripeReason)
    {
        var options = new StripeOptions { MaxNetworkRetries = 0 };
        var handler = new StubHttpMessageHandler((_, _) => StubHttpMessageHandler.JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": "re_test_123",
              "object": "refund",
              "status": "pending",
              "amount": 2550,
              "currency": "usd"
            }
            """));

        var provider = new StripeRefundProvider(
            new StubSecretResolver("sk_test_123"),
            new StripeClientFactory(new StubHttpClientFactory(handler), options),
            NullLogger<StripeRefundProvider>.Instance);

        var refundId = Guid.NewGuid();
        var purchaseId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        var result = await provider.CreateRefundAsync(
            new ProviderRefundRequest(
                Guid.NewGuid(),
                "stripe",
                ProviderEnvironment.Test,
                "acct_test",
                "stripe/test/api-key",
                refundId,
                purchaseId,
                tenantId,
                "pi_test_123",
                Money.Create(amount, currency).Value,
                reasonCode),
            CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.ExternalRefundId.Should().Be("re_test_123");

        handler.Requests.Should().ContainSingle();
        var req = handler.Requests[0];
        req.Method.Should().Be(HttpMethod.Post);
        req.PathAndQuery.Should().Be("/v1/refunds");
        req.Headers["Idempotency-Key"].Should().Be(refundId.ToString("D"));

        var form = HttpUtility.ParseQueryString(req.Body!);
        form["payment_intent"].Should().Be("pi_test_123");
        form["amount"].Should().Be(expectedMinor);
        form["reason"].Should().Be(expectedStripeReason);
        form["metadata[refund_id]"].Should().Be(refundId.ToString("D"));
        form["metadata[purchase_id]"].Should().Be(purchaseId.ToString("D"));
        form["metadata[tenant_id]"].Should().Be(tenantId.ToString("D"));
    }

    [Fact]
    public async Task CreateRefundAsync_distinguishes_definitive_4xx_rejection_from_ambiguous_5xx_timeout()
    {
        var options = new StripeOptions { MaxNetworkRetries = 0 };

        var rejectedHandler = new StubHttpMessageHandler((_, _) => StubHttpMessageHandler.JsonResponse(
            HttpStatusCode.BadRequest,
            """
            {
              "error": {
                "type": "invalid_request_error",
                "code": "charge_already_refunded",
                "message": "Charge has already been refunded."
              }
            }
            """));

        var rejectedProvider = new StripeRefundProvider(
            new StubSecretResolver("sk_test_123"),
            new StripeClientFactory(new StubHttpClientFactory(rejectedHandler), options),
            NullLogger<StripeRefundProvider>.Instance);

        var rejected = await rejectedProvider.CreateRefundAsync(SampleRequest(), CancellationToken.None);
        rejected.IsError.Should().BeTrue();
        rejected.FirstError.Code.Should().StartWith("Refund.ProviderRejected.");

        var timeoutHandler = new StubHttpMessageHandler((_, _) => StubHttpMessageHandler.JsonResponse(
            HttpStatusCode.GatewayTimeout,
            """{"error":{"type":"api_error","message":"Upstream gateway timeout"}}"""));

        var timeoutProvider = new StripeRefundProvider(
            new StubSecretResolver("sk_test_123"),
            new StripeClientFactory(new StubHttpClientFactory(timeoutHandler), options),
            NullLogger<StripeRefundProvider>.Instance);

        var ambiguous = await timeoutProvider.CreateRefundAsync(SampleRequest(), CancellationToken.None);
        ambiguous.IsError.Should().BeTrue();
        ambiguous.FirstError.Code.Should().Be("Refund.ProviderAmbiguous");
    }

    private static ProviderRefundRequest SampleRequest() => new(
        Guid.NewGuid(), "stripe", ProviderEnvironment.Test, "acct_test", "stripe/test/api-key",
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "pi_test_1",
        Money.Create(25m, "USD").Value, RefundReasonCode.RequestedByCustomer);

    private sealed class StubSecretResolver(string secret) : IPaymentSecretResolver
    {
        public Task<ErrorOr<string>> ResolveAsync(string secretName, bool bypassCache = false, CancellationToken cancellationToken = default) =>
            Task.FromResult<ErrorOr<string>>(secret);
    }
}
