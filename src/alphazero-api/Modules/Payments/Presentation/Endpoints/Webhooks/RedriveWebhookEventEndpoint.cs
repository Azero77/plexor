using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Webhooks;

public sealed record RedriveWebhookEventRequest
{
    public Guid EventId { get; init; }
}

public sealed record RedriveWebhookEventResponse(Guid EventId, bool Enqueued);

public sealed class RedriveWebhookEventEndpoint(PaymentsModule module)
    : Endpoint<RedriveWebhookEventRequest, RedriveWebhookEventResponse>
{
    public override void Configure()
    {
        Post("/payments/webhooks/{eventId}/redrive");
        this.AccessControl("payments:RunReconciliation", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Webhooks"));
    }

    public override async Task HandleAsync(RedriveWebhookEventRequest req, CancellationToken ct)
    {
        var result = await module.Send(new RedriveWebhookEvent(req.EventId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(new RedriveWebhookEventResponse(req.EventId, result.Value), ct);
    }
}
