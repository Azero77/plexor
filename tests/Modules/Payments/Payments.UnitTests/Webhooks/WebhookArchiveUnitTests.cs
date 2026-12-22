using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json.Nodes;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Infrastructure.Webhooks;
using AlphaZero.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Payments.UnitTests.Webhooks;

public sealed class WebhookArchiveUnitTests
{
    private static readonly DateTime FixedNow = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void WebhookPiiScrubber_strips_all_sql_and_ip_keys_recursively_while_preserving_financial_facts()
    {
        const string rawJson = """
            {
              "id": "evt_123",
              "type": "payment_intent.succeeded",
              "amount": 4500,
              "currency": "usd",
              "status": "succeeded",
              "created": 1700000000,
              "email": "buyer@example.com",
              "NAME": "Jane Buyer",
              "phone": "+15551234567",
              "ip": "192.0.2.1",
              "ip_address": "192.0.2.2",
              "client_ip": "192.0.2.3",
              "billing_details": { "address": { "city": "Damascus" }, "email": "nested@example.com" },
              "shipping_details": { "name": "Ship Name" },
              "card": { "brand": "visa", "last4": "4242" },
              "items": [
                {
                  "id": "item_1",
                  "sender_name": "Alice",
                  "sender_address": "addr_1",
                  "peer_address": "peer_1",
                  "amount": 4500
                }
              ]
            }
            """;

        var scrubbed = WebhookPiiScrubber.ScrubJson(rawJson);
        var node = JsonNode.Parse(scrubbed)!.AsObject();

        // Preserved financial / identity facts
        node["id"]!.GetValue<string>().Should().Be("evt_123");
        node["type"]!.GetValue<string>().Should().Be("payment_intent.succeeded");
        node["amount"]!.GetValue<int>().Should().Be(4500);
        node["currency"]!.GetValue<string>().Should().Be("usd");
        node["status"]!.GetValue<string>().Should().Be("succeeded");
        node["created"]!.GetValue<long>().Should().Be(1700000000);
        node["card"]!.AsObject()["brand"]!.GetValue<string>().Should().Be("visa");

        // Removed PII keys
        foreach (var key in new[] { "email", "NAME", "phone", "ip", "ip_address", "client_ip", "billing_details", "shipping_details" })
            node.ContainsKey(key).Should().BeFalse($"expected '{key}' to be stripped");

        node["card"]!.AsObject().ContainsKey("last4").Should().BeFalse();

        var item = node["items"]!.AsArray()[0]!.AsObject();
        item["id"]!.GetValue<string>().Should().Be("item_1");
        item["amount"]!.GetValue<int>().Should().Be(4500);
        item.ContainsKey("sender_name").Should().BeFalse();
        item.ContainsKey("sender_address").Should().BeFalse();
        item.ContainsKey("peer_address").Should().BeFalse();
    }

    [Fact]
    public void BuildArchiveObjectKey_uses_deterministic_utc_date_and_guid_format()
    {
        var eventId = Guid.Parse("01941234-5678-7abc-8def-1234567890ab");
        var key = WebhookPiiScrubber.BuildArchiveObjectKey(
            "Stripe",
            new DateTime(2026, 11, 5, 23, 59, 0, DateTimeKind.Utc),
            eventId);

        key.Should().Be("payments/webhooks/stripe/2026/11/05/01941234-5678-7abc-8def-1234567890ab.json");
    }

