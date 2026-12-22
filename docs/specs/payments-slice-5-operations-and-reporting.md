# Payments Slice 5 — Operations and Reporting Specification

**Status:** Grilled & approved for implementation planning (2026-12-22).
**Parents:** [`plans/payments/design.md`](../../plans/payments/design.md) (§11 Slice 5), [`plans/payments/requirement.md`](../../plans/payments/requirement.md), [`plans/payments/database.md`](../../plans/payments/database.md) (§3.13, §3.14, §3.17, §3.18, §3.21, §3.22, §7, §16), [`plans/payments/transaction_flows.md`](../../plans/payments/transaction_flows.md) (§7.5, §8, §10), [`plans/payments/sham_cash_payments_transaction_flows.md`](../../plans/payments/sham_cash_payments_transaction_flows.md) (§8), [`docs/Permissions.md`](../Permissions.md), [`GLOSSARY.md`](../../GLOSSARY.md), and [`docs/adr/0015-pre-scrubbed-90-day-webhook-archive.md`](../adr/0015-pre-scrubbed-90-day-webhook-archive.md).

---

## Problem Statement

Slices 1–4 delivered the financial kernel, source-aware Courses access, ShamCash exact invoices, and Stripe Adaptive Pricing/refunds/disputes/payouts. However, the Platform still cannot safely settle Academy payables under policy holds and maker/checker controls, execute manual Ledger adjustments, manage stricter per-Academy risk overrides, serve the five partitioned MVP analytics queries from refreshed `ProductDailyPurchases` projections, run automated non-provider reconciliation checks, archive/scrub aging `WebhookEventPayloads` into S3 with verified lifecycle expiration, monitor operational tripwires via OpenTelemetry/CloudWatch, or prove PITR recovery and §16.6 PostgreSQL performance thresholds.

---

## Scope & Boundaries

### In Scope
- **Backend API, Domain, Application, Workers, Scripts, Docs, and Synth-only C# CDK:**
  1. Additive Slice 5 SQL migration (`20261223000000_Slice5OperationsAndReporting.sql`).
  2. `SettlementPolicy`, `SettleableBalance` derivation, `AcademyProviderRiskOverrides` CRUD, and manual/out-of-band maker/checker `Settlement` lifecycle (Stripe bank wire & ShamCash wallet transfer confirmation).
  3. `PaymentReviewCaseType.ManualCorrection` maker/checker workflow (`payments:AdjustLedger`, ProviderAccount-scoped balanced `AdjustmentLines`).
  4. `ProductDailyPurchases` periodic UTC-day refresh worker + on-demand slice rebuild endpoint/command (including `DisputeWon` negative daily netting).
  5. All 5 MVP analytics query endpoints partitioned by `(ProviderAccountId, SettlementCurrency)` + reconciliation dashboard summary endpoint.
  6. Scheduled non-overlapping reconciliation runner for `LedgerInternal`, `MirrorVsCourses`, `StaleSessions`, `UnappliedReceipts`, and `NegativePayables`.
  7. Pre-scrubbed S3 webhook payload archiver (`IWebhookArchiveStorage` port, `RawContentHash` + `ContentHash`, `ArchiveAfterDays = 30`, `ChecksumSHA256`, `ArchiveReader` with `410 Gone` past 90d vs `Critical` + `500` inside 90d) + hot-only `redact_webhook_pii` verification.
  8. OpenTelemetry meters, health checks, structured logs, synth-only C# CDK (`StorageStack` archive bucket + `PaymentsObservabilityStack` SNS/CloudWatch alarms), parameterized §16.6 PostgreSQL benchmark harness, backup/restore rehearsal script + Testcontainers test, and ops runbooks/release-gate visibility.

