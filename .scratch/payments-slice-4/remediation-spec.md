# Payments Slice 4 (Stripe) — Gate 1 Remediation Spec

> **Status:** ready-for-agent  
> **Branch:** `feat/payments-slice-4-stripe`  
> **Sole source of truth:** [remediation-decisions.md](./remediation-decisions.md)  
> **Verdict target:** `GO for MVP merge with Stripe disabled; NO-GO for Stripe activation until Gate 2 passes`  
> **Scope boundary:** Code/CI tickets `T1`–`T6` only in this execution run. Live QA/DB execution (`T7`/`T8`) and sign-off (`T9`) follow in Prompt 2.

---

## Problem Statement

Payments Slice 4 (Stripe) Gate 1 manual E2E testing ended in `FAIL (20 PASS / 2 FAIL / 3 BLOCKED)`. Several defects prevent merging Stripe dark-by-default into MVP:
1. Out-of-order dispute events can stall without automatic recovery (`D1`), and the shared reconciliation watermark lookup can be hidden by anomaly bursts while no background Stripe sync worker exists (`D2`).
2. There is no deterministic PR CI workflow, separate manual smoke workflow, or matching `Makefile` test targets (`D3` / Story 25).
3. Duplicate provider accounts/routes and immutable route identity updates leak unhandled DB exceptions instead of returning `409 Conflict`, empty-body disable requests fail instead of returning `204`, and `Development` falls through to `DeveloperExceptionPageMiddlewareImpl` leaking stack traces / headers (`D4`).
4. Unconditional uniqueness on `(ProviderAccountId, IntegrationCurrency)` combined with missing `Adaptive`-only enforcement and account settlement-currency probing blocks Story 4 cleanly (`D5`).
5. Audit payloads omit `verifiedLatePayment` (`D7`) and `failureReason` (`D8`), and `UnappliedReceipt` omits fee lines when `providerFee > 0` (`D9`).

## Solution

Deliver zero-migration Gate 1 remediations across `T1`–`T6`:
- Enforce route identity immutability in the domain, translate mapped DB constraints to `409` `ErrorOr` codes at a single Infrastructure boundary (`SaveChangesOrErrorAsync` + `IDbConstraintErrorMapper`), switch route disable to `EndpointWithoutRequest` (`204`), and harden the existing `GlobalExceptionHandler` so no environment (including `Development`) leaks stack traces or request headers/`Authorization` (`T1` / `D4`).
- Fix shared `GetLastSyncedUntilAsync` to query directly for the newest `Completed` `LedgerVsProvider` run with `syncedUntil` present (returning `null` when absent), emit `UnappliedCaptureDispute` initially as `Warning` with a structured dispute identifier, auto-resolve on apply, and escalate `Warning -> Critical` only after a completed cycle covering past the finding's timestamp (`T2` / `D2`+`D1` core).
- Add a dark-safe, non-overlapping `StripeSyncWorker` running `LedgerVsProvider` on a configurable interval (default 15 min), no-op when no `Active`/`Degraded` Stripe account exists (`T3` / `D2` scheduler).
- Enforce Adaptive-only MVP policy on Stripe route create/enable, require `IntegrationCurrency == SettlementCurrency`, validate connected Stripe account settlement-currency support (`409 ProviderCurrencyRoute.SettlementCurrencyUnsupportedByAccount`), fail closed on transient Stripe API lookup errors, and update existing Stripe tests from `Exact` to `Adaptive` (`T4` / `D5`).
- Enrich `CapturePurchase` audit JSON with `verifiedLatePayment` (`D7`), `RefundFailed` audit JSON with nullable `failureReason` (`D8`), and post balanced fee lines in `LedgerPosting.UnappliedReceipt` matching `Capture` convention while verifying downstream unapplied-funds paths do not double-book `ProviderFees` (`T5` / `D7`–`D9`).
- Add deterministic PR CI workflow (`.github/workflows/payments-stripe-ci.yml`), manual `workflow_dispatch` smoke workflow (`.github/workflows/payments-stripe-smoke.yml`), and matching `Makefile` targets (`T6` / `D3`).

## User Stories