    [Fact]
    public async Task ArchiveHandler_scrubs_uploads_verifies_readback_and_archives_with_dual_hashes()
    {
        var eventId = Guid.CreateVersion7();
        var receivedAt = FixedNow.AddDays(-35);
        const string rawPayload = """{"id":"evt_1","email":"secret@example.com","amount":1200,"currency":"usd"}""";

        var store = new FakeArchiveStore(new WebhookArchiveManifest(
            eventId, "stripe", "Hot", rawPayload, null, null, null, null, null), receivedAt);
        var storage = new FakeArchiveStorage();
        var options = new WebhookArchiveOptions { Enabled = true, ArchiveAfterDays = 30, RetentionDays = 90 };
        var handler = new ArchiveEligibleWebhookPayloadsHandler(
            store, storage, options, new FakeClock(FixedNow), NullLogger<ArchiveEligibleWebhookPayloadsHandler>.Instance);

        var result = await handler.Handle(new ArchiveEligibleWebhookPayloads(10), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Should().Be(new WebhookArchiveBatchResult(1, 1, 0));

        var manifest = store.Get(eventId);
        manifest.ArchiveState.Should().Be("Archived");
        manifest.PayloadJson.Should().BeNull();
        manifest.ArchiveObjectKey.Should().Be(WebhookPiiScrubber.BuildArchiveObjectKey("stripe", receivedAt, eventId));
        manifest.RawContentHash.Should().Be(WebhookPiiScrubber.ComputeSha256Hex(Encoding.UTF8.GetBytes(rawPayload)));
        manifest.ContentHash.Should().NotBe(manifest.RawContentHash);

        var storedBytes = storage.Objects[manifest.ArchiveObjectKey!];
        var storedJson = Encoding.UTF8.GetString(storedBytes);
        storedJson.Should().NotContain("secret@example.com");
        storedJson.Should().Contain("\"amount\":1200");
        WebhookPiiScrubber.ComputeSha256Hex(storedBytes).Should().Be(manifest.ContentHash);
        storage.LastPutSha256Hex.Should().Be(manifest.ContentHash);
    }

    [Fact]
    public async Task ArchiveHandler_failure_reverts_to_hot_preserves_payload_and_allows_idempotent_retry()
    {
        var eventId = Guid.CreateVersion7();
        var receivedAt = FixedNow.AddDays(-40);
        const string rawPayload = """{"id":"evt_retry","ip_address":"10.0.0.1","amount":500}""";
        var expectedRawHash = WebhookPiiScrubber.ComputeSha256Hex(Encoding.UTF8.GetBytes(rawPayload));

        var store = new FakeArchiveStore(new WebhookArchiveManifest(
            eventId, "shamcash", "Hot", rawPayload, null, null, null, null, null), receivedAt);
        var storage = new FakeArchiveStorage { ThrowOnPut = new IOException("S3 transient outage") };
        var options = new WebhookArchiveOptions { Enabled = true, ArchiveAfterDays = 30, RetentionDays = 90 };
        var handler = new ArchiveEligibleWebhookPayloadsHandler(
            store, storage, options, new FakeClock(FixedNow), NullLogger<ArchiveEligibleWebhookPayloadsHandler>.Instance);

        var first = await handler.Handle(new ArchiveEligibleWebhookPayloads(10), CancellationToken.None);
        first.IsError.Should().BeFalse();
        first.Value.Should().Be(new WebhookArchiveBatchResult(1, 0, 1));

        var afterFailure = store.Get(eventId);
        afterFailure.ArchiveState.Should().Be("Hot");
        afterFailure.PayloadJson.Should().Be(rawPayload);
        afterFailure.RawContentHash.Should().Be(expectedRawHash);
        afterFailure.ArchiveObjectKey.Should().BeNull();
        afterFailure.ContentHash.Should().BeNull();

        // Retry succeeds cleanly and preserves original RawContentHash
        storage.ThrowOnPut = null;
        var second = await handler.Handle(new ArchiveEligibleWebhookPayloads(10), CancellationToken.None);
        second.IsError.Should().BeFalse();
        second.Value.Should().Be(new WebhookArchiveBatchResult(1, 1, 0));

        var afterRetry = store.Get(eventId);
        afterRetry.ArchiveState.Should().Be("Archived");
        afterRetry.PayloadJson.Should().BeNull();
        afterRetry.RawContentHash.Should().Be(expectedRawHash);
    }

    [Fact]
    public async Task ArchiveHandler_readback_hash_mismatch_reverts_to_hot_with_payload_intact()
    {
        var eventId = Guid.CreateVersion7();
        var receivedAt = FixedNow.AddDays(-31);
        const string rawPayload = """{"id":"evt_corrupt","email":"x@y.com"}""";

        var store = new FakeArchiveStore(new WebhookArchiveManifest(
            eventId, "stripe", "Hot", rawPayload, null, null, null, null, null), receivedAt);
        var storage = new FakeArchiveStorage { CorruptReadBack = true };
        var options = new WebhookArchiveOptions { Enabled = true, ArchiveAfterDays = 30, RetentionDays = 90 };
        var handler = new ArchiveEligibleWebhookPayloadsHandler(
            store, storage, options, new FakeClock(FixedNow), NullLogger<ArchiveEligibleWebhookPayloadsHandler>.Instance);

        var result = await handler.Handle(new ArchiveEligibleWebhookPayloads(10), CancellationToken.None);
        result.Value.Should().Be(new WebhookArchiveBatchResult(1, 0, 1));

        var manifest = store.Get(eventId);
        manifest.ArchiveState.Should().Be("Hot");
        manifest.PayloadJson.Should().Be(rawPayload);
    }

    [Fact]
    public async Task ArchiveReader_returns_410_with_manifest_past_90d_and_500_critical_inside_90d()
    {
        var expiredId = Guid.CreateVersion7();
        var missingActiveId = Guid.CreateVersion7();
        var contentHash = WebhookPiiScrubber.ComputeSha256Hex("{}"u8);
        var rawHash = WebhookPiiScrubber.ComputeSha256Hex("""{"email":"a@b.com"}"""u8);

        var expiredManifest = new WebhookArchiveManifest(
            expiredId, "stripe", "Archived", null,
            $"payments/webhooks/stripe/2026/09/01/{expiredId:D}.json",
            contentHash, rawHash, FixedNow.AddDays(-91), null);
        var activeManifest = new WebhookArchiveManifest(
            missingActiveId, "stripe", "Archived", null,
            $"payments/webhooks/stripe/2026/11/01/{missingActiveId:D}.json",
            contentHash, rawHash, FixedNow.AddDays(-45), null);

        var store = new FakeArchiveStore(expiredManifest, FixedNow.AddDays(-121));
        store.Add(activeManifest, FixedNow.AddDays(-75));
        var storage = new FakeArchiveStorage();
        var logger = new RecordingLogger<WebhookArchiveReader>();
        var missingCounterHits = 0L;

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == WebhookArchiveTelemetry.MeterName
                && instrument.Name == "payments.webhook_archive.missing_active")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => missingCounterHits += value);
        listener.Start();