### Out of Scope
- Frontend UI pages in `src/alphazero-frontend/` (separate track consuming Slice 5 OpenAPI contracts).
- Programmatic outbound ShamCash wallet transfers (all Settlements are manual/out-of-band confirmation).
- Cold-storage PII rewrite/tombstone erasure pipeline (unnecessary per ADR-0015 — cold S3 objects are PII-scrubbed pre-upload and expire after 90 days).
- Creating a new CDK RDS `DatabaseInstance` or running `cdk deploy` to production (deferred to infra/Gate 2 rollout once OTel-to-CloudWatch export wiring is live).
- Legal sign-off for the merchant-of-record model (tracked in `TODOS.md` as an external go-live gate).
- Table partitioning or `LedgerBalanceCheckpoints` (gated on failing §16.6 benchmark thresholds).

---

## Key Architectural Decisions

1. **Additive Slice 5 SQL Migration (`20261223000000_Slice5OperationsAndReporting.sql`):**
   - `Settlements`: add partial unique index `UQ_Settlements_ProviderTransactionId ON "Payments"."Settlements" ("ProviderTransactionId") WHERE "ProviderTransactionId" IS NOT NULL` to guarantee race-safe single-use outgoing wallet movement linkage.
   - `ProviderCurrencyRoutes`: add `CHECK ("DisputeHoldDays" >= "ShortHoldDays")` (`CK_ProviderCurrencyRoutes_HoldOrder`).
   - `guard_risk_override()`: extend trigger to enforce `COALESCE(NEW."DisputeHoldDays", defaults."DisputeHoldDays") >= COALESCE(NEW."ShortHoldDays", defaults."ShortHoldDays")` in addition to strengthening defaults.
   - `WebhookEventPayloads`: add nullable `"RawContentHash" varchar(64)` with `CHECK ("RawContentHash" IS NULL OR "RawContentHash" ~ '^[0-9a-f]{64}$')`; extend `guard_webhook_payload()` to keep `RawContentHash` immutable once set and allow setting it during `Hot -> Uploading` / `Uploading -> Archived`.
   - `PaymentReviewCases`: add nullable `"AdjustmentLines" jsonb` with `CHECK (("Type" = 'ManualCorrection') = ("AdjustmentLines" IS NOT NULL))`; extend `guard_review_case()` to keep `AdjustmentLines` immutable after insert.
   - Register migration ID in `PaymentsSqlMigrationRunner.cs` and update `PaymentsSchemaTests.cs`.

2. **SettlementPolicy & Settleable Balance (Domain, I/O-Free):**
   - Formula (floored at `0`, computed in ISO minor units of `SettlementCurrency`):
     - `LedgerBalance` (Σ credits − Σ debits on exact `AcademyPayable` account)
     - `− Σ` Academy-payable leg of `Pending` `Refund` rows (`Refund.Amount − ROUND(Refund.Amount × Purchase.CommissionShare)`)
     - `− Σ` non-overlapping holds over each capture's **net remaining (unrefunded & undisputed) Academy-payable leg**:
       - `100%` if age `< ShortHoldDays`
       - `100%` if ShamCash route (`RequiresDailyReconciliation = true`) and `capture.PaidAt > lastSyncedUntil` (uncovered capture — does **not** zero already-reconciled funds)
       - `effectiveReserveRate` if age `>= ShortHoldDays` and age `< DisputeHoldDays` (`DisputeHoldDays >= ShortHoldDays`)
       - `0%` if age `>= DisputeHoldDays`
     - `− Σ` remaining Academy-payable leg of Purchases with an open `RefundRequest` (`RemainingRefundable − ROUND(RemainingRefundable × CommissionShare)`)
   - **ShamCash account-level full block (`SettleableBalance = 0`):** applies **only** when `ProviderAccount.Status = Degraded` (or `Disabled`), an unresolved `Critical` `BalanceDrift` finding exists, or no successful `LedgerVsProvider` run has `SyncedUntil >= UtcNow - DailyReconciliationStalenessHours` (default `48h`, configurable via `Payments:Settlement:DailyReconciliationStalenessHours`; CloudWatch warning alarm at `24h`).
   - **Effective risk parameters:** `MAX(route, override)` per field (with `override` sparse/nullable and `DisputeHoldDays >= ShortHoldDays`).
   - **Source account proof:**
     - `ProviderAsset` source (e.g., ShamCash Wallet): `RecordSettlement` **requires** a confirmed, unlinked outgoing `ProviderTransactionId` matching `(ProviderAccountId, Amount, Currency)`, protected by `UQ_Settlements_ProviderTransactionId` + row lock.
     - `Bank` / `Cash` source (e.g., Stripe after `ProviderPayout`): `RecordSettlement` **forbids** `ProviderTransactionId` (`NULL`) and requires `ExternalReference` + `EvidenceReference`.

