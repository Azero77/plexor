# Pre-scrub PII before S3 webhook archival and expire cold objects after 90 days

**Status:** accepted (2026-12-22)

## Context

`plans/payments/database.md` originally assumed `WebhookEventPayloads` would retain raw provider webhook JSON in cold storage for 7 years and therefore required a separate cold-archive PII erasure workflow (fetch, redact, rewrite/tombstone, re-hash, and run a migration-owned `Archived -> Redacted` manifest transition) whenever a user submitted an erasure request. In practice, Stripe and ShamCash webhooks contain buyer PII (email, name, billing/shipping details, phone, card `last4`, sender names/addresses, IP), while the authoritative financial truth already lives indefinitely inside immutable `Purchases`, `ProviderTransactions`, `LedgerEntries`, `LedgerLines`, `Refunds`, `Disputes`, and `Settlements` rows, and Stripe itself retains charge/customer records for disputes.

Keeping raw PII in immutable Object Lock cold storage forces complex rewrite/tombstone erasure infrastructure that contradicts WORM immutability and adds ongoing compliance exposure.

## Decision

1. **Scrub before upload:** When the Slice 5 archive worker moves a `WebhookEventPayloads` row older than `ArchiveAfterDays` (default `30` days, configurable via `Payments:Archive`) from `Hot` to `Archived`, it first runs the canonical PII scrubber (`email`, `name`, `billing_details`, `shipping_details`, `phone`, `card.last4`, `sender_name`, `sender_address`, `peer_address`, IP fields) before uploading the scrubbed UTF-8 JSON to the dedicated private S3 archive bucket.
2. **Dual hash manifest:** An additive Slice 5 column `RawContentHash` (`varchar(64)`, nullable, immutable once set) stores the lowercase SHA-256 of the pre-scrub raw payload, while `ContentHash` stores the lowercase SHA-256 of the scrubbed UTF-8 JSON bytes uploaded to S3 (used for `PutObject` `ChecksumSHA256` and read-back verification).
3. **90-day S3 immutability + lifecycle expiration:** The dedicated archive bucket enables S3 Object Lock in **Governance mode** with a 90-day default retention (toggleable for non-prod bucket teardown), paired with a 90-day lifecycle expiration, `NoncurrentVersionExpiration` (e.g., 7 days), and `ExpiredObjectDeleteMarker = true` so versioned objects actually purge after the lock lapses. Total default retention is `30d hot + 90d scrubbed S3 = 120d`.
4. **Hot-only erasure path:** Because cold storage contains zero PII, user erasure requests only need to invoke `"Payments".redact_webhook_pii(p_user_id, p_actor_id)` against `Hot` PostgreSQL rows. No cold-object rewrite/tombstone worker or `Archived -> Redacted` manifest transition is required.
5. **Expired vs. missing object handling:** `ArchiveState` stays `'Archived'` after day 90 and the manifest row is retained permanently. If `ArchiveReader` receives `NoSuchKey` **past** the 90-day retention window (`UtcNow > ArchivedAt + 90 days`), it returns `410 Gone` (`WebhookPayload.ArchiveExpired`) with the preserved manifest (`ArchiveObjectKey`, `ContentHash`, `RawContentHash`, `ArchivedAt`). If `NoSuchKey` occurs **inside** the active 90-day window, it logs `Critical`, emits a reconciliation/alert signal, and returns `500 Internal Server Error` (never `410 Gone`).

## Consequences

- Eliminates cold-storage PII compliance risk and removes the need for a cold-object rewrite/tombstone erasure pipeline.
- Cold objects remain truly WORM-immutable inside S3 Object Lock for 90 days, enabling deterministic read-back hash verification during recent incident investigations.
- Raw buyer PII in webhook bodies is intentionally discarded after `ArchiveAfterDays` (default 30 days) — acceptable because Ledger/Purchase/ProviderTransaction records hold all financial facts and providers retain authoritative dispute/customer records.
- Requires updating `plans/payments/database.md` §3.17, §16.2, and §16.3 to reflect the 120-day pre-scrubbed archive policy instead of 7-year raw cold retention.
