# Payments Slice 4 (Stripe) — Remediation Decisions & Execution Plan

> **Status:** FINALIZED (decisions complete; ready for `/to-spec` → `/to-tickets` → `/plan-eng-review` or orchestrated execution)
> **Date:** 2026-12-22
> **Branch:** `feat/payments-slice-4-stripe`
> **Baseline report:** [manual-e2e-report.md](./manual-e2e-report.md) — **FAIL (20 PASS / 2 FAIL / 3 BLOCKED)**
> **Final QA snapshot:** [29-final-state.txt](./artifacts/29-final-state.txt)
> **Verdict framing:** `GO for MVP merge with Stripe disabled; NO-GO for Stripe activation until Gate 2 passes`
> **Gate 1 sign-off owner:** User (release owner; accepts residual Gate 1 dark risks and environment waivers)
> **Implementation DRI:** Payments Backend / Slice 4 DRI
> **Repo Admin tasks:** Configure `stripe-test` GitHub Environment/Secrets and enable `main` branch protection

> **Secret handling:** Zero API keys, webhook secrets, passwords, or raw JWT/bearer tokens are stored in this document. Local QA credentials/tokens are passed out-of-band during execution only and redacted in all saved artifacts.

---

## 1. Local Runtime Context (for fresh execution sessions)

- **API:** `https://localhost:7016` (running; `/health` endpoint)
- **Aspire Dashboard:** port `17016`
- **Dependencies:** Docker up, `aws-emulator` up, PostgreSQL `alphazerodb` (QA port `40489`)
- **Auth flows (values supplied out-of-band at runtime, never committed/logged):**
  - Admin login: `/login` endpoint without tenant `Guid` (superadmin role).
  - Student auth: Keycloak `GlobalUser` JWT → call tenant exchange-token endpoint to obtain tenant-scoped student bearer token. (Do **not** use obsolete `POST /identity/auth/register-student` → `login-principal`.)
- **Existing Stripe Test-Mode state (prior to remediation/cleanup):**
  - Stripe test account: `acct_1SED1TGaoSboSy2g` (US/USD; `ProviderAccountId = 01a298c0-efe2-72fb-ae65-9265306265b2`, currently `Degraded`)
  - Existing routes: `USD Exact` (`6bf01021-380d-4f29-8ec3-20ad177fa05e`, enabled), `GBP Adaptive` (`15803c44-10cb-45c3-a5d3-87cdb80ad405`, enabled), `EUR Exact` (`e05b9860-b898-4737-9ddc-6ebbeb5a7633`, disabled)
  - Existing webhook endpoint: `we_1Up6J5GaoSboSy2gfUeWaR4b` (`enabled`, `livemode: false`, ngrok `https://storable-handshake-cupping.ngrok-free.dev`)
  - Unreconciled real test dispute: `du_1Up7UQGaoSboSy2gd22olPa0` on Purchase E (`61c25012-1921-4b32-bb16-84b816d90be6`), BT `txn_1Up7UQGaoSboSy2gxFchYsWf` (`-$25.00 USD`, fee `$15.00 USD`), Stripe status `under_review`
  - Synthetic dispute explicitly **excluded** from backfill: `du_qa_synthetic_won1` (removed only during QA cleanup runbook Step 3)
  - Preexisting unrelated DB noise (do **not** touch): ShamCash findings (`StaleInvoiceLookupFailed` 978, `ProviderAccountProbeFailed` 652, `TransactionsSyncFailed` 326, etc.)

---

## 2. Execution & Context-Management Rules

Any orchestrator session executing from this document **must** follow these rules:

1. **Act strictly as orchestrator & verifier.** Do **not** make direct codebase/DB edits or run verbose builds/tests in the main thread. Rely only on this document and concise subagent summaries/artifact paths.
2. **Delegate implementation to fresh-context worker subagents.** Dispatch scoped code/DB subagents per ticket (or tightly coupled batch) respecting the blocking edges in §5 — specifically, complete **D1/D2 backfill + save evidence snapshot for `du_1Up7UQGaoSboSy2gd22olPa0` BEFORE deleting `USD Exact` / QA rows and running D5 Story 4**.
3. **Delegate builds & tests to separate test-runner subagents.** Run builds, unit/integration suites, and verification checks in isolation, returning only structured pass/fail counts, failing assertions (if any), and saved artifact paths — never raw logs.
4. **Assert & track before advancing.** After each subagent returns, assert its output against the ticket's acceptance criteria in §5 before launching dependent tickets.

---

## 3. Master Decision Matrix (D1–D9 & Stories 4, 13, 23, 24, 25)

