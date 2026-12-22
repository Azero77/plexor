# 02: SettlementPolicy & Manual Maker/Checker Settlements

**What to build:** Implement the I/O-free `SettlementPolicy` domain calculation (`SettleableBalance`), the `Settlement` domain model/persistence, and the full manual/out-of-band maker/checker workflow (`OpenSettlementReview`, `DecidePaymentReview` for `Settlement`, `RevalidateSettlementIntent`, and `RecordSettlement`) with FastEndpoints and race-safe PostgreSQL locking.

**Blocked by:** 01

**Status:** ready-for-agent

- [ ] `SettlementPolicy` computes `SettleableBalance` floored at `0` in ISO minor units:
  - `LedgerBalance` minus Academy-payable leg of `Pending` `Refunds`.
  - Non-overlapping holds on each capture's **net remaining (unrefunded & undisputed) Academy-payable leg**: `100%` within `ShortHoldDays`, `effectiveReserveRate` past `ShortHoldDays` and within `DisputeHoldDays`, `0%` past `DisputeHoldDays`.
  - ShamCash routes (`RequiresDailyReconciliation = true`) withhold only **uncovered** captures (`PaidAt > lastSyncedUntil`) at `100%` (non-overlapping), reserving a full payable block (`0`) strictly for account-level failures (`Degraded`/`Disabled`, unresolved `Critical` `BalanceDrift`, or `SyncedUntil` older than `Payments:Settlement:DailyReconciliationStalenessHours`, default `48h`).
  - Minus remaining Academy-payable leg of Purchases with an open `RefundRequest` (Q41).
- [ ] `OpenSettlementReview` (`payments:RecordSettlement`) validates Tenant, `ProviderAccountId`, `AcademyPayable` account, same-currency `SourceAccount` (`ProviderAsset` or provider-neutral `Bank`/`Cash`), `DestinationSnapshot`, minor-unit `Amount > 0`, and `EvidenceReference` (one in-flight Settlement case per payable).
- [ ] `DecidePaymentReview` (`payments:ApproveReview`, `ApprovedByUserId != OpenedByUserId`) locks `PayableAccount` `FOR NO KEY UPDATE`, validates `Amount <= SettleableBalance`, and commits `Approved` with zero Ledger write.
- [ ] `RevalidateSettlementIntent` re-checks the approved intent under payable lock immediately before ops executes the external transfer and reports stale/blocked without mutating state.
- [ ] `RecordSettlement` (`payments:RecordSettlement`, `RecordedByUserId != ApprovedByUserId`):
  - Requires confirmed, unlinked outgoing `ProviderTransactionId` matching `(ProviderAccountId, Amount, Currency)` when `SourceAccount` is `ProviderAsset` (enforced race-safely via lock + `UQ_Settlements_ProviderTransactionId`).
  - Forbids `ProviderTransactionId` (`NULL`) and requires `ExternalReference` + `EvidenceReference` when `SourceAccount` is `Bank`/`Cash`.
  - Inserts immutable `Settlement`, posts `Dr AcademyPayable / Cr SourceAccount` via `post_ledger_entry`, marks case `Resolved`, and writes `PaymentsAuditLogs` atomically.
  - Still books a confirmed Settlement when payable facts changed post-approval (allowing negative payable) and persists a `Critical` `StaleSettlement` reconciliation finding.
- [ ] Unit, PostgreSQL concurrency, and HTTP E2E tests cover non-overlapping holds, ShamCash per-capture hold vs 48h SLA full block, same-actor rejection, stale pre-transfer rejection, wallet TX race, `Bank`/`Cash` guard, and post-approval stale settlement booking.