3. **Maker/Checker `Settlement` Lifecycle (`PaymentReviewCaseType.Settlement`):**
   - `OpenSettlementReview` (`payments:RecordSettlement`): validates exact Academy `TenantId`, `ProviderAccountId`, `PayableAccountId` (`Role = AcademyPayable`), same-currency `SourceAccountId` (`ProviderAsset` for same account or provider-neutral `Bank`/`Cash`), `DestinationSnapshot`, `Amount > 0` (minor-unit valid), and `EvidenceReference`. One in-flight Settlement case per payable (existing partial unique index).
   - `DecidePaymentReview` (`payments:ApproveReview`, `ApprovedByUserId != OpenedByUserId`): locks exact `PayableAccount` `FOR NO KEY UPDATE`, validates `SettlementPolicy` + `Amount <= SettleableBalance`, commits `Approved` intent (no Ledger write yet).
   - `RevalidateSettlementIntent` (immediate pre-transfer check under payable lock): returns stale/blocked if balance, policy, reconciliation gate, or account/currency changed since approval (ops halts before executing external transfer and re-approves).
   - `RecordSettlement` (`payments:RecordSettlement`, `RecordedByUserId != ApprovedByUserId`): validates `ExternalReference`, `EvidenceReference`, and `SourceAccount` proof rules. Locks case + `PayableAccount` `FOR NO KEY UPDATE`, recomputes `SettleableBalance` for comparison, inserts immutable `Settlement`, posts `Dr AcademyPayable / Cr SourceAccount` via `post_ledger_entry`, marks case `Resolved`, and appends `PaymentsAuditLogs`. If confirmed cash moved after payable facts changed, **still books the confirmed Settlement once** (allowing negative payable) and emits a `Critical` `StaleSettlement` reconciliation finding rather than hiding moved cash.

4. **`ManualCorrection` (`PaymentReviewCaseType.ManualCorrection`):**
   - Maker (`payments:OpenReview` or `payments:AdjustLedger`) submits `ProviderAccountId`, `TenantId`, `Amount`, `Currency`, `EvidenceReference`, and `AdjustmentLines` (≥2 lines, positive minor-unit amounts, exact debit = credit balance, all accounts belong to `(TenantId, ProviderAccountId, Currency)` — **no** provider-neutral `Bank`/`Cash` accounts, preserving `validate_ledger_line()`).
   - Checker (`payments:ApproveReview`, `!= OpenedByUserId`) approves the case without moving money.
   - Resolver (`payments:AdjustLedger`) calls `post_ledger_entry` with `LedgerEntryType.ManualAdjustment` and the exact immutable `AdjustmentLines`, resolves the case, and audits atomically.

5. **`AcademyProviderRiskOverrides` API & Domain:**
   - `GET /payments/providers/routes/{RouteId}/risk-overrides` & `PUT /payments/tenants/{TenantId}/routes/{RouteId}/risk-overrides` (`payments:ManageAcademySettings`): enforces sparse stricter-only policy (`>= route defaults`) and `effectiveDisputeHoldDays >= effectiveShortHoldDays`, audited in `PaymentsAuditLogs`.

