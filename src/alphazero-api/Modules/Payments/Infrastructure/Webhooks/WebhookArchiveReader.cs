using System.Text;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Shared.Domain;
using ErrorOr;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Payments.Infrastructure.Webhooks;

public sealed class WebhookArchiveReader(
    IWebhookArchiveStore store,
    IWebhookArchiveStorage storage,
    WebhookArchiveOptions options,
    IClock clock,
    ILogger<WebhookArchiveReader> logger) : IWebhookArchiveReader
{
    public const int HttpStatusGone = 410;

    public async Task<ErrorOr<WebhookPayloadResult>> GetPayloadAsync(
        Guid eventId,
        CancellationToken cancellationToken)
    {
        var manifest = await store.GetManifestAsync(eventId, cancellationToken);
        if (manifest is null)
            return Error.NotFound("WebhookPayload.NotFound", $"Webhook payload '{eventId}' was not found.");

        if (manifest.ArchiveState is "Hot" or "Uploading" or "Redacted")
        {
            return new WebhookPayloadResult(
                manifest.EventId,
                manifest.ProviderName,
                manifest.ArchiveState,
                "Database",
                manifest.PayloadJson,
                manifest.ArchiveObjectKey,
                manifest.ContentHash,
                manifest.RawContentHash,
                manifest.ArchivedAt,
                manifest.RedactedAt);
        }

        if (string.IsNullOrWhiteSpace(manifest.ArchiveObjectKey)
            || string.IsNullOrWhiteSpace(manifest.ContentHash)
            || manifest.ArchivedAt is null)
        {
            logger.LogCritical(
                "Webhook event {EventId} is marked Archived but is missing manifest metadata (ObjectKey={ObjectKey}, ContentHash={ContentHash}, ArchivedAt={ArchivedAt}).",
                manifest.EventId, manifest.ArchiveObjectKey, manifest.ContentHash, manifest.ArchivedAt);
            WebhookArchiveTelemetry.ArchiveMissingActive.Add(1);
            return Error.Unexpected(
                "WebhookPayload.ArchiveObjectMissing",
                "Archived webhook manifest metadata is incomplete.");
        }

        var archiveObject = await storage.GetAsync(manifest.ArchiveObjectKey, cancellationToken);
        if (archiveObject is null)
        {
            var expiresAt = manifest.ArchivedAt.Value.AddDays(options.RetentionDays);
            if (clock.Now > expiresAt)
            {
                return Error.Custom(
                    type: HttpStatusGone,
                    code: "WebhookPayload.ArchiveExpired",
                    description: $"Archived webhook payload '{manifest.EventId}' has expired past the {options.RetentionDays}-day retention window.",
                    metadata: new Dictionary<string, object>
                    {
                        ["eventId"] = manifest.EventId,
                        ["providerName"] = manifest.ProviderName,
                        ["archiveState"] = manifest.ArchiveState,
                        ["archiveObjectKey"] = manifest.ArchiveObjectKey,
                        ["contentHash"] = manifest.ContentHash,
                        ["rawContentHash"] = manifest.RawContentHash ?? string.Empty,
                        ["archivedAt"] = manifest.ArchivedAt.Value
                    });
            }

            logger.LogCritical(
                "CRITICAL: Archived webhook object '{ObjectKey}' for event {EventId} is missing within the active {RetentionDays}-day window (ArchivedAt={ArchivedAt}, UtcNow={UtcNow}).",
                manifest.ArchiveObjectKey, manifest.EventId, options.RetentionDays, manifest.ArchivedAt.Value, clock.Now);
            WebhookArchiveTelemetry.ArchiveMissingActive.Add(1);

            return Error.Unexpected(
                "WebhookPayload.ArchiveObjectMissing",
                $"Archived webhook object '{manifest.ArchiveObjectKey}' is missing within the active {options.RetentionDays}-day retention window.");
        }

        var actualHash = WebhookPiiScrubber.ComputeSha256Hex(archiveObject.Content);
        if (!string.Equals(actualHash, manifest.ContentHash, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogCritical(
                "CRITICAL: Archived webhook object '{ObjectKey}' for event {EventId} failed SHA-256 verification (expected {ExpectedHash}, actual {ActualHash}).",
                manifest.ArchiveObjectKey, manifest.EventId, manifest.ContentHash, actualHash);
            return Error.Unexpected(
                "WebhookPayload.ArchiveCorrupted",
                $"Archived webhook object '{manifest.ArchiveObjectKey}' failed SHA-256 integrity verification.");
        }

        return new WebhookPayloadResult(
            manifest.EventId,
            manifest.ProviderName,
            manifest.ArchiveState,
            "Archive",
            Encoding.UTF8.GetString(archiveObject.Content),
            manifest.ArchiveObjectKey,
            manifest.ContentHash,
            manifest.RawContentHash,
            manifest.ArchivedAt,
            manifest.RedactedAt);
    }
}
