using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Webhooks;

public sealed class ReceiveStripeWebhookEndpointSummary : Summary<ReceiveStripeWebhookEndpoint>
{
    public ReceiveStripeWebhookEndpointSummary()
    {
        Summary = "Receive Stripe signed webhook";
        Description = "Verifies Stripe-Signature HMAC over the exact raw request body and enqueues durable webhook processing.";
        Response<WebhookIngestResponse>(StatusCodes.Status200OK, "Webhook signature verified and event ingested (or deduplicated).");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(StatusCodes.Status400BadRequest, "Malformed JSON payload or invalid webhook envelope.");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(StatusCodes.Status401Unauthorized, "Missing, stale, or invalid Stripe-Signature header.");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(StatusCodes.Status404NotFound, "Stripe webhook normalizer capability unavailable.");
    }
}

public sealed class ReceiveStripeWebhookEndpoint(PaymentsModule module)
    : EndpointWithoutRequest<WebhookIngestResponse>
{
    public override void Configure()
    {
        Post("/payments/webhooks/stripe");
        AllowAnonymous();
        Description(d => d.WithTags("Payments - Webhooks"));
        Summary(new ReceiveStripeWebhookEndpointSummary());
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await HttpContext.Request.Body.CopyToAsync(buffer, ct);
        var rawBody = buffer.ToArray();

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in HttpContext.Request.Headers)
            headers[header.Key] = header.Value.ToString();

        var result = await module.Send(
            new ReceiveProviderWebhook("stripe", headers, rawBody),
            ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await HttpContext.Response.SendAsync(
            new WebhookIngestResponse(result.Value.EventId, result.Value.IsNew),
            StatusCodes.Status200OK,
            cancellation: ct);
    }
}