6. **Analytics Projection (`ProductDailyPurchases`) & 5 MVP Queries:**
   - **Refresh Worker (`ProductDailyPurchasesRefreshWorker`):** dark-safe/configurable sliding UTC-day window (default last `3` days + dirty/unsettled watermark catch-up) plus on-demand `RebuildProductDailyPurchases` command/endpoint (`POST /payments/analytics/rebuild`). Delete + insert per `(TenantId, ProviderAccountId, Day)` slice inside a single transaction.
   - **Attribution rules:**
     - Captures (`Capture` / `ApplyUnappliedFunds`) bucket by `("PaidAt" AT TIME ZONE 'UTC')::date` into `PurchaseCount`, `GrossAmount`, `CommissionAmount`, `NetAcademyAmount`.
     - Reversals (`RefundReversal` / `DisputeLoss`) bucket by reversal entry UTC day into `RefundCount` (+1), `RefundedGrossAmount`, `RefundedCommissionAmount`, `RefundedNetAcademyAmount` sourced from the entry's **own Ledger lines** (`AcademyPayable` + `PlatformRevenue` legs only, excluding `ProviderFees`).
     - **`DisputeWon` reinstatements** bucket by reinstatement entry UTC day as **negative** `RefundedGrossAmount`, `RefundedCommissionAmount`, `RefundedNetAcademyAmount` (AcademyPayable + PlatformRevenue legs only), leaving `RefundCount` unchanged so cumulative `Gross − Refunded*` across days reconciles exactly to the Ledger without mutating closed past days.
   - **5 MVP Endpoints (no cross-account / cross-currency totals anywhere!):**
     1. `GET /payments/analytics/revenue` (day / Academy / Product partitioned by `ProviderAccountId` + `SettlementCurrency`).
     2. `GET /payments/analytics/transactions` + `GET /payments/analytics/transactions/{PurchaseId}` drill-down (joins `ProviderTransaction`, `LedgerEntries`, `WebhookEvents` metadata/manifest, `Refunds`, `Disputes`, `PaymentsAuditLogs`).
     3. `GET /payments/analytics/refund-rate` (explicit provider capability & cohort semantics; excludes unapplied returns).
     4. `GET /payments/analytics/top-products` (ranked strictly within one `ProviderAccountId` + `SettlementCurrency` partition).
     5. `GET /payments/analytics/settlement-position` (live `SettleableBalance` breakdown: Ledger balance, pending refunds, open requests, short hold, rolling reserve, ShamCash uncovered hold / stale block, settled-to-date, last Settlement).
   - Both Academy-scoped (`payments:ViewAnalytics`, tenant-filtered) and Platform-scoped (`payments:ViewPlatformAnalytics`) views preserve partition boundaries.

7. **Scheduled Non-Provider Reconciliation Runner:**
   - Non-overlapping dark-safe `ReconciliationSchedulerWorker` (matching `StripeSyncWorker` pattern) running:
     - `LedgerInternal` (double-entry balance check, orphan/unlinked movements, semantic entry presence, minor units).
     - `MirrorVsCourses` (cross-module drift check via Courses query seam; Critical if a `Sellable` Product mismatches source availability).
     - `StaleSessions` (flags pending `CheckoutSession` rows past expiry/provider SLA).
     - `UnappliedReceipts` (ages open unapplied movements / cases; verifies `UnappliedFunds` Ledger balance matches explained movements).
     - `NegativePayables` (detects any `AcademyPayable < 0` clawback and raises `Critical` finding).
   - Summary dashboard endpoint `GET /payments/reconciliation/summary` returns last run status/age/watermark per `ReconciliationRunKind` + open finding counts by severity and kind.

