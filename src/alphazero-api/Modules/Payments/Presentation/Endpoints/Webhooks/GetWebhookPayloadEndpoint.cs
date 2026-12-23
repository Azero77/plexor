using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Webhooks;

public sealed record GetWebhookPayloadRequest
{
    public Guid EventId { get; init; }
}

public sealed record GetWebhookPayloadResponse(
    Guid EventId,
    string ProviderName,
    string ArchiveState,
    string Source,
    string? PayloadJson,
    string? ArchiveObjectKey,
    string? ContentHash,
    string? RawContentHash,
    DateTime? ArchivedAt,
    DateTime? RedactedAt);

public sealed record WebhookArchiveExpiredResponse(
    string Code,
    string Message,
    string? ArchiveObjectKey,
    string? ContentHash,
    string? RawContentHash,
    DateTime? ArchivedAt);

public sealed class GetWebhookPayloadEndpoint(PaymentsModule module)
    : Endpoint<GetWebhookPayloadRequest, GetWebhookPayloadResponse>
{
    public override void Configure()
    {
        Get("/payments/webhooks/{EventId:guid}/payload");
        this.AccessControl("payments:RunReconciliation", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Webhooks"));
        Summary(s =>
        {
            s.Summary = "Read a pre-scrubbed webhook event payload";
            s.Description = "Returns the database payload or SHA-256-verified scrubbed S3 archive payload. Returns 410 Gone after 90-day retention expiration, or 500 on active missing/corrupted archive objects.";
        });
    }

    public override async Task HandleAsync(GetWebhookPayloadRequest req, CancellationToken ct)
    {
        var result = await module.Send(new GetWebhookPayload(req.EventId), ct);
        if (result.IsError)
        {
            var first = result.FirstError;
            if (first.Code == "WebhookPayload.ArchiveExpired")
            {
                var meta = first.Metadata;
                var expired = new WebhookArchiveExpiredResponse(
                    first.Code,
                    first.Description,
                    meta is not null && meta.TryGetValue("archiveObjectKey", out var key) ? key as string : null,
                    meta is not null && meta.TryGetValue("contentHash", out var hash) ? hash as string : null,
                    meta is not null && meta.TryGetValue("rawContentHash", out var raw) ? raw as string : null,
                    meta is not null && meta.TryGetValue("archivedAt", out var at) && at is DateTime dt ? dt : null);
                HttpContext.Response.StatusCode = StatusCodes.Status410Gone;
                await HttpContext.Response.WriteAsJsonAsync(expired, ct);
                return;
            }

            if (first.Code is "WebhookPayload.ArchiveObjectMissing" or "WebhookPayload.ArchiveCorrupted")
            {
                HttpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await HttpContext.Response.WriteAsJsonAsync(new { code = first.Code, message = first.Description }, ct);
                return;
            }

            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        var value = result.Value;
        await Send.OkAsync(new GetWebhookPayloadResponse(
            value.EventId,
            value.ProviderName,
            value.ArchiveState,
            value.Source,
            value.PayloadJson,
            value.ArchiveObjectKey,
            value.ContentHash,
            value.RawContentHash,
            value.ArchivedAt,
            value.RedactedAt), ct);
    }
}
