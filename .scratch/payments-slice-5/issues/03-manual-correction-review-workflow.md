# 03: ManualCorrection Review Workflow

**What to build:** Complete the `PaymentReviewCaseType.ManualCorrection` maker/checker lifecycle (`OpenPaymentReview`, `DecidePaymentReview`, and `ResolveManualCorrection` / `POST /payments/reviews/{CaseId:guid}/resolve-adjustment`) using the immutable `AdjustmentLines` jsonb column and `payments:AdjustLedger`.

**Blocked by:** 01

**Status:** ready-for-agent

- [ ] `PaymentReviewCase.OpenManualCorrection` validates `ProviderAccountId`, `TenantId`, positive minor-unit `Amount`, `Currency`, `EvidenceReference`, and `AdjustmentLines` (≥2 lines, positive minor-unit amounts, exact debit = credit balance, all matching `(TenantId, ProviderAccountId, Currency)`).
- [ ] Rejects provider-neutral `Bank`/`Cash` accounts in Application validation and preserves `validate_ledger_line()` untouched in PostgreSQL.
- [ ] `DecidePaymentReview` (`payments:ApproveReview`, `ApprovedByUserId != OpenedByUserId`) transitions `Open -> Approved | Rejected` with zero Ledger write.
- [ ] `ResolveManualCorrection` (`payments:AdjustLedger`) locks the case and affected accounts, posts `LedgerEntryType.ManualAdjustment` via `post_ledger_entry` with the exact immutable `AdjustmentLines` and business reference `PaymentReviewCaseId`, marks case `Resolved`, and appends `PaymentsAuditLogs` atomically (no Courses integration event).
- [ ] Replay is idempotent via `PaymentReviewCaseId` / Ledger business-reference uniqueness.
- [ ] Unit, PostgreSQL trigger, and HTTP E2E tests pass (including unbalanced line rejection, `Bank`/`Cash` rejection, same-actor rejection, immutable `AdjustmentLines` update denial, and idempotent replay).