8. **Pre-Scrubbed S3 Webhook Archive & `ArchiveReader` (ADR-0015):**
   - `IWebhookArchiveStorage` port in `Payments.Application` (`PutAsync(key, utf8Bytes, sha256Hex, ct)`, `GetAsync(key, ct)`), implemented in `Payments.Infrastructure` via AWS S3 (`PutObjectRequest` with `ChecksumSHA256`) + deterministic in-memory/fake implementation for unit/integration tests.
   - `WebhookPiiScrubber` (shared deterministic scrubber matching `redact_sensitive_jsonb` keys plus IP keys: `email`, `name`, `billing_details`, `shipping_details`, `phone`, `last4`, `sender_name`, `sender_address`, `peer_address`, `ip`, `ip_address`, `client_ip`).
   - `WebhookArchiveWorker`: selects `Hot` rows older than `Payments:Archive:ArchiveAfterDays` (default `30`), transitions `Hot -> Uploading` (with `LastArchiveAttemptAt` + `RawContentHash`), scrubs JSON, computes `ContentHash`, uploads to deterministic key `payments/webhooks/{provider}/{yyyy}/{MM}/{dd}/{eventId:D}.json` with `ChecksumSHA256`, reads back & verifies SHA-256, then transitions `Uploading -> Archived` clearing `Payload = NULL` inside one DB transaction. Failure resets `Uploading -> Hot` leaving `Payload` intact and logs/increments alert counter.
   - `IWebhookArchiveReader` + admin endpoint `GET /payments/webhooks/{EventId}/payload` (`payments:RunReconciliation`):
     - `Hot`/`Uploading`/`Redacted` -> returns DB `Payload`.
     - `Archived` -> fetches & hash-verifies S3 object.
       - If `NoSuchKey` **and** `UtcNow > ArchivedAt + RetentionDays (90d)` -> leaves `ArchiveState = 'Archived'` and returns **`410 Gone`** (`WebhookPayload.ArchiveExpired`) with manifest metadata (`ArchiveObjectKey`, `ContentHash`, `RawContentHash`, `ArchivedAt`).
       - If `NoSuchKey` **within** active 90d window -> logs `Critical`, increments missing-object metric, and returns **`500 Internal Server Error`** (`WebhookPayload.ArchiveObjectMissing`).
   - Integration test proves `redact_webhook_pii(p_user_id, p_actor_id)` scrubs `Hot` rows cleanly with `ReconciliationRuns(Kind='PiiErasure')` + `PaymentsAuditLogs` while never touching `Archived` S3 objects.

9. **Observability, Synth-Only C# CDK, Benchmark Gate, Restore Rehearsal & Runbooks:**
   - **OpenTelemetry (`AlphaZero.Payments` Meter + HealthChecks):** counters/histograms/gauges for webhook ingest latency, stuck/failed webhooks, archive upload failures, archive missing-within-90d errors, reconciliation run duration/age/staleness (per kind & provider), critical findings (`BalanceDrift`, `UnappliedCaptureDispute`, `StaleSettlement`, `NegativePayable`), lock-wait / trigger failures, and analytics rebuild duration.
   - **C# CDK (synth-only, verified via `cdk synth` + template assertions — NO `cdk deploy`):**
     - `StorageStack`: dedicated private `PaymentsWebhookArchiveBucket` (SSE-KMS/S3 encryption, versioning, block public access, Object Lock Governance mode `90d` gated by a `enableObjectLock` toggle for non-prod teardown, lifecycle `Expiration = 90d`, `NoncurrentVersionExpiration = 7d`, `ExpiredObjectDeleteMarker = true`, bucket policy denying unencrypted transport) + `CfnOutput`.
     - New `PaymentsObservabilityStack`: SNS alarms topic + CloudWatch alarms (reconciler failures, `Critical` `UnappliedCaptureDispute` / `BalanceDrift`, ShamCash reconciliation watermark lag **24h warning**, missing archive object inside 90d, stuck webhook backlog, optional parameterized RDS health alarms when `rdsInstanceIdentifier` CDK context is provided — does **not** create a duplicate RDS instance).
   - **§16.6 Benchmark Harness:** parameterized PostgreSQL benchmark fixture/runner (CI-safe smoke tier + full 30-day @ 10× assumed peak day baseline tier) measuring all 7 §16.6 paths (p50/p95 + table/index bytes + working set) with interleaved base runs and a markdown report template explicitly flagging baseline forecast assumptions pending Product confirmation.
   - **Backup/Restore Rehearsal:** runnable `scripts/payments/restore-rehearsal.sh` + automated Testcontainers restore test executing `pg_dump` -> fresh DB restore -> `LedgerInternal` reconciliation pass criterion + `WebhookEventPayloads` manifest verification.
   - **Ops Runbooks & Gate Checklist:** `docs/runbooks/payments-operations.md` covering incident ladder (provider report → archive → `ProviderTransactions` → Ledger), ShamCash/Stripe degradation & recovery, stale settlement / negative payable handling, RDS PITR `BackupRetention` (`≥ 7d`, target `35d`) pre-deploy checklist, external legal/compliance gates (`TODOS.md`), and API audit doc update (`docs/api-audit/08-payments-slice5.md`).