        var reader = new WebhookArchiveReader(
            store, storage, new WebhookArchiveOptions { RetentionDays = 90 }, new FakeClock(FixedNow), logger);

        var expiredResult = await reader.GetPayloadAsync(expiredId, CancellationToken.None);
        expiredResult.IsError.Should().BeTrue();
        expiredResult.FirstError.Code.Should().Be("WebhookPayload.ArchiveExpired");
        expiredResult.FirstError.NumericType.Should().Be(410);
        expiredResult.FirstError.Metadata!["archiveObjectKey"].Should().Be(expiredManifest.ArchiveObjectKey);
        expiredResult.FirstError.Metadata["contentHash"].Should().Be(contentHash);
        expiredResult.FirstError.Metadata["rawContentHash"].Should().Be(rawHash);
        expiredResult.FirstError.Metadata["archivedAt"].Should().Be(expiredManifest.ArchivedAt);
        store.Get(expiredId).ArchiveState.Should().Be("Archived");

        var missingResult = await reader.GetPayloadAsync(missingActiveId, CancellationToken.None);
        missingResult.IsError.Should().BeTrue();
        missingResult.FirstError.Code.Should().Be("WebhookPayload.ArchiveObjectMissing");
        missingCounterHits.Should().BeGreaterThanOrEqualTo(1);
        logger.Levels.Should().Contain(LogLevel.Critical);
    }

    [Theory]
    [InlineData("Hot")]
    [InlineData("Uploading")]
    [InlineData("Redacted")]
    public async Task ArchiveReader_returns_db_payload_for_non_archived_states(string state)
    {
        var eventId = Guid.CreateVersion7();
        const string payload = """{"id":"evt_db"}""";
        var store = new FakeArchiveStore(
            new WebhookArchiveManifest(eventId, "stripe", state, payload, null, null, null, null, null),
            FixedNow.AddDays(-5));
        var reader = new WebhookArchiveReader(
            store, new FakeArchiveStorage(), new WebhookArchiveOptions(), new FakeClock(FixedNow),
            NullLogger<WebhookArchiveReader>.Instance);

        var result = await reader.GetPayloadAsync(eventId, CancellationToken.None);
        result.IsError.Should().BeFalse();
        result.Value.Source.Should().Be("Database");
        result.Value.ArchiveState.Should().Be(state);
        result.Value.PayloadJson.Should().Be(payload);
    }

    private sealed class FakeClock(DateTime now) : IClock
    {
        public DateTime Now => now;
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<LogLevel> Levels { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }

    private sealed class FakeArchiveStorage : IWebhookArchiveStorage
    {
        public Dictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);
        public string? LastPutSha256Hex { get; private set; }
        public Exception? ThrowOnPut { get; set; }
        public bool CorruptReadBack { get; set; }

        public Task PutAsync(string objectKey, byte[] utf8Bytes, string sha256Hex, CancellationToken cancellationToken)
        {
            if (ThrowOnPut is not null)
                throw ThrowOnPut;
            LastPutSha256Hex = sha256Hex;
            Objects[objectKey] = utf8Bytes.ToArray();
            return Task.CompletedTask;
        }

        public Task<WebhookArchiveObjectResult?> GetAsync(string objectKey, CancellationToken cancellationToken)
        {
            if (!Objects.TryGetValue(objectKey, out var bytes))
                return Task.FromResult<WebhookArchiveObjectResult?>(null);

            if (CorruptReadBack)
                return Task.FromResult<WebhookArchiveObjectResult?>(new WebhookArchiveObjectResult("{\"corrupt\":true}"u8.ToArray(), null));

            return Task.FromResult<WebhookArchiveObjectResult?>(new WebhookArchiveObjectResult(bytes.ToArray(), null));
        }
    }

    private sealed class FakeArchiveStore : IWebhookArchiveStore
    {
        private readonly Dictionary<Guid, (WebhookArchiveManifest Manifest, DateTime ReceivedAt)> _rows = new();

        public FakeArchiveStore(WebhookArchiveManifest manifest, DateTime receivedAt)
        {
            _rows[manifest.EventId] = (manifest, receivedAt);
        }

        public void Add(WebhookArchiveManifest manifest, DateTime receivedAt) =>
            _rows[manifest.EventId] = (manifest, receivedAt);

        public WebhookArchiveManifest Get(Guid eventId) => _rows[eventId].Manifest;

        public Task<IReadOnlyList<WebhookArchiveCandidate>> FindEligibleHotAsync(
            DateTime receivedBefore, int limit, CancellationToken cancellationToken)
        {
            IReadOnlyList<WebhookArchiveCandidate> candidates = _rows.Values
                .Where(r => r.Manifest.ArchiveState == "Hot" && r.Manifest.PayloadJson != null && r.ReceivedAt < receivedBefore)
                .Take(limit)
                .Select(r => new WebhookArchiveCandidate(
                    r.Manifest.EventId, r.Manifest.ProviderName, r.ReceivedAt,
                    r.Manifest.PayloadJson!, r.Manifest.RawContentHash))
                .ToList();
            return Task.FromResult(candidates);
        }

        public Task<bool> MarkUploadingAsync(Guid eventId, string rawContentHash, DateTime attemptAt,
            CancellationToken cancellationToken)
        {
            var entry = _rows[eventId];
            if (entry.Manifest.ArchiveState != "Hot") return Task.FromResult(false);
            _rows[eventId] = (entry.Manifest with
            {
                ArchiveState = "Uploading",
                RawContentHash = entry.Manifest.RawContentHash ?? rawContentHash
            }, entry.ReceivedAt);
            return Task.FromResult(true);
        }

        public Task MarkArchivedAsync(Guid eventId, string objectKey, string contentHash, DateTime archivedAt,
            CancellationToken cancellationToken)
        {
            var entry = _rows[eventId];
            _rows[eventId] = (entry.Manifest with
            {
                ArchiveState = "Archived",
                PayloadJson = null,
                ArchiveObjectKey = objectKey,
                ContentHash = contentHash,
                ArchivedAt = archivedAt
            }, entry.ReceivedAt);
            return Task.CompletedTask;
        }

        public Task RevertToHotAsync(Guid eventId, CancellationToken cancellationToken)
        {
            var entry = _rows[eventId];
            _rows[eventId] = (entry.Manifest with { ArchiveState = "Hot" }, entry.ReceivedAt);
            return Task.CompletedTask;
        }

        public Task<WebhookArchiveManifest?> GetManifestAsync(Guid eventId, CancellationToken cancellationToken) =>
            Task.FromResult(_rows.TryGetValue(eventId, out var entry) ? entry.Manifest : null);
    }
}