| Item | Severity / Status | Decision | Owner | Gate | Key Acceptance Evidence | Accepted Risks |
|---|---|---|---|---|---|---|
| **Release Bar (Q1)** | — | Two-gate release bar: Gate 1 = MVP merge/deploy with **Stripe dark**; Gate 2 = Stripe activation after Live checks pass. | User (release owner) | Gate 1 & 2 | Green CI + Test-mode verification of all must-fix items + dark-by-default prod config. | Stripe disabled in MVP prod until Gate 2. |
| **D1 (Q2)** | Critical | **Option C (Reconciliation-only)** for MVP: rely on D2 `StripeReconciler` (15 min cadence) + auto-resolve prior `UnappliedCaptureDispute` on apply; escalate `Warning -> Critical` only after a completed cycle covering past finding timestamp. Revisit Option A (bounded deferred replay) post-MVP if needed. Repair `du_1Up7UQGaoSboSy2gd22olPa0` via app-path reconcile (no raw SQL; exclude `du_qa_synthetic_won1`). | Payments Backend / Slice 4 DRI | Gate 1 | `Dispute` Open (`25 USD`, fee `15 USD`), `ProviderTransaction` `txn_1Up7UQGaoSboSy2gxFchYsWf`, balanced `DisputeLoss` (`Dr AcademyPayable 17.50 / Dr PlatformRevenue 7.50 / Dr ProviderFees 15.00 / Cr ProviderAsset 40.00`), Q41 reduced by `25 USD`, finding auto-resolved, repeat-run idempotent regression test. | Up to 15 min lag between out-of-order capture and reconciler run; Option A deferred. |
| **D2 (Q3)** | High | **Option A:** Fix shared `ReconciliationStore.GetLastSyncedUntilAsync` (Stripe + ShamCash) to query newest `Completed` `LedgerVsProvider` run **with `syncedUntil` present** (never fixed "last N" scan); return `null` when none exists (`utcNow - 24h - 15m` applies). Add dark-safe, non-overlapping `StripeSyncWorker` (15 min configurable; no-op when no `Active`/`Degraded` Stripe account). Escalate `Warning -> Critical` only after completed cycle covering past finding timestamp. One-time targeted backfill covering `2026-12-21T14:23Z` (monotonic watermark). | Payments Backend / Slice 4 DRI | Gate 1 | 5 automated tests (incl. anomaly burst + no premature escalation + worker dark no-op/non-overlap) + ShamCash regression pass + targeted backfill snapshot for `du_1Up7UQGaoSboSy2gd22olPa0` + Gate 2 alert definitions. | Shared `GetLastSyncedUntilAsync` change affects ShamCash (mitigated by regression tests). |
| **D3 / Story 25 (Q4)** | High / FAIL | **Option A:** Add `.github/workflows/payments-stripe-ci.yml` (PR + `push` to `main`, zero secrets, no top-level `paths:` filter, `concurrency` cancel-in-progress, timeout) running `Payments.UnitTests` + deterministic `Payments.Tests.Integration` (explicitly excluding `StripeTestSmokeTests` while keeping `[StripeTestFact]` `BLOCKED` fallback). Add separate `workflow_dispatch` smoke workflow (`environment: stripe-test`, `permissions: contents: read`, restricted reviewers/branches). Add matching `Makefile` targets (`test-payments-unit`, `test-payments-integration`, `test-payments-stripe-smoke`). | Payments Backend / Slice 4 DRI (workflows/Makefile); Repo Admin (secrets/env/branch protection) | Gate 1 (det. CI); Gate 2 (smoke) | Green PR run URL with zero secrets; smoke workflow verified for `BLOCKED` skip without secrets + masked pass with secrets; `Makefile` targets verified; `main` branch protection requires det. CI check. | Smoke not auto-run on every PR (avoids external flake/secret risk). |
| **D4 (Q5)** | High | **Option A:** Map 3 DB constraints to `409 Conflict` `ErrorOr` codes (`ProviderAccount.AlreadyExists`, `ProviderCurrencyRoute.AlreadyExists`, `ProviderCurrencyRoute.IdentityImmutable`). Enforce route immutability in domain model first; isolate `DbUpdateException`/`PostgresException` translation in single Infrastructure boundary (`SaveChangesOrErrorAsync` + DI-registered `IDbConstraintErrorMapper` keyed by `ConstraintName`). Switch `DisableProviderCurrencyRouteEndpoint` to `EndpointWithoutRequest` (`204` on empty body). Fix/harden existing `GlobalExceptionHandler` so no environment (incl. `Development`) falls through to `DeveloperExceptionPageMiddlewareImpl` or echoes headers/tokens. No DB migration. | Payments Backend / Slice 4 DRI | Gate 1 | 5 integration tests (duplicate account `409`, duplicate route `409`, immutable update `409`, empty-body disable `204`, forced `500` under `Development` returns RFC 7807 `ProblemDetails` + `traceId` with zero stack/header echo) + manual QA retest of scenarios `02`/`03`. | None once verified. |
| **D5 / Story 4 (Q6)** | High / BLOCKED → must-PASS | **Option B (no migration) + Adaptive-only MVP policy:** Keep unconditional `UNIQUE ("ProviderAccountId", "IntegrationCurrency")`. On Stripe route create/enable: require `PresentmentMode == Adaptive` (reject `Exact` with `400`/`409`), `IntegrationCurrency == SettlementCurrency`, and connected Stripe account supports `SettlementCurrency` (`409 ProviderCurrencyRoute.SettlementCurrencyUnsupportedByAccount`); fail closed on transient Stripe API lookup errors. In dev/QA DB (after D1/D2 evidence capture!), delete obsolete `USD Exact` and `GBP Adaptive` (`15803c44-...`) routes and configure `USD Adaptive` cleanly. | Payments Backend / Slice 4 DRI | Gate 1 | Integration tests for duplicate `409`, unsupported currency `409`, `Exact` rejected, transient probe fail-closed + **live Story 4 retest** on `USD Adaptive` (local presentment, USD settlement == locked USD price, `Purchase` `Paid`, balanced ledger, enrollment `Active`, zero `StripeCaptureMismatch`). | Cannot toggle `Exact <-> Adaptive` on same account/currency without deleting/replacing route. |
| **D6 (Q7)** | Medium → Out-of-Scope | Do **not** alter `POST /identity/auth/register-student` in Gate 1. Student registration uses **Keycloak** (`GlobalUser`); `register-student` is considered obsolete (keep `Auth.ManagedPrincipal` guard intact). File low-priority post-Gate 1 Identity deprecation ticket. | Identity Owner (follow-up ticket); QA/Docs Owner | Out-of-scope for Gate 1 | Follow-up ticket logged; QA docs note Keycloak `GlobalUser` + tenant token exchange. | Obsolete endpoint still fails login until deprecated/removed. |
| **D7 (Q8)** | Low | **Fix in Gate 1 (zero migration):** Add `verifiedLatePayment: true/false` to `CapturePurchase` audit JSON payload. | Payments Backend / Slice 4 DRI | Gate 1 | Unit/integration test asserts `verifiedLatePayment: true` on late `Expired -> Completed` capture and `false` on normal capture. | Not a queryable SQL column in MVP. |
| **D8 (Q8)** | Low | **Fix in Gate 1 (zero migration):** Add `failureReason` (nullable string) to `RefundFailed` audit JSON payload. | Payments Backend / Slice 4 DRI | Gate 1 | Unit/integration test asserts `failureReason` persisted (e.g., `"expired_or_canceled_card"`). | Not a queryable SQL column in MVP. |
| **D9 (Q8)** | Info / Low | **Fix in Gate 1 (zero migration):** Update `LedgerPosting.UnappliedReceipt` to post fees matching `Capture` convention: when `providerFee > 0`, `Dr ProviderAsset (gross) / Cr UnappliedFunds (gross)` + `Dr ProviderFees (fee) / Cr ProviderAsset (fee)` (net `ProviderAsset = gross - fee`); when `providerFee == 0`, gross lines only. Verify downstream unapplied-funds refund/application clears gross `UnappliedFunds` without double-booking `ProviderFees`. | Payments Backend / Slice 4 DRI | Gate 1 | Test with `providerFee = 1.30` on `25.58 USD` → net `ProviderAsset = 24.28 USD`; `providerFee = 0` omits fee lines; downstream refund/application does not double-book `ProviderFees`. | None once verified. |
| **Story 13 (`WindowExpired`) (Q9)** | BLOCKED (waived) | Keep labeled **`BLOCKED (CI-verified / live time-waiver)`**; proven via deterministic `StripeRefundsAndRequestsTests` in green PR CI (no DB backdating hack). | User (waiver sign-off); Payments Backend (CI) | Gate 1 waiver | Green PR CI test execution of `WindowExpired` vs `SelfServiceDisabled`. | Elapsed live timing not reproduced manually. |
| **Story 23 (Real payout) (Q9)** | BLOCKED (Gate 2) | Keep labeled **`BLOCKED — Gate 2 mandatory`** (synthetic signed payout accounting accepted for Gate 1 dark). | Payments Backend / Slice 4 DRI (Gate 2); User (Gate 1 waiver) | Gate 2 blocker | Real external bank account + Live/payout-enabled payout `payout.paid` → `Dr Bank / Cr ProviderAsset` at Gate 2. | Real payout object not tested in Gate 1 dark. |
| **Story 24 (Recovery) (Q9)** | BLOCKED (waived for Gate 1) | Keep live shared-account recovery labeled **`BLOCKED (CI-verified / shared test-account drift waiver)`**; deterministic `Degraded -> Active` proven in PR CI. Clean-account live recovery is **Gate 2 mandatory**. | Payments Backend / Slice 4 DRI (Gate 2); User (Gate 1 waiver) | Gate 2 blocker | Green PR CI `StripePayoutsAndReconciliationTests` + fresh clean-account live recovery at Gate 2. | Shared test account has 104 historical BTs causing persistent drift. |
| **Real dispute closure (Q9)** | BLOCKED (external) | Keep `du_1Up7UQGaoSboSy2gd22olPa0` closure labeled **`BLOCKED (external Stripe test-helper limit)`**. Won/Lost closure/revocation proven via deterministic CI fixtures. | User (waiver sign-off) | Gate 1 waiver | Deterministic Won/Lost/out-of-order dispute CI fixtures green. | Stripe test helper cannot close `under_review` dispute. |