---

## Testing Decisions

- **Unit & Architecture tests (`Payments.UnitTests`):** `SettlementPolicy` (non-overlapping holds, net remaining leg, floor at 0, ShamCash per-capture uncovered hold vs 48h full SLA block, overrides strictly strengthening defaults & `DisputeHoldDays >= ShortHoldDays`), `ManualCorrection` balanced-line validation, `WebhookPiiScrubber` parity with SQL `redact_sensitive_jsonb` + IP fields, `ArchiveReader` (`410` expired vs `500` missing inside 90d), `PaymentsArchitectureTests` (no AWS SDK leak into `Domain`/`Application`/`Presentation`, internal phase isolation).
- **PostgreSQL Integration & Concurrency tests (`Payments.Tests.Integration`):**
  - Additive Slice 5 migration schema/constraint/trigger tests (`UQ_Settlements_ProviderTransactionId`, `CK_ProviderCurrencyRoutes_HoldOrder`, `guard_risk_override`, `RawContentHash` immutability, `AdjustmentLines` coherence/immutability).
  - Maker/checker `Settlement` tests: same-actor rejected, stale pre-transfer revalidation, `ProviderAsset` missing/reused `ProviderTransactionId` race rejected, `Bank`/`Cash` with `ProviderTransactionId` rejected, post-approval balance drop still books confirmed transfer with negative payable + `Critical` `StaleSettlement` finding.
  - `ManualCorrection` E2E: balanced posting, `Bank`/`Cash` rejected, immutable `AdjustmentLines`, deferred trigger verified.
  - `ProductDailyPurchases` + **Capture → `DisputeLoss` → `DisputeWon` across 3 separate UTC days** verifying negative daily `Refunded*Amount`, unchanged `RefundCount`, and cumulative `Gross − Refunded* == Ledger` net.
  - All 5 analytics endpoints verifying **zero** cross-account/cross-currency mixing, Academy tenant isolation vs Platform view.
  - Scheduled reconciliation checks (`LedgerInternal`, `MirrorVsCourses`, `StaleSessions`, `UnappliedReceipts`, `NegativePayables`).
  - Archive worker failure-preserves-hot-JSON, idempotent retry, `ChecksumSHA256` read-back verification, `410` past 90d vs `500` + `Critical` inside 90d, and hot-only `redact_webhook_pii`.
  - Automated Testcontainers `pg_dump` / restore -> `LedgerInternal` pass rehearsal test.
- **CDK Synth Verification:** `dotnet build infrastructure/AlphaZero.Cdk && npx cdk synth` verifying `AlphaZeroStorageStack` (Object Lock Governance 90d, lifecycle 90d + `NoncurrentVersionExpiration` + `ExpiredObjectDeleteMarker`, public access block, encryption) and `AlphaZeroPaymentsObservabilityStack` (SNS + alarms, optional RDS param).
- **Benchmark Gate:** CI-safe tier in test/script + full §16.6 report command documenting p50/p95 vs thresholds.

---

## Further Notes

- External go-live gates (legal sign-off on merchant-of-record manual settlements, real Product 12-month volume forecast, Stripe Live compliance, ShamCash sandbox/prod credentials, and `cdk deploy` with OTel-to-CloudWatch export) remain explicitly tracked as release gates, not silently marked passed.
