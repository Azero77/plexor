# 07: T3 — D2 Scheduler: Dark-Safe Non-Overlapping StripeSyncWorker

**What to build:** Add a configurable sync interval (default 15 min) to `StripeOptions`, implement a non-overlapping, dark-safe `StripeSyncWorker` (`BackgroundService`) following the `ShamCashSyncWorker` pattern, register it in `PaymentsModule`, and add unit tests verifying interval execution, non-overlap, and dark-mode no-op when no `Active` or `Degraded` Stripe `ProviderAccount` exists.

**Blocked by:** 06 (T2 — D2 + D1 Core).

**Status:** ready-for-agent

**Source of truth:** `/home/azero/Desktop/AlphaZeroLearningAcademy/.scratch/payments-slice-4/remediation-decisions.md` (§3 D2, §4.1, §5 T3)

## Primary File Paths
- `src/alphazero-api/Modules/Payments/Infrastructure/Providers/Stripe/StripeOptions.cs`
- `src/alphazero-api/Modules/Payments/Infrastructure/Providers/Stripe/StripeSyncWorker.cs` *(new)*
- `src/alphazero-api/Modules/Payments/Presentation/PaymentsModule.cs`
- `tests/Modules/Payments/Payments.UnitTests/Infrastructure/Stripe/` *(new worker tests)*

## Acceptance Criteria
- [ ] Runs `LedgerVsProvider` every 15 min (configurable via `StripeOptions`), matching `ShamCashSyncWorker` pattern.
- [ ] Non-overlapping execution enforced.
- [ ] Verified no-op when no `Active` or `Degraded` Stripe `ProviderAccount` exists (Gate 1 dark mode).
- [ ] Invokes `LedgerVsProvider` when an `Active` or `Degraded` Stripe account exists.
- [ ] Zero DB migrations; zero secrets logged.
- [ ] Unit tests drive `/tdd` red-green slices and pass.