---

## 4. Detailed Guardrails & Policies

### 4.1 D1/D2 — Watermark, Worker, Finding Lifecycle & Backfill
- `ReconciliationStore.GetLastSyncedUntilAsync` (shared by Stripe & ShamCash): filter directly in SQL/LINQ for the newest `Completed` `LedgerVsProvider` run that contains a `syncedUntil` value (never a fixed "last N" scan, so anomaly bursts cannot hide the watermark). Return `null` when none exists (even if `ProviderTransactions` rows exist) so `InitialReconciliationLookback` (`utcNow - 24h - 15m`) applies.
- `StripeSyncWorker`: `BackgroundService` running `LedgerVsProvider` every **15 min** (configurable via `StripeOptions`), **non-overlapping execution**, and **no-op** when no `Active` or `Degraded` Stripe `ProviderAccount` exists.
- `UnappliedCaptureDispute`: emit initially as `Warning` (with structured dispute identifier for deterministic matching instead of relying on ambiguous text). Auto-resolve prior `UnappliedCaptureDispute` findings for the dispute when `StripeReconciler` applies it. Escalate `Warning -> Critical` **only** after a completed cycle that **started/covered past** the finding's timestamp (never prematurely escalate from an earlier/overlapping cycle).
- Backfill: targeted one-time run covering `2026-12-21T14:23Z` for `du_1Up7UQGaoSboSy2gd22olPa0` (Purchase E), keeping watermark advancement monotonic and excluding `du_qa_synthetic_won1`.
- Monitoring (post-Gate 2): alerts on `Critical` `UnappliedCaptureDispute`, failed `LedgerVsProvider` runs, and watermark age `> 3x` interval.