1. As a platform operator, I want duplicate provider accounts, duplicate currency routes, and immutable route identity updates to return `409 Conflict` `ErrorOr` codes instead of `500`, so that admin clients receive predictable conflict responses.
2. As a platform operator, I want to disable a provider currency route with an empty body and no `Content-Type` header and receive `204 No Content`, so that standard HTTP clients work cleanly.
3. As a security engineer, I want unhandled exceptions in all environments (including `Development`) to return RFC 7807 `ProblemDetails` with `traceId` and zero stack traces or request headers/`Authorization` echoed, so that secrets are never leaked.
4. As a payments engineer, I want out-of-order Stripe disputes that arrive before capture to be caught and reconciled by `StripeReconciler`, auto-resolving prior `UnappliedCaptureDispute` findings idempotently without duplicating ledger entries or refund deductions.
5. As a payments engineer, I want `GetLastSyncedUntilAsync` (shared by Stripe and ShamCash) to return the newest `Completed` `LedgerVsProvider` run that has `syncedUntil` present (or `null` when none exists), so that anomaly bursts never hide the watermark.
6. As an SRE, I want `UnappliedCaptureDispute` findings to start as `Warning` and escalate to `Critical` only after a completed cycle covering past the finding's timestamp, so that overlapping or earlier cycles never cause false alarms.
7. As an operator running Gate 1 dark-by-default, I want `StripeSyncWorker` to run every 15 minutes (configurable), never overlap, and be a no-op when no `Active` or `Degraded` Stripe account exists, so that production stays completely idle while Stripe is disabled.
8. As a platform admin, I want Stripe route create/enable to enforce `PresentmentMode == Adaptive`, `IntegrationCurrency == SettlementCurrency`, and supported settlement currencies on the connected Stripe account (failing closed on transient lookup errors), so that invalid routes cannot break settlement.
9. As an auditor, I want `CapturePurchase` audit JSON to include `verifiedLatePayment`, `RefundFailed` audit JSON to include nullable `failureReason`, and `UnappliedReceipt` to book `ProviderFees` when `providerFee > 0` without downstream double-booking.
10. As a release owner, I want a zero-secret PR CI workflow running deterministic Payments unit and integration tests, a restricted manual smoke workflow for `stripe-test`, and matching `Makefile` targets, so that regressions are blocked before merge.

## Implementation Decisions

- **Zero DB migrations** in Gate 1; **zero raw SQL ledger writes**; **zero secrets/JWTs/passwords** committed or logged.
- **D4 (`T1`):**
  - Enforce route identity immutability in the domain model (`ProviderConfiguration`) first.
  - Isolate `DbUpdateException` / `PostgresException` translation in a single Infrastructure boundary (`SaveChangesOrErrorAsync` + DI-registered `IDbConstraintErrorMapper` keyed by `ConstraintName`). Handlers must never catch `NpgsqlException` directly. Unmapped DB exceptions bubble to `GlobalExceptionHandler`.
  - Map the 3 DB constraints to `409 Conflict` `ErrorOr` codes: `ProviderAccount.AlreadyExists`, `ProviderCurrencyRoute.AlreadyExists`, `ProviderCurrencyRoute.IdentityImmutable`.
  - Switch `DisableProviderCurrencyRouteEndpoint` to `EndpointWithoutRequest` (`204 No Content`).
  - Diagnose and harden existing `GlobalExceptionHandler` so `Development` never falls through to `DeveloperExceptionPageMiddlewareImpl` or echoes headers/tokens.
- **D2 + D1 Core (`T2`):**
  - Fix shared `ReconciliationStore.GetLastSyncedUntilAsync` (Stripe + ShamCash) to query directly in SQL/LINQ for the newest `Completed` `LedgerVsProvider` run with `syncedUntil` present (never a fixed "last N" scan); return `null` when none exists (even if `ProviderTransactions` rows exist) so `InitialReconciliationLookback` (`utcNow - 24h - 15m`) applies.
  - Emit `UnappliedCaptureDispute` initially as `Warning` with a structured dispute identifier for deterministic matching.
  - Auto-resolve prior `UnappliedCaptureDispute` findings for the dispute when `StripeReconciler` applies it.
  - Escalate `Warning -> Critical` only after a completed cycle that started/covered past the finding's timestamp.
- **D2 Scheduler (`T3`):**
  - Add configurable sync interval (default 15 min) on `StripeOptions`.
  - Implement `StripeSyncWorker` (`BackgroundService`) following `ShamCashSyncWorker` conventions: non-overlapping execution, no-op when no `Active` or `Degraded` Stripe `ProviderAccount` exists, invokes `LedgerVsProvider` otherwise. Register in `PaymentsModule`.
