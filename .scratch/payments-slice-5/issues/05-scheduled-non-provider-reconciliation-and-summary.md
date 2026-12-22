# 05: Scheduled Non-Provider Reconciliation & Dashboard Summary

**What to build:** Implement the 5 missing non-provider `ReconciliationRunKind` checks (`LedgerInternal`, `MirrorVsCourses`, `StaleSessions`, `UnappliedReceipts`, `NegativePayables`), add a dark-safe non-overlapping `ReconciliationSchedulerWorker` (matching `StripeSyncWorker`), and expose `GET /payments/reconciliation/summary` for reconciliation dashboard backing.

**Blocked by:** 01

**Status:** ready-for-agent

- [ ] `LedgerInternal` verifies balanced entries, semantic Ledger entry presence for every `ProviderTransaction`, orphan checks, and minor-unit integrity.
- [ ] `MirrorVsCourses` compares `Products` mirror rows against Courses availability via a read-only cross-module query seam (no direct DB join); mismatches affecting a `Sellable` Product emit `Critical`.
- [ ] `StaleSessions` flags pending `CheckoutSessions` past expiry/SLA thresholds.
- [ ] `UnappliedReceipts` flags aging unapplied movements/open cases and verifies `UnappliedFunds` Ledger balance matches explained unapplied movements.
- [ ] `NegativePayables` flags any `AcademyPayable` Ledger balance `< 0` as `Critical`.
- [ ] `ReconciliationSchedulerWorker` runs non-overlapping checks on configurable per-kind intervals (default disabled/dark-safe until enabled via `Payments:ReconciliationScheduler`).
- [ ] `GET /payments/reconciliation/summary` (`payments:RunReconciliation`) returns last run status, age, `SyncedUntil`/watermark per kind & provider account, plus open finding counts grouped by severity and kind.
- [ ] Unit and PostgreSQL integration tests verify each check emits expected findings, persists `ReconciliationRuns`, and keeps `ReconciliationSchedulerWorker` non-overlapping.