### 4.2 D4 — Error Contract & Exception Handling Pattern
- Enforce route identity immutability in the **domain model** (`ProviderConfiguration`) first.
- Isolate `DbUpdateException` / `PostgresException` translation in a single Infrastructure boundary (`SaveChangesOrErrorAsync` + DI-registered `IDbConstraintErrorMapper` keyed by `ConstraintName`). Handlers must **never** catch `NpgsqlException` directly. Unmapped DB exceptions continue bubbling to `GlobalExceptionHandler`.
- Diagnose why existing `GlobalExceptionHandler` (`src/alphazero-api/AlphaZero.Shared/Presentation/Middlewares/GlobalExceptionHandler.cs`, already registered at `Program.cs:43,154`) was bypassed by `DeveloperExceptionPageMiddlewareImpl` (check `IProblemDetailsService.TryWriteAsync` return value, `Accept` header matching, and middleware ordering). Guarantee RFC 7807 `ProblemDetails` + `traceId` with **zero** stack traces or request headers/`Authorization` echoed in **all** environments (including `Development`).

### 4.3 D5 — Adaptive-Only MVP Policy & Account Settlement Validation
- Keep unconditional `UNIQUE ("ProviderAccountId", "IntegrationCurrency")` (no partial-index migration).
- On Stripe route create/enable:
  - Require `PresentmentMode == Adaptive` (reject `Exact` with `400`/`409`; standardize error code in `/to-spec`, e.g., `ProviderCurrencyRoute.PresentmentModeUnsupported`).
  - Require `IntegrationCurrency == SettlementCurrency`.
  - Probe Stripe account's supported settlement currencies (default / enabled balance settlement currencies); reject unsupported currencies with `409 Conflict` (`ProviderCurrencyRoute.SettlementCurrencyUnsupportedByAccount`).
  - **Fail closed** on transient Stripe API lookup errors.
- Note: Existing Stripe tests that seed `Exact` routes must be updated to `Adaptive` (verify ShamCash `Exact` tests are unaffected).

### 4.4 QA Cleanup Runbook (one-time, dev/QA DB only — NO committed delete script)
1. Deploy T1–T5 fixes to QA.
2. Execute T7: one-time `LedgerVsProvider` backfill covering `2026-12-21T14:23Z` → **save full evidence snapshot** for `du_1Up7UQGaoSboSy2gd22olPa0` on Purchase E (exclude `du_qa_synthetic_won1`).
3. **Only after Step 2 evidence is saved**, execute T8: delete obsolete dev/QA routes (`USD Exact`, `GBP Adaptive`, `EUR Exact`), dependent QA rows (`Purchases`, `CheckoutSessions`, `Refunds`, `Disputes`, `ProviderTransactions`, synthetic `WebhookEvents`, QA `LedgerEntries`, QA `ReconciliationFindings`, and **QA Stripe `ReconciliationRuns`**), and reset provider account `01a298c0-efe2-72fb-ae65-9265306265b2` from `Degraded` to `Active`. Do **not** touch preexisting ShamCash noise or historical Stripe objects.
4. Configure `USD Adaptive` cleanly on `acct_1SED1TGaoSboSy2g`, run **live Story 4 retest**, and leave `USD Adaptive` enabled afterward.
5. **Tear down ngrok** and **disable/delete Stripe test webhook `we_1Up6J5GaoSboSy2gfUeWaR4b`** (use `stripe listen` for future local dev to avoid dead-endpoint retry noise).

