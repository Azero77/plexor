using System.Diagnostics.Metrics;
using System.Text;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Payments.Application.Webhooks;

public sealed class WebhookArchiveOptions
{
    public const string SectionName = "Payments:Archive";

    public bool Enabled { get; set; }
    public int ArchiveAfterDays { get; set; } = 30;
    public int RetentionDays { get; set; } = 90;
    public int BatchSize { get; set; } = 50;
    public int PollIntervalMinutes { get; set; } = 15;
    public string BucketName { get; set; } = string.Empty;
}

public static class WebhookArchiveTelemetry
{
    public const string MeterName = "AlphaZero.Payments";

    private static readonly Meter Meter = new(MeterName);

    public static readonly Counter<long> ArchiveUploadFailures = Meter.CreateCounter<long>(
        "payments.webhook_archive.upload_failures",
        description: "Count of webhook archive upload or read-back verification failures.");

    public static readonly Counter<long> ArchiveMissingActive = Meter.CreateCounter<long>(
        "payments.webhook_archive.missing_active",
        description: "Count of S3 NoSuchKey occurrences inside the active 90-day retention window.");

    public static readonly Counter<long> ArchivedPayloads = Meter.CreateCounter<long>(
        "payments.webhook_archive.archived",
        description: "Count of webhook payloads successfully scrubbed, archived, and verified.");
}

public sealed record WebhookArchiveObjectResult(byte[] Content, string? ChecksumSha256Base64);

public interface IWebhookArchiveStorage
{
    Task PutAsync(string objectKey, byte[] utf8Bytes, string sha256Hex, CancellationToken cancellationToken);
    Task<WebhookArchiveObjectResult?> GetAsync(string objectKey, CancellationToken cancellationToken);
}

public sealed record WebhookArchiveCandidate(
    Guid EventId,
    string ProviderName,
    DateTime ReceivedAt,
    string PayloadJson,
    string? ExistingRawContentHash);

public sealed record WebhookArchiveManifest(
    Guid EventId,
    string ProviderName,
    string ArchiveState,
    string? PayloadJson,
    string? ArchiveObjectKey,
    string? ContentHash,
    string? RawContentHash,
    DateTime? ArchivedAt,
    DateTime? RedactedAt);

public interface IWebhookArchiveStore
{
    Task<IReadOnlyList<WebhookArchiveCandidate>> FindEligibleHotAsync(
        DateTime receivedBefore,
        int limit,
        CancellationToken cancellationToken);

    Task<bool> MarkUploadingAsync(
        Guid eventId,
        string rawContentHash,
        DateTime attemptAt,
        CancellationToken cancellationToken);

    Task MarkArchivedAsync(
        Guid eventId,
        string objectKey,
        string contentHash,
        DateTime archivedAt,
        CancellationToken cancellationToken);

    Task RevertToHotAsync(Guid eventId, CancellationToken cancellationToken);

    Task<WebhookArchiveManifest?> GetManifestAsync(Guid eventId, CancellationToken cancellationToken);
}

public sealed record WebhookPayloadResult(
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

public interface IWebhookArchiveReader
{
    Task<ErrorOr<WebhookPayloadResult>> GetPayloadAsync(Guid eventId, CancellationToken cancellationToken);
}

public sealed record WebhookArchiveBatchResult(int ScannedCount, int ArchivedCount, int FailedCount);

public sealed record ArchiveEligibleWebhookPayloads(int? BatchSize = null) : ICommand<WebhookArchiveBatchResult>;

public sealed class ArchiveEligibleWebhookPayloadsHandler(
    IWebhookArchiveStore store,
    IWebhookArchiveStorage storage,
    WebhookArchiveOptions options,
    IClock clock,
    ILogger<ArchiveEligibleWebhookPayloadsHandler> logger)
    : IRequestHandler<ArchiveEligibleWebhookPayloads, ErrorOr<WebhookArchiveBatchResult>>
{
    public async Task<ErrorOr<WebhookArchiveBatchResult>> Handle(
        ArchiveEligibleWebhookPayloads request,
        CancellationToken cancellationToken)
    {
        var limit = request.BatchSize ?? Math.Max(1, options.BatchSize);
        var receivedBefore = clock.Now.AddDays(-Math.Max(0, options.ArchiveAfterDays));
        var candidates = await store.FindEligibleHotAsync(receivedBefore, limit, cancellationToken);

        var archivedCount = 0;
        var failedCount = 0;

        foreach (var candidate in candidates)
        {
            var rawBytes = Encoding.UTF8.GetBytes(candidate.PayloadJson);
            var rawContentHash = candidate.ExistingRawContentHash ?? WebhookPiiScrubber.ComputeSha256Hex(rawBytes);

            var claimed = await store.MarkUploadingAsync(candidate.EventId, rawContentHash, clock.Now, cancellationToken);
            if (!claimed)
                continue;

            try
            {
                var scrubbedJson = WebhookPiiScrubber.ScrubJson(candidate.PayloadJson);
                var scrubbedBytes = Encoding.UTF8.GetBytes(scrubbedJson);
                var contentHash = WebhookPiiScrubber.ComputeSha256Hex(scrubbedBytes);
                var objectKey = WebhookPiiScrubber.BuildArchiveObjectKey(
                    candidate.ProviderName, candidate.ReceivedAt, candidate.EventId);

                await storage.PutAsync(objectKey, scrubbedBytes, contentHash, cancellationToken);

                var readBack = await storage.GetAsync(objectKey, cancellationToken);
                if (readBack is null)
                    throw new InvalidOperationException($"Archive read-back returned null for key '{objectKey}'.");

                var readBackHash = WebhookPiiScrubber.ComputeSha256Hex(readBack.Content);
                if (!string.Equals(readBackHash, contentHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"Archive read-back hash mismatch for key '{objectKey}': expected {contentHash}, got {readBackHash}.");

                await store.MarkArchivedAsync(candidate.EventId, objectKey, contentHash, clock.Now, cancellationToken);
                WebhookArchiveTelemetry.ArchivedPayloads.Add(1);
                archivedCount++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await store.RevertToHotAsync(candidate.EventId, CancellationToken.None);
                throw;
            }
            catch (Exception ex)
            {
                failedCount++;
                WebhookArchiveTelemetry.ArchiveUploadFailures.Add(1);
                logger.LogError(ex,
                    "Failed to archive webhook event {EventId} for provider {ProviderName}; reverting state to Hot with payload intact.",
                    candidate.EventId, candidate.ProviderName);
                await store.RevertToHotAsync(candidate.EventId, CancellationToken.None);
            }
        }

        return new WebhookArchiveBatchResult(candidates.Count, archivedCount, failedCount);
    }
}

public sealed record GetWebhookPayload(Guid EventId) : IQuery<WebhookPayloadResult>;

public sealed class GetWebhookPayloadHandler(IWebhookArchiveReader reader)
    : IRequestHandler<GetWebhookPayload, ErrorOr<WebhookPayloadResult>>
{
    public Task<ErrorOr<WebhookPayloadResult>> Handle(
        GetWebhookPayload request,
        CancellationToken cancellationToken) =>
        reader.GetPayloadAsync(request.EventId, cancellationToken);
}