- **D5 (`T4`):**
  - Keep unconditional `UNIQUE ("ProviderAccountId", "IntegrationCurrency")` (no partial-index migration).
  - On Stripe route create/enable: require `PresentmentMode == Adaptive` (reject `Exact` with standardized error code, e.g., `ProviderCurrencyRoute.PresentmentModeUnsupported`, `400` or `409` — note final choice in summary), require `IntegrationCurrency == SettlementCurrency`, and probe connected Stripe account settlement currencies (`409 ProviderCurrencyRoute.SettlementCurrencyUnsupportedByAccount` when unsupported).
  - Fail closed on transient Stripe API lookup errors.
  - Update existing Stripe tests seeding `Exact` routes to `Adaptive`; leave ShamCash `Exact` tests unaffected.
- **D7, D8, D9 (`T5`):**
  - D7: Add `verifiedLatePayment: true/false` to `CapturePurchase` audit JSON payload.
  - D8: Add nullable `failureReason` to `RefundFailed` audit JSON payload (verify propagation from `RefundCommands` / `WebhookCommands`).
  - D9: In `LedgerPosting.UnappliedReceipt`, when `providerFee > 0` post balanced `Dr ProviderAsset (gross) / Cr UnappliedFunds (gross)` + `Dr ProviderFees (fee) / Cr ProviderAsset (fee)` (net `ProviderAsset = gross - fee`); when `providerFee == 0` omit fee lines. Verify downstream unapplied-funds refund/application in `ReviewCaseCommands` (and any sibling callers) clears gross `UnappliedFunds` without double-booking `ProviderFees`.
- **D3 / Story 25 (`T6`):**
  - `.github/workflows/payments-stripe-ci.yml`: PR + `push` to `main`, **no** top-level `paths:` filter, `concurrency` (`cancel-in-progress`), job timeout, zero secrets, runs `Payments.UnitTests` + deterministic `Payments.Tests.Integration` (excluding `StripeTestSmokeTests` while keeping `[StripeTestFact]` `BLOCKED` fallback).
  - `.github/workflows/payments-stripe-smoke.yml`: `workflow_dispatch`, `environment: stripe-test`, `permissions: contents: read`, skips cleanly as `BLOCKED` without secrets, passes masked with secrets.
  - `Makefile`: add `test-payments-unit`, `test-payments-integration`, `test-payments-stripe-smoke` mirroring CI commands.

## Testing Decisions

- **Behavior-first TDD seams:** Each implementer drives red-green vertical slices via `/tdd` against the highest public seam (HTTP endpoints, MediatR/FastEndpoints handlers, domain aggregate methods, reconciler/worker entry points, ledger posting factory, and CI/Makefile execution).
- **Existing test suites:** `Payments.UnitTests` and deterministic `Payments.Tests.Integration` (PostgreSQL-backed), plus ShamCash reconciliation regression tests for `T2`.
- **No horizontal bulk tests or implementation-coupled assertions;** verify external outcomes (`409`/`204`/`500 ProblemDetails`, watermark values, finding severities/resolutions, ledger line balances, audit JSON fields, worker no-op/non-overlap).

## Out of Scope

- Live QA/DB execution (`T7` backfill for `du_1Up7UQGaoSboSy2gd22olPa0`, `T8` route deletion/cleanup/live Story 4 retest/ngrok teardown) and `T9` Gate 1 sign-off.
- `POST /identity/auth/register-student` (`D6` — Keycloak `GlobalUser` is the registration path; do NOT touch).
- Deferred replay queue/worker (Option A) for dispute-before-capture races.
- Partial unique index migration for `Exact <-> Adaptive` toggling.
- DB column migrations for `VerifiedLatePayment` or `failure_reason`.
- Repo Admin actions (`stripe-test` GitHub Environment/Secrets configuration and `main` branch protection toggle).
- Cleaning up preexisting ShamCash findings noise or backfilling `du_qa_synthetic_won1`.

## Further Notes

- Minor open items from §8 of `remediation-decisions.md` to record during execution (non-blocking):
  1. Standardized `ErrorOr` code and status (`400` vs `409`) for rejecting `PresentmentMode.Exact` on Stripe routes (`T4`).
  2. Exact runtime reason existing `GlobalExceptionHandler` fell through to `DeveloperExceptionPageMiddlewareImpl` in `Development` (`T1`).
  3. Repo Admin confirmation of `stripe-test` reviewer rules and `main` branch protection (`T6` — document as Repo Admin follow-up).
  4. Confirmation that downstream `ReviewCaseCommands` / unapplied-funds refund & application paths do not double-book `ProviderFees` (`T5`).