### 4.5 Gate 1 Rollout & Two-Tier Gate 2 Rollback
- **Gate 1 migrations:** None.
- **Gate 1 dark-by-default:** No Stripe `ProviderAccount`, routes, webhook endpoint, or Live keys in prod; `StripeSyncWorker` verified no-op when no `Active`/`Degraded` Stripe account exists.
- **Gate 1 deploy order:** (1) Merge PR once required CI check (D3) passes → (2) Deploy API with Stripe dark → (3) Verify `/health`, zero Stripe accounts/routes/webhooks, and idle `StripeSyncWorker`.
- **Gate 1 rollback:** Instant, lossless release-tag rollback (zero migrations).
- **Gate 2 emergency rollback (two-tier):**
  - **Tier 1:** Disable Stripe **routes** first to stop new checkouts while letting in-flight webhooks/reconciliation settle.
  - **Tier 2:** Disable Stripe **`ProviderAccount`** to halt `StripeSyncWorker` as well.
- **Support / customer comms:** None for Gate 1; prepare launch/support note before Gate 2.

---

## 5. Ordered Tracer-Bullet Ticket List (with File Paths, Blocking Edges & Acceptance Criteria)

> **Critical path:** `T1 → T2 → T3 → T7 → T8` (backfill evidence for `du_1Up7UQGaoSboSy2gd22olPa0` on Purchase E **must** finish before `T8` deletes `USD Exact` / QA rows and retests Story 4). `T4`, `T5`, `T6` can run in parallel with `T1–T3` if dispatched to isolated workers touching non-overlapping files (coordinate shared `PaymentConfigurationCommands.cs` / `StripeReconciler.cs` / test edits cleanly).

### T1 — D4: Domain Immutability, Constraint Mapper, Disable `204`, Global Exception Handler
- **Blocked by:** None
- **Owner:** Payments Backend / Slice 4 DRI
- **Primary file paths:**
  - `src/alphazero-api/AlphaZero.Shared/Presentation/Middlewares/GlobalExceptionHandler.cs`
  - `src/alphazero-api/AlphaZero.API/Program.cs` (verify lines 43, 153–154 & pipeline ordering)
  - `src/alphazero-api/AlphaZero.Shared/Infrastructure/UnitOfWork.cs`
  - `src/alphazero-api/Modules/Payments/Domain/Providers/ProviderConfiguration.cs`
  - `src/alphazero-api/Modules/Payments/Application/Settings/PaymentConfigurationCommands.cs`
  - `src/alphazero-api/Modules/Payments/Infrastructure/Persistence/PaymentConfigurationRepository.cs`
  - `src/alphazero-api/Modules/Payments/Presentation/Endpoints/Providers/DisableProviderCurrencyRouteEndpoint.cs`
  - `src/alphazero-api/Modules/Payments/Presentation/PaymentsModule.cs` (DI registration for `IDbConstraintErrorMapper`)
- **Acceptance criteria:**
  - Duplicate account → `409 ProviderAccount.AlreadyExists` (via `SaveChangesOrErrorAsync` + `IDbConstraintErrorMapper`).
  - Duplicate route → `409 ProviderCurrencyRoute.AlreadyExists` (race-safe).
  - Changing route `PresentmentMode` / identity → `409 ProviderCurrencyRoute.IdentityImmutable` (enforced in domain first, backed by constraint mapper).
  - `POST /payments/provider-accounts/{Id}/routes/{RouteId}/disable` with empty body and no `Content-Type` → `204 No Content`.
  - Forced unhandled exception under `Development` returns `500` RFC 7807 `ProblemDetails` + `traceId` with zero stack trace / `Authorization` header echo.
  - Handlers never catch `NpgsqlException` directly; unmapped DB exceptions bubble to `GlobalExceptionHandler`.
  - Manual QA retest of scenarios `02`/`03` passes with zero leaked headers/tokens.

### T2 — D2 + D1 Core: Watermark Fix, `Warning → Critical` Escalation & Auto-Resolve
- **Blocked by:** None *(recommend merging before/with T3)*
- **Owner:** Payments Backend / Slice 4 DRI
- **Primary file paths:**
  - `src/alphazero-api/Modules/Payments/Infrastructure/Persistence/ReconciliationStore.cs` (`GetLastSyncedUntilAsync` + finding auto-resolve/escalation queries)
  - `src/alphazero-api/Modules/Payments/Application/Reconciliation/IReconciliationStore.cs`
  - `src/alphazero-api/Modules/Payments/Infrastructure/Providers/Stripe/StripeEventNormalizer.cs` (`ResolveDisputePurchaseAndAmountAsync`, line ~1086)
  - `src/alphazero-api/Modules/Payments/Infrastructure/Providers/Stripe/StripeReconciler.cs`
  - `tests/Modules/Payments/Payments.UnitTests/Infrastructure/Stripe/StripeReconcilerTests.cs`
  - `tests/Modules/Payments/Payments.Tests.Integration/StripeDisputesTests.cs`
  - `tests/Modules/Payments/Payments.Tests.Integration/StripePayoutsAndReconciliationTests.cs`
