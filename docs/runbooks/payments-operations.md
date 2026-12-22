# AlphaZero Payments Operations Runbook

**Scope:** Slice 5 Operations & Reporting (Stripe & ShamCash, Settlements, Manual Adjustments, Analytics, Reconciliation, Webhook Archive, PITR).
**Related:** [`payments-slice-5-operations-and-reporting.md`](../specs/payments-slice-5-operations-and-reporting.md), [`ADR-0015`](../adr/0015-pre-scrubbed-90-day-webhook-archive.md), [`plans/payments/database.md`](../../plans/payments/database.md) §16, [`TODOS.md`](../../TODOS.md).

---

## 1. Incident Truth Ladder

When investigating any discrepancy, always reconcile strictly in this order of authority:

1. **Provider transaction & balance reports** (Stripe Dashboard/API, ShamCash ledger/statement) — truth for what actually moved externally.
2. **Pre-scrubbed archived signed webhook payload** (`GET /payments/webhooks/{eventId}/payload` / S3 `alphazero-payments-webhook-archive-{env}`) — truth for what the provider sent (within `30d hot + 90d scrubbed S3 = 120d` window). Past day 90, expect `410 Gone` (`WebhookPayload.ArchiveExpired`) with preserved manifest hashes (`ContentHash`, `RawContentHash`, `ArchiveObjectKey`, `ArchivedAt`).
3. **`Payments.ProviderTransactions`** — immutable internal record of external movements.
4. **`Payments.LedgerEntries` / `Payments.LedgerLines`** — truth for what AlphaZero booked.

Never mutate Ledger rows directly. Every correction appends through a maker/checker workflow (`ManualCorrection`, `UnappliedReturn`, or `Settlement`).

---

## 2. Alert Response & Degradation Procedures

### 2.1 ShamCash Degradation & Watermark Lag
- **Warning (`24h`):** `ShamCashWatermarkLagWarningAlarm` fires when `payments.reconciliation.run.age_seconds{provider="sham-cash"} >= 86400`.
  - Check `GET /payments/reconciliation/summary` for `LedgerVsProvider` age and `SyncedUntilUtc`.
  - Inspect `ShamCashSyncWorker` logs for rate limits (`429`), expired credentials, or upstream timeouts.
  - Note: captures with `PaidAt > lastSyncedUntil` are individually held at 100% until covered; already-reconciled funds remain eligible.
- **Full Settlement Block (`48h` default):** When no successful `LedgerVsProvider` run has `SyncedUntilUtc >= UtcNow - 48h` (or `ProviderAccount.Status` is `Degraded`/`Disabled`, or an open `Critical` `BalanceDrift` finding exists), `SettleableBalance` drops to `0` for ShamCash.
- **Recovery:** Resolve upstream connectivity/auth, run a manual sync/reconciliation pass, verify `BalanceDrift` findings are resolved, and confirm `SettleableBalance` recovers before reopening settlements.

### 2.2 Stripe Degradation & Recovery
- Check webhook ingest latency (`payments.webhooks.ingest.duration`), stuck backlog (`payments.webhooks.stuck_redriven`), and `StripeSyncWorker` logs.
- Use `WebhookSweeperWorker` (runs every 1 minute for events stuck `> 5 minutes` with `ProcessingOutcome IS NULL`).
- Verify `UnappliedCaptureDispute` alarms immediately — dispute paperwork does not block withdrawals; confirmed movements drive exposure.

### 2.3 Stale Settlement & Negative Payable Handling
- **`StaleSettlement` (`Critical`):** Raised by `RecordSettlement` when confirmed external cash moved after payable facts dropped below the approved settlement amount.
  - Do **not** revert the recorded Settlement — external cash already moved.
  - Inspect `GET /payments/analytics/settlement-position` and the linked `ReconciliationFindings` record.
  - Monitor subsequent captures or coordinate recovery with the Academy; if an accounting correction is required, use `POST /payments/reviews/{caseId}/resolve-adjustment` (maker/checker `payments:AdjustLedger`).
- **`NegativePayable` (`Critical`):** Raised by the scheduled `NegativePayables` reconciliation check whenever `AcademyPayable < 0`.
  - Academy settlements are naturally floored at `0` until incoming captures restore a positive balance.
  - Verify whether the clawback stems from a refund, dispute loss, or stale settlement.

### 2.4 Webhook Archive Failures & Missing Objects
- **Upload failures (`payments.webhook_archive.upload_failures`):** Worker resets row to `Hot` with `Payload` intact. Investigate S3 permissions/bucket availability; no payload data is lost.
- **Missing object inside 90d (`payments.webhook_archive.missing_active`, HTTP `500`):** Treat as a **P0/Critical incident**. Verify S3 bucket Object Lock status, IAM policies, and CloudTrail delete/lifecycle events immediately.
- **Expired object past 90d (HTTP `410 Gone`):** Expected behavior per ADR-0015. Manifest hashes remain permanently in PostgreSQL.

---

## 3. Pre-Deploy RDS PITR Checklist

Before deploying Payments to production or enabling live providers:

- [ ] **RDS `BackupRetention`:** Verify automated backups are enabled with retention **`>= 7 days` (target `35 days`)**.
- [ ] **Point-In-Time Recovery (PITR):** Confirm latest restorable time is within the last 5 minutes and test restoring to a fresh DB instance.
- [ ] **Restore Rehearsal Execution:** Run:
  ```bash
  ./scripts/payments/restore-rehearsal.sh "$SOURCE_DB_URL" "$TARGET_DB_URL"
  ```
  Confirm:
  - `LedgerInternal` reports `0` unbalanced or incomplete entries.
  - `WebhookEventPayloads` reports `0` broken `Archived` manifests.
- [ ] **CDK Deployment & OTel Export:** `PaymentsObservabilityStack` is synth-only until Gate 2 rollout. Supply `-c rdsInstanceIdentifier=<prod-db-id>` at deploy time and verify OpenTelemetry metrics (`AlphaZero.Payments`) export cleanly to CloudWatch namespace `AlphaZero/Payments`.
- [ ] **Archive Bucket:** Confirm `PaymentsWebhookArchiveBucket` has `ObjectLockEnabled = true` (Governance `90d`), `Versioning = Enabled`, `BlockPublicAccess = BLOCK_ALL`, `EnforceSSL`, and 90-day lifecycle expiration.

---

## 4. Open External Go-Live Release Gates

Tracked explicitly in [`TODOS.md`](../../TODOS.md) — **do not mark passed until externally signed off**:

1. **Legal sign-off on merchant-of-record & manual settlement model** (required before production payouts/settlements).
2. **Product 12-month volume forecast** (required to replace the **ASSUMED** baselines in the §16.6 benchmark harness).
3. **Stripe Live compliance & webhook endpoint verification** (required before enabling Stripe Live mode).
4. **ShamCash production credentials & daily reconciliation SLA confirmation.**
5. **Production `cdk deploy` of `PaymentsObservabilityStack` with live OTel-to-CloudWatch export and SNS subscription endpoints.**
