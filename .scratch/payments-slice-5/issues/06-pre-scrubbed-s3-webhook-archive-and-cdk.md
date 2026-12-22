# 06: Pre-Scrubbed S3 Webhook Archive, ArchiveReader & StorageStack CDK

**What to build:** Implement ADR-0015 end-to-end: `IWebhookArchiveStorage` port + S3 adapter (`ChecksumSHA256`), shared `WebhookPiiScrubber`, `WebhookArchiveWorker` (`ArchiveAfterDays = 30`, `RawContentHash` + `ContentHash`), `IWebhookArchiveReader` + admin endpoint (`410 Gone` past 90d vs `Critical` + `500` inside 90d), hot-only `redact_webhook_pii` verification, and the dedicated private archive bucket in `AlphaZeroStorageStack` (synth-only).

**Blocked by:** 01

**Status:** ready-for-agent

- [ ] `WebhookPiiScrubber` deterministically strips `email`, `name`, `billing_details`, `shipping_details`, `phone`, `last4`, `sender_name`, `sender_address`, `peer_address`, `ip`, `ip_address`, and `client_ip` (matching SQL `redact_sensitive_jsonb` plus IP keys) while preserving IDs, amounts, currencies, timestamps, and statuses.
- [ ] `IWebhookArchiveStorage` lives in `Payments.Application`; AWS S3 implementation lives solely in `Payments.Infrastructure` (enforced by `PaymentsArchitectureTests`) and sends `ChecksumSHA256` on `PutObject`.
- [ ] `WebhookArchiveWorker` (configurable `Payments:Archive`, default `ArchiveAfterDays = 30`, `RetentionDays = 90`, dark-safe toggle):
  - Transitions `Hot -> Uploading` stamping `LastArchiveAttemptAt` and immutable `RawContentHash` (pre-scrub SHA-256).
  - Scrubs JSON, computes `ContentHash` (scrubbed UTF-8 SHA-256), uploads to deterministic key `payments/webhooks/{provider}/{yyyy}/{MM}/{dd}/{eventId:D}.json`, reads back & verifies SHA-256, then transitions `Uploading -> Archived` clearing `Payload = NULL` in one transaction.
  - On upload/verification failure, reverts `Uploading -> Hot` leaving `Payload` intact and emits failure telemetry.
- [ ] `GET /payments/webhooks/{EventId:guid}/payload` (`payments:RunReconciliation`) via `IWebhookArchiveReader`:
  - Returns DB `Payload` for `Hot`/`Uploading`/`Redacted`.
  - Downloads and hash-verifies S3 object for `Archived`.
  - On `NoSuchKey` **past** `ArchivedAt + 90 days`: leaves `ArchiveState = 'Archived'` and returns **`410 Gone`** (`WebhookPayload.ArchiveExpired`) with manifest metadata (`ArchiveObjectKey`, `ContentHash`, `RawContentHash`, `ArchivedAt`).
  - On `NoSuchKey` **within** active 90-day window: logs `Critical`, increments missing-object counter, and returns **`500 Internal Server Error`** (`WebhookPayload.ArchiveObjectMissing`).
- [ ] `StorageStack.cs` defines the private `PaymentsWebhookArchiveBucket` with encryption, versioning, block public access, HTTPS-only bucket policy, Object Lock **Governance mode (90d)** (behind an `enableObjectLock` toggle for non-prod teardown), lifecycle `Expiration = 90d`, `NoncurrentVersionExpiration = 7d`, `ExpiredObjectDeleteMarker = true`, and `CfnOutput`.
- [ ] Unit/integration tests cover scrubber parity, failure-preserves-hot-JSON, idempotent retry, `ChecksumSHA256` read-back, `410` vs `500` missing-object guardrail, hot-only `redact_webhook_pii`, and `PaymentsArchitectureTests`.