- **Acceptance criteria:**
  - `GetLastSyncedUntilAsync` filters directly for the newest `Completed` `LedgerVsProvider` run **with `syncedUntil` present** (no fixed "last N" limit); returns `null` when none exists (even with existing `ProviderTransactions`).
  - Anomaly burst written after a `Completed` run does not hide the prior watermark.
  - With `null` watermark, `StripeReconciler` queries from `utcNow - 24h - 15m`.
  - `UnappliedCaptureDispute` emitted initially as `Warning` with structured dispute key.
  - Applying a missed dispute in `StripeReconciler` auto-resolves prior `UnappliedCaptureDispute` findings for that dispute.
  - Unresolved `Warning` escalates to `Critical` **only** after a completed cycle that started/covered past the finding's timestamp (cycle started before finding does **not** prematurely escalate it).
  - Regression test: `charge.dispute.created` + `charge.dispute.funds_withdrawn` arriving before `checkout.session.completed`, followed by `StripeReconciler`, converges cleanly, auto-resolves findings, and is idempotent on repeat runs (no duplicate rows, ledger entries, or extra Q41 deduction).
  - ShamCash reconciliation regression tests pass.

### T3 — D2 Scheduler: Dark-Safe Non-Overlapping `StripeSyncWorker`
- **Blocked by:** T2
- **Owner:** Payments Backend / Slice 4 DRI
- **Primary file paths:**
  - `src/alphazero-api/Modules/Payments/Infrastructure/Providers/Stripe/StripeOptions.cs` (add configurable sync interval, default 15 min)
  - `src/alphazero-api/Modules/Payments/Infrastructure/Providers/Stripe/StripeSyncWorker.cs` *(new)*
  - `src/alphazero-api/Modules/Payments/Presentation/PaymentsModule.cs` (register hosted service)
  - `tests/Modules/Payments/Payments.UnitTests/Infrastructure/Stripe/` *(worker tests)*
- **Acceptance criteria:**
  - Runs `LedgerVsProvider` every 15 min (configurable via `StripeOptions`), matching `ShamCashSyncWorker` pattern.
  - Non-overlapping execution enforced.
  - Verified no-op when no `Active` or `Degraded` Stripe `ProviderAccount` exists (Gate 1 dark mode).
  - Invokes `LedgerVsProvider` when an `Active` or `Degraded` Stripe account exists.

### T4 — D5: Adaptive-Only MVP Policy & Stripe Account Settlement-Currency Validation
- **Blocked by:** T1 *(shares `PaymentConfigurationCommands.cs` and route error conventions)*
- **Owner:** Payments Backend / Slice 4 DRI
- **Primary file paths:**
  - `src/alphazero-api/Modules/Payments/Infrastructure/Providers/Stripe/StripeCheckoutProvider.cs` (`SupportsCurrencyRoute`)
  - `src/alphazero-api/Modules/Payments/Infrastructure/Providers/Stripe/StripeClientFactory.cs`
  - `src/alphazero-api/Modules/Payments/Application/Settings/PaymentConfigurationCommands.cs`
  - `src/alphazero-api/Modules/Payments/Application/Providers/IProviderCapabilityRegistry.cs`
  - `src/alphazero-api/Modules/Payments/Infrastructure/Providers/ProviderCapabilityRegistry.cs`
  - `tests/Modules/Payments/Payments.Tests.Integration/StripeCheckoutAndCaptureTests.cs` (plus any other Stripe integration/unit tests seeding `Exact` routes)
- **Acceptance criteria:**
  - Stripe route create/enable rejects `PresentmentMode.Exact` (`400`/`409`).
  - Requires `IntegrationCurrency == SettlementCurrency`.
  - Queries connected Stripe account settlement currencies (default / enabled balance currencies); unsupported currency → `409 ProviderCurrencyRoute.SettlementCurrencyUnsupportedByAccount`.
  - Transient Stripe API lookup errors **fail closed** (route create/enable rejected, never silently allowed).
  - Duplicate route still returns `409 ProviderCurrencyRoute.AlreadyExists` (unconditional unique constraint untouched; zero migration).
  - Existing Stripe tests updated to `Adaptive` and passing; ShamCash `Exact` tests unaffected.

### T5 — D7, D8, D9: Audit Payload Enrichment & `UnappliedReceipt` Fee Accounting (Zero Migration)
- **Blocked by:** None *(independent; coordinate merge order with T2/T4 if touching shared test files)*
- **Owner:** Payments Backend / Slice 4 DRI
- **Primary file paths:**
  - `src/alphazero-api/Modules/Payments/Application/Purchases/CapturePurchase.cs` (D7: `verifiedLatePayment: true/false` in audit JSON)
  - `src/alphazero-api/Modules/Payments/Application/Webhooks/WebhookCommands.cs` (D8: `failureReason` in `RefundFailed` audit JSON; D9: pass fee into `LedgerPostingFactory.UnappliedReceipt`)
  - `src/alphazero-api/Modules/Payments/Application/Aftercare/RefundCommands.cs` (verify `failureReason` propagation)
  - `src/alphazero-api/Modules/Payments/Domain/Ledger/LedgerPosting.cs` (`UnappliedReceipt`, lines 163–188)
  - `src/alphazero-api/Modules/Payments/Application/Finance/ReviewCaseCommands.cs` (verify downstream unapplied-funds refund/application clears gross `UnappliedFunds` without double-booking `ProviderFees`)
  - `tests/Modules/Payments/Payments.UnitTests/` & `StripeCheckoutAndCaptureTests.cs` & `StripeRefundsAndRequestsTests.cs`
