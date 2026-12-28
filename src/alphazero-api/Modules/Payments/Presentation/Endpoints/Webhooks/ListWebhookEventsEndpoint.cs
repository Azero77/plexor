using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using AlphaZero.Shared.Queries;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Webhooks;

public sealed record ListWebhookEventsRequest
{
    [QueryParam] public string? ProviderName { get; init; }
    [QueryParam] public string? State { get; init; }
    [QueryParam] public DateTime? FromUtc { get; init; }
    [QueryParam] public DateTime? ToUtc { get; init; }
    [QueryParam] public int Page { get; init; } = 1;
    [QueryParam] public int PageSize { get; init; } = 25;
}

public sealed class ListWebhookEventsEndpoint(PaymentsModule module)
    : Endpoint<ListWebhookEventsRequest, PagedResult<WebhookEventSummaryDto>>
{
    public override void Configure()
    {
        Get("/payments/webhooks");
        this.AccessControl("payments:RunReconciliation", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Webhooks"));
        Summary(s =>
        {
            s.Summary = "List webhook events (metadata only)";
            s.Description = "Returns a paginated list of webhook event metadata without loading payload blobs, filtered by provider, processing state, and received date range.";
        });
    }

    public override async Task HandleAsync(ListWebhookEventsRequest req, CancellationToken ct)
    {
        var result = await module.Send(
            new ListWebhookEvents(
                req.ProviderName,
                req.State,
                req.FromUtc,
                req.ToUtc,
                req.Page,
                req.PageSize),
            ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
