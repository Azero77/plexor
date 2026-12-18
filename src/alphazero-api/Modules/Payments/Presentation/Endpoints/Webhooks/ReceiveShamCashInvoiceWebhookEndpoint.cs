using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Webhooks;

public sealed class ReceiveShamCashInvoiceWebhookEndpoint(PaymentsModule module)
    : EndpointWithoutRequest<WebhookIngestResponse>
{
    public override void Configure()
    {
        Post("/payments/webhooks/sham-cash/invoice");
        AllowAnonymous();
        Description(d => d.WithTags("Payments - Webhooks"));
    }

    public override Task HandleAsync(CancellationToken ct) =>
        ShamCashWebhookEndpointHelper.HandleAsync(this, module, "invoice", ct);
}