- **Acceptance criteria:**
  - **D7:** Late `Expired -> Completed` capture audit JSON includes `verifiedLatePayment: true`; normal capture includes `verifiedLatePayment: false`.
  - **D8:** `RefundFailed` audit JSON includes nullable `failureReason` (e.g., `"expired_or_canceled_card"`).
  - **D9:** `providerFee = 1.30` on `25.58 USD` posts balanced `Dr ProviderAsset 25.58 / Cr UnappliedFunds 25.58` + `Dr ProviderFees 1.30 / Cr ProviderAsset 1.30` (net `ProviderAsset = 24.28 USD`). `providerFee = 0` omits zero-amount fee lines. Downstream unapplied-funds refund/application clears gross `UnappliedFunds` with zero double-booked `ProviderFees`.
  - Zero DB migrations added.

### T6 — D3 / Story 25: GitHub Actions PR CI, Smoke Workflow & `Makefile` Test Targets
- **Blocked by:** None *(final green PR run requires T1–T5 passing)*
- **Owner:** Payments Backend / Slice 4 DRI (workflows/`Makefile`); Repo Admin (`stripe-test` env/secrets & branch protection)
- **Primary file paths:**
  - `.github/workflows/payments-stripe-ci.yml` *(new)*
  - `.github/workflows/payments-stripe-smoke.yml` *(new, `workflow_dispatch`)*
  - `Makefile` (add `test-payments-unit`, `test-payments-integration`, `test-payments-stripe-smoke`)
- **Acceptance criteria:**
  - PR workflow has **no** top-level `paths:` filter, has `concurrency` (`cancel-in-progress`) + job timeout, passes zero secrets, runs `Payments.UnitTests` + deterministic `Payments.Tests.Integration` (filtering out `StripeTestSmokeTests`).
  - Smoke workflow uses `workflow_dispatch`, `environment: stripe-test`, `permissions: contents: read`, never runs on forks/untrusted PRs, skips cleanly as `BLOCKED` without secrets, and passes masked with secrets.
  - `Makefile` targets mirror CI commands and are verified.
  - `main` branch protection configured to require deterministic CI check (Repo Admin action).

### T7 — D1/D2 Live Repair: Targeted Backfill & Evidence Capture for `du_1Up7UQGaoSboSy2gd22olPa0`
- **Blocked by:** T2, T3 *(deployed to QA)*
- **Owner:** Payments Backend / Slice 4 DRI
- **Target environment:** Running QA API (`https://localhost:7016`) + Postgres `alphazerodb` + Stripe Test account `acct_1SED1TGaoSboSy2g`
- **Acceptance criteria (MUST save artifact snapshot BEFORE T8 starts!):**
  - One-time `LedgerVsProvider` backfill covering `2026-12-21T14:23Z` executed via app path (no raw SQL ledger writes; `du_qa_synthetic_won1` explicitly excluded).
  - Purchase E (`61c25012-1921-4b32-bb16-84b816d90be6`) stays `Paid`, enrollment stays `Active` (`Open`/`under_review` nuance).
  - Local `Dispute` `Open` for `du_1Up7UQGaoSboSy2gd22olPa0`: amount `25.00 USD`, `ProviderDisputeFee` `15.00 USD`.
  - One `ProviderTransaction` for `txn_1Up7UQGaoSboSy2gxFchYsWf` (`DisputeWithdrawal`, outgoing `25.00 USD`, fee `15.00 USD`).
  - Balanced `DisputeLoss`: `Dr AcademyPayable 17.50 / Dr PlatformRevenue 7.50 / Dr ProviderFees 15.00 / Cr ProviderAsset 40.00`.
  - Q41 remaining refundable reduced by `25.00 USD`.
  - Prior `UnappliedCaptureDispute` findings for `du_1Up7UQGaoSboSy2gd22olPa0` auto-resolved; watermark advanced monotonically; repeat run is idempotent.

### T8 — QA Cleanup Runbook, Live Story 4 (`USD Adaptive`) Retest & Webhook/ngrok Teardown
- **Blocked by:** T1, T4, T5, T7 *(saved T7 evidence artifact verified!)*
- **Owner:** Payments Backend / Slice 4 DRI
- **Acceptance criteria:**
  - Obsolete dev/QA routes (`USD Exact`, `GBP Adaptive`, `EUR Exact`), dependent QA rows, synthetic `WebhookEvents`, QA `LedgerEntries`, QA `ReconciliationFindings`, and QA Stripe `ReconciliationRuns` cleared in dev/QA DB only; preexisting ShamCash noise untouched.
  - Provider account `01a298c0-efe2-72fb-ae65-9265306265b2` reset from `Degraded` to `Active`.
  - `USD Adaptive` configured cleanly on `acct_1SED1TGaoSboSy2g`.
  - Live Story 4 retest succeeds: local currency presentment, USD settlement == locked USD price, `Purchase` `Paid`, balanced capture ledger, enrollment `Active`, zero `StripeCaptureMismatch`; `USD Adaptive` left enabled afterward.
  - ngrok torn down and `we_1Up6J5GaoSboSy2gfUeWaR4b` disabled/deleted.
  - Saved post-cleanup snapshot artifact.

