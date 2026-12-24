# API Audit: Payments Module — Slice 5 (15 Endpoints)

This audit covers all new Slice 5 FastEndpoints introduced under `src/alphazero-api/Modules/Payments/Presentation/Endpoints/`.

> **Partitioning Invariant:** All analytics endpoints strictly partition results by `(ProviderAccountId, SettlementCurrency)`. Cross-account and cross-currency totals are never emitted.

---

## T1 — Academy Provider Risk Overrides (2 Endpoints)

### 1. `PUT /payments/tenants/{TenantId:guid}/routes/{RouteId:guid}/risk-overrides`
- **Permission:** `payments:ManageAcademySettings`
- **Purpose:** Upsert sparse stricter-only risk overrides (`ShortHoldDays`, `ReserveRate`, `DisputeHoldDays`) for an Academy on a `ProviderCurrencyRoute`.
- **Validation & Domain Rules:**
  - Effective values must be `>= route defaults` (`guard_risk_override()` DB trigger + domain policy).
  - Effective `DisputeHoldDays >= effective ShortHoldDays`.
  - Audited in `PaymentsAuditLogs`.
- **Common Errors:** `400` / `422` validation failure (weakening default or invalid hold ordering), `404` route not found.

### 2. `GET /payments/providers/routes/{RouteId:guid}/risk-overrides`
- **Permission:** `payments:ManageAcademySettings`
- **Purpose:** List configured per-Academy risk overrides for a given `ProviderCurrencyRoute`.
- **Common Errors:** `404` route not found.

---

## T2 — Manual Maker/Checker Settlements (3 Endpoints)

### 3. `POST /payments/settlements/review-cases` (`OpenSettlementReviewEndpoint`)
- **Permission:** `payments:OpenReview`
- **Purpose:** Open a `PaymentReviewCaseType.Settlement` review case (Maker step).
- **Validation:** Exact Academy `TenantId`, `ProviderAccountId`, `PayableAccountId` (`AcademyPayable`), same-currency `SourceAccountId` (`ProviderAsset` or provider-neutral `Bank`/`Cash`), `DestinationSnapshot`, `Amount > 0` (minor-unit valid), and `EvidenceReference`.
- **Concurrency:** Enforced by partial unique index (one in-flight Settlement case per payable).

### 4. `POST /payments/settlements/review-cases/{caseId}/revalidate` (`RevalidateSettlementIntentEndpoint`)
- **Permission:** `payments:RecordSettlement`
- **Purpose:** Immediate pre-transfer revalidation under `FOR NO KEY UPDATE` lock on the payable account. Flags if balance, policy, reconciliation gate, or account/currency changed since approval.

### 5. `POST /payments/settlements/review-cases/{caseId}/record` (`RecordSettlementEndpoint`)
- **Permission:** `payments:RecordSettlement` (`RecordedByUserId == OpenedByUserId` && `RecordedByUserId != ApprovedByUserId`)
- **Maker/Checker Constraint:** Enforced by both `RecordSettlementHandler` (`Settlement.RecorderMustBeMaker` / `Settlement.MakerCheckerViolation`) and the PostgreSQL trigger `validate_settlement_insert()`. Only the maker who opened the case may record it after a different checker approves it.
- **Purpose:** Record confirmed out-of-band settlement transfer (bank wire or ShamCash wallet movement), post `Dr AcademyPayable / Cr SourceAccount`, resolve case, and audit atomically.
- **Source Account Proof:**
  - `ProviderAsset` source: requires confirmed, unlinked outgoing `ProviderTransactionId` (`UQ_Settlements_ProviderTransactionId`).
  - `Bank`/`Cash` source: forbids `ProviderTransactionId` (`NULL`); requires `ExternalReference` + `EvidenceReference`.
- **Stale Cash Handling:** If confirmed cash moved after payable dropped, still books once (allowing negative payable) and emits a `Critical` `StaleSettlement` finding + telemetry counter.

---

## T3 — Manual Ledger Corrections (1 Endpoint)

