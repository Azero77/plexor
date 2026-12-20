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
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(StatusCodes.Status413PayloadTooLarge, "Webhook payload exceeds the 2 MB limit.");
    }
}

public sealed class ReceiveStripeWebhookEndpoint(PaymentsModule module)
    : EndpointWithoutRequest<WebhookIngestResponse>
{
    private const int MaxBodyBytes = 2 * 1024 * 1024;

    public override void Configure()
    {
        Post("/payments/webhooks/stripe");
        AllowAnonymous();
        Description(d => d.WithTags("Payments - Webhooks"));
        Summary(new ReceiveStripeWebhookEndpointSummary());
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        if (HttpContext.Request.ContentLength is > MaxBodyBytes)
        {
            await SendPayloadTooLargeAsync(ct);
            return;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        var totalBytes = 0;
        int bytesRead;
        while ((bytesRead = await HttpContext.Request.Body.ReadAsync(chunk, ct)) > 0)
        {
            totalBytes += bytesRead;
            if (totalBytes > MaxBodyBytes)
            {
                await SendPayloadTooLargeAsync(ct);
                return;
            }
            buffer.Write(chunk, 0, bytesRead);
        }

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

    private Task SendPayloadTooLargeAsync(CancellationToken ct) =>
        HttpContext.Response.SendAsync(
            new Microsoft.AspNetCore.Mvc.ProblemDetails
            {
                Status = StatusCodes.Status413PayloadTooLarge,
                Title = "Payload Too Large",
                Detail = $"Stripe webhook payload exceeds the maximum allowed size of {MaxBodyBytes} bytes."
            },
            StatusCodes.Status413PayloadTooLarge,
            cancellation: ct);
}
