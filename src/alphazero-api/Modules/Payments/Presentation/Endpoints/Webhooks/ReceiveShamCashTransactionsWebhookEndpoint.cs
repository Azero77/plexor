using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Webhooks;

public sealed class ReceiveShamCashTransactionsWebhookEndpoint(PaymentsModule module)
    : EndpointWithoutRequest<WebhookIngestResponse>
{
    public override void Configure()
    {
        Post("/payments/webhooks/sham-cash/transactions");
        AllowAnonymous();
        Description(d => d.WithTags("Payments - Webhooks"));
    }

    public override Task HandleAsync(CancellationToken ct) =>
        ShamCashWebhookEndpointHelper.HandleAsync(this, module, "transactions", ct);
}
