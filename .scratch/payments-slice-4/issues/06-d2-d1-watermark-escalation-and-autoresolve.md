# 06: T2 — D2 + D1 Core: Watermark Fix, Warning→Critical Escalation & Auto-Resolve

**What to build:** Fix shared `ReconciliationStore.GetLastSyncedUntilAsync` (Stripe + ShamCash) to query directly in SQL/LINQ for the newest `Completed` `LedgerVsProvider` run that contains `syncedUntil` (no fixed "last N" limit; return `null` when none exists so `utcNow - 24h - 15m` applies). Emit `UnappliedCaptureDispute` initially as `Warning` with a structured dispute key, auto-resolve prior findings when `StripeReconciler` applies the dispute, and escalate `Warning -> Critical` only after a completed cycle covering past the finding's timestamp. Add out-of-order dispute-before-capture regression test and verify ShamCash reconciliation regression tests pass.

**Blocked by:** None (can start immediately; blocks T3).

**Status:** ready-for-agent

**Source of truth:** `/home/azero/Desktop/AlphaZeroLearningAcademy/.scratch/payments-slice-4/remediation-decisions.md` (§3 D1/D2, §4.1, §5 T2)

## Primary File Paths
- `src/alphazero-api/Modules/Payments/Infrastructure/Persistence/ReconciliationStore.cs`
- `src/alphazero-api/Modules/Payments/Application/Reconciliation/IReconciliationStore.cs`
- `src/alphazero-api/Modules/Payments/Infrastructure/Providers/Stripe/StripeEventNormalizer.cs`
- `src/alphazero-api/Modules/Payments/Infrastructure/Providers/Stripe/StripeReconciler.cs`
- `tests/Modules/Payments/Payments.UnitTests/Infrastructure/Stripe/StripeReconcilerTests.cs`
- `tests/Modules/Payments/Payments.Tests.Integration/StripeDisputesTests.cs`
- `tests/Modules/Payments/Payments.Tests.Integration/StripePayoutsAndReconciliationTests.cs`

## Acceptance Criteria
- [ ] `GetLastSyncedUntilAsync` filters directly for the newest `Completed` `LedgerVsProvider` run **with `syncedUntil` present** (no fixed "last N" scan); returns `null` when none exists (even with existing `ProviderTransactions`).
- [ ] Anomaly burst written after a `Completed` run does not hide the prior watermark.
- [ ] With `null` watermark, `StripeReconciler` queries from `utcNow - 24h - 15m`.
- [ ] `UnappliedCaptureDispute` emitted initially as `Warning` with structured dispute key (not ambiguous text).
- [ ] Applying a missed dispute in `StripeReconciler` auto-resolves prior `UnappliedCaptureDispute` findings for that dispute.
- [ ] Unresolved `Warning` escalates to `Critical` **only** after a completed cycle that started/covered past the finding's timestamp (earlier/overlapping cycle does **not** prematurely escalate).
- [ ] Regression test: `charge.dispute.created` + `charge.dispute.funds_withdrawn` arriving before `checkout.session.completed`, followed by `StripeReconciler`, converges cleanly, auto-resolves findings, and is idempotent on repeat runs (no duplicate rows, ledger entries, or extra Q41 deduction).
- [ ] ShamCash reconciliation regression tests pass.
- [ ] Zero DB migrations; zero raw SQL ledger writes; do NOT add deferred replay queues.