### T9 — Gate 1 Final Verification, Dark Prod Readiness & Sign-off
- **Blocked by:** T1, T2, T3, T4, T5, T6, T8
- **Owner:** Payments Backend / Slice 4 DRI (evidence bundle); User (Gate 1 sign-off)
- **Acceptance criteria:**
  - Green PR CI run URL (T6) + targeted manual retest artifacts (T1 `02`/`03`, T7 backfill, T8 Story 4 + cleanup).
  - Gate 1 prod readiness verified: zero pending migrations, zero Stripe accounts/routes/webhooks/Live keys in prod, `StripeSyncWorker` idle/no-op confirmed.
  - Environment waivers (Stories 13, 23, 24 recovery, real dispute closure) formally signed off by User.
  - Verdict updated to: `GO for MVP merge/deploy with Stripe disabled; NO-GO for Stripe activation until Gate 2 passes`.

### T10 — Follow-Up Ticket (Non-Blocking, Post-Gate 1): Deprecate Obsolete `register-student` (D6)
- **Blocked by:** None (independent; **outside Gate 1**)
- **Owner:** Identity Module Owner
- **Primary file path:** `src/alphazero-api/Modules/Identity/Presentation/Auth/Commands/RegisterStudent/RegisterStudent.cs`
- **Acceptance criteria:** Confirm no active callers rely on `POST /identity/auth/register-student` (student registration uses Keycloak `GlobalUser`), deprecate/remove endpoint, preserve `Auth.ManagedPrincipal` guard, and update stale QA docs.

---

## 6. Explicit Out-of-Scope Items (Gate 1)

- Option A bounded deferred replay queue/worker for dispute-before-capture races (revisit post-MVP if real prod races appear).
- Partial unique index migration for `Exact <-> Adaptive` route toggling (Adaptive-only MVP policy).
- DB column migrations for `VerifiedLatePayment` (D7) or `failure_reason` (D8) (audit JSON payloads only).
- Modifying/fixing Identity `POST /identity/auth/register-student` (D6 — Keycloak is the registration path).
- Live Stripe payout object (Story 23), live clean-account `Degraded -> Active` recovery (Story 24), Live-mode webhook/keys/smoke (**all Gate 2 mandatory**).
- Real closure of `du_1Up7UQGaoSboSy2gd22olPa0` (external Stripe test-helper limit).
- Repeatable QA DB reset script and cleanup of preexisting ShamCash findings noise.
- Backfilling `du_qa_synthetic_won1` (explicitly excluded; removed only in T8 dev/QA cleanup).

---

## 7. Gate 2 Unblock Checklist (Before Any Live Customer Traffic)

1. Attach Live Stripe account with `charges_enabled: true`, `payouts_enabled: true`, and external bank account.
2. Configure Live webhook endpoint, Live keys in secrets manager, and `stripe-test` / Live smoke verification.
3. Execute real payout and verify `payout.paid` → `Dr Bank / Cr ProviderAsset` (Story 23).
4. Verify clean-account `Degraded -> Active` recovery with zero historical drift (Story 24).
5. Verify protected `payments-stripe-smoke.yml` workflow passes with masked secrets.
6. Enable post-Gate 2 alerts (`Critical` `UnappliedCaptureDispute`, failed `LedgerVsProvider` runs, watermark age `> 3x` interval) and confirm two-tier rollback runbook with on-call.
7. Publish launch/support note before enabling routes for customers.

---

## 8. Go / No-Go Recommendation & Open Items

- **Recommendation:** **NO-GO for Stripe activation now; conditional GO for MVP merge/deploy with Stripe dark** once **T1–T9** pass. Every Gate 1 defect (D1–D5, D7–D9, Story 4, Story 25 CI) has a settled, zero-migration design, clear owner, and concrete acceptance evidence.
- **Minor open items to finalize during `/to-spec` / implementation (non-blocking for this decision record):**
  1. Standardize exact `ErrorOr` code returned when `PresentmentMode.Exact` is rejected on Stripe routes (e.g., `ProviderCurrencyRoute.PresentmentModeUnsupported`, `400` vs `409`).
  2. Confirm the exact runtime reason existing `GlobalExceptionHandler` (`Program.cs:43,154`) fell through to `DeveloperExceptionPageMiddlewareImpl` in `Development` during T1.
  3. Repo Admin to confirm `stripe-test` environment reviewer rules and `main` branch protection toggle (T6).
  4. Verify downstream `ReviewCaseCommands` / unapplied-funds refund & application code paths in T5 to confirm zero double-booked `ProviderFees`.
