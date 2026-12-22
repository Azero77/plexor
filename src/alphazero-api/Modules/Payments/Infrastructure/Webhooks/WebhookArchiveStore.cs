using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Payments.Infrastructure.Webhooks;

public sealed class WebhookArchiveStore(AppDbContext context) : IWebhookArchiveStore
{
    public async Task<IReadOnlyList<WebhookArchiveCandidate>> FindEligibleHotAsync(
        DateTime receivedBefore,
        int limit,
        CancellationToken cancellationToken)
    {
        return await context.WebhookEventPayloads.AsNoTracking()
            .Join(
                context.WebhookEvents.AsNoTracking(),
                payload => payload.EventId,
                webhook => webhook.Id,
                (payload, webhook) => new { payload, webhook })
            .Where(x => x.payload.ArchiveState == "Hot"
                        && x.payload.Payload != null
                        && x.webhook.ReceivedAt < receivedBefore)
            .OrderBy(x => x.webhook.ReceivedAt)
            .Take(limit)
            .Select(x => new WebhookArchiveCandidate(
                x.payload.EventId,
                x.webhook.ProviderName,
                x.webhook.ReceivedAt,
                x.payload.Payload!,
                x.payload.RawContentHash))
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> MarkUploadingAsync(
        Guid eventId,
        string rawContentHash,
        DateTime attemptAt,
        CancellationToken cancellationToken)
    {
        var updated = await context.WebhookEventPayloads
            .Where(p => p.EventId == eventId && p.ArchiveState == "Hot" && p.Payload != null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(p => p.ArchiveState, "Uploading")
                .SetProperty(p => p.LastArchiveAttemptAt, attemptAt)
                .SetProperty(p => p.RawContentHash, p => p.RawContentHash ?? rawContentHash),
                cancellationToken);

        return updated == 1;
    }

    public async Task MarkArchivedAsync(
        Guid eventId,
        string objectKey,
        string contentHash,
        DateTime archivedAt,
        CancellationToken cancellationToken)
    {
        await using var transaction = context.Database.CurrentTransaction is null
            ? await context.Database.BeginTransactionAsync(cancellationToken)
            : null;

        var updated = await context.WebhookEventPayloads
            .Where(p => p.EventId == eventId && p.ArchiveState == "Uploading")
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(p => p.ArchiveState, "Archived")
                .SetProperty(p => p.Payload, (string?)null)
                .SetProperty(p => p.ArchiveObjectKey, objectKey)
                .SetProperty(p => p.ContentHash, contentHash)
                .SetProperty(p => p.ArchivedAt, archivedAt),
                cancellationToken);

        if (updated != 1)
            throw new InvalidOperationException(
                $"Webhook event {eventId} could not transition from Uploading to Archived (updated={updated}).");

        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
    }

    public async Task RevertToHotAsync(Guid eventId, CancellationToken cancellationToken)
    {
        // Leaves Payload and immutable RawContentHash intact.
        await context.WebhookEventPayloads
            .Where(p => p.EventId == eventId && p.ArchiveState == "Uploading")
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(p => p.ArchiveState, "Hot"),
                cancellationToken);
    }

    public async Task<WebhookArchiveManifest?> GetManifestAsync(Guid eventId, CancellationToken cancellationToken)
    {
        return await context.WebhookEventPayloads.AsNoTracking()
            .Join(
                context.WebhookEvents.AsNoTracking(),
                payload => payload.EventId,
                webhook => webhook.Id,
                (payload, webhook) => new { payload, webhook })
            .Where(x => x.payload.EventId == eventId)
            .Select(x => new WebhookArchiveManifest(
                x.payload.EventId,
                x.webhook.ProviderName,
                x.payload.ArchiveState,
                x.payload.Payload,
                x.payload.ArchiveObjectKey,
                x.payload.ContentHash,
                x.payload.RawContentHash,
                x.payload.ArchivedAt,
                x.payload.RedactedAt))
            .SingleOrDefaultAsync(cancellationToken);
    }
}