### 6. `POST /payments/reviews/{caseId:guid}/resolve-adjustment`
- **Permission:** `payments:AdjustLedger`
- **Purpose:** Resolve an approved `ManualCorrection` review case by posting `LedgerEntryType.ManualAdjustment` with the case's exact immutable balanced `AdjustmentLines`.
- **Constraints:** `>= 2` lines, positive minor-unit amounts, exact debit = credit, all accounts scoped to `(TenantId, ProviderAccountId, Currency)` (no provider-neutral `Bank`/`Cash`).

---

## T4 — Analytics Projections & Queries (7 Endpoints)

### 7. `POST /payments/analytics/rebuild`
- **Permission:** `payments:RunReconciliation`
- **Purpose:** Trigger on-demand `ProductDailyPurchases` slice rebuild for a UTC-day range (optionally scoped to `TenantId` and `ProviderAccountId`).

### 8. `GET /payments/analytics/revenue`
- **Permission:** `payments:ViewAnalytics` (Academy-scoped) / `payments:ViewPlatformAnalytics` (Platform-scoped)
- **Purpose:** Daily / Academy / Product revenue summary partitioned by `(ProviderAccountId, SettlementCurrency)`.

### 9. `GET /payments/analytics/transactions`
- **Permission:** `payments:ViewAnalytics` / `payments:ViewPlatformAnalytics`
- **Purpose:** Paginated transaction listing partitioned by `(ProviderAccountId, SettlementCurrency)`.

### 10. `GET /payments/analytics/transactions/{PurchaseId:guid}`
- **Permission:** `payments:ViewAnalytics` / `payments:ViewPlatformAnalytics`
- **Purpose:** Transaction drill-down joining `ProviderTransaction`, `LedgerEntries`, `WebhookEvents` metadata/manifest, `Refunds`, `Disputes`, and `PaymentsAuditLogs`.

### 11. `GET /payments/analytics/refund-rate`
- **Permission:** `payments:ViewAnalytics` / `payments:ViewPlatformAnalytics`
- **Purpose:** Cohort refund-rate report with explicit provider capability metadata (excludes unapplied returns).

### 12. `GET /payments/analytics/top-products`
- **Permission:** `payments:ViewAnalytics` / `payments:ViewPlatformAnalytics`
- **Purpose:** Top-selling products ranked strictly within a single `(ProviderAccountId, SettlementCurrency)` partition.

### 13. `GET /payments/analytics/settlement-position`
- **Permission:** `payments:ViewAnalytics` / `payments:ViewPlatformAnalytics`
- **Purpose:** Live `SettleableBalance` breakdown (Ledger balance, pending refunds, open refund requests, short hold, rolling reserve, ShamCash uncovered hold / stale block, settled-to-date, last settlement).

---

## T5 — Reconciliation Dashboard (1 Endpoint)

### 14. `GET /payments/reconciliation/summary`
- **Permission:** `payments:RunReconciliation`
- **Purpose:** Returns last run status, age, and `SyncedUntilUtc` watermark per `ReconciliationRunKind`, plus open finding counts grouped by severity and kind.

---

## T6 — Pre-Scrubbed Webhook Payload Reader (1 Endpoint)

### 15. `GET /payments/webhooks/{EventId:guid}/payload`
- **Permission:** `payments:RunReconciliation`
- **Purpose:** Returns DB payload (`Hot`/`Uploading`/`Redacted`) or SHA-256-verified scrubbed S3 payload (`Archived`).
- **Errors:**
  - `404 Not Found` (`WebhookPayload.NotFound`)
  - `410 Gone` (`WebhookPayload.ArchiveExpired`) when `NoSuchKey` occurs **after** 90-day retention (returns preserved manifest metadata)
  - `500 Internal Server Error` (`WebhookPayload.ArchiveObjectMissing`) when `NoSuchKey` occurs **inside** the active 90-day retention window (logs `Critical`, increments `payments.webhook_archive.missing_active`)
  - `500 Internal Server Error` (`WebhookPayload.ArchiveCorrupted`) on SHA-256 mismatch
