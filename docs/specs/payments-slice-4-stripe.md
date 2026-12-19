# Payments Slice 4 — Stripe Integration Specification

**Status:** Eng-reviewed & ready for implementation (Phase 1, 2026-12-18).
**Parents:** [`plans/payments/design.md`](../../plans/payments/design.md) (§11 Slice 4), [`plans/payments/stripe_payments_transaction_flows.md`](../../plans/payments/stripe_payments_transaction_flows.md), [`plans/payments/transaction_flows.md`](../../plans/payments/transaction_flows.md), [`plans/payments/database.md`](../../plans/payments/database.md), [`plans/payments/requirement.md`](../../plans/payments/requirement.md), [`GLOSSARY.md`](../../GLOSSARY.md), and [`docs/adr/0014-stripe-adaptive-pricing-disputes-and-payouts.md`](../adr/0014-stripe-adaptive-pricing-disputes-and-payouts.md).

---

## Problem Statement

AlphaZero's Payments kernel, source-aware Courses access, and ShamCash provider slice are complete, leaving online card payments unimplemented. Without Stripe integration, Students cannot pay via card or localized Adaptive Pricing currencies, Platform operators cannot process ordinary Student Refund Requests, issue partial/full Refunds, track chargeback Disputes, or reconcile Stripe clearing payouts into Bank accounts, and the Platform lacks deterministic and live test-mode proof that Stripe movements preserve Ledger, Q41, and Test/Live isolation invariants.

---

## Solution

Implement the Stripe provider capability adapters (`ICheckoutProvider`, `IRefundProvider`, `IProviderEventNormalizer`, `IProviderReconciler`) strictly inside Payments Infrastructure, complete the provider-neutral `RefundRequest` and `Dispute` Domain aggregates and Application workflows, add `DisputeLoss`, `DisputeWon`, and `ProviderPayout` postings in `LedgerPostingFactory`, expose FastEndpoints for Stripe webhooks and Student/Platform refund lifecycles, harden the existing Domain/SQL/Reconciliation seams surfaced during engineering review, and prove the slice with deterministic signed fixtures, PostgreSQL Testcontainers integration/concurrency tests, Cross-Module Courses revocation tests, and a secret-gated Stripe Test-Mode smoke suite.

---

## User Stories

### Checkout & Adaptive Pricing
1. As a Platform admin, I want to configure a Stripe Provider Account (Test or Live) with SSM/UserSecrets secret references and an enabled currency route (`USD`, `EUR`, or `GBP`) enforcing Stripe risk minimums (`ShortHoldDays >= 14`, `ReserveRate >= 0.10`, `DisputeHoldDays >= 120`), so that Stripe checkout can be enabled safely per environment.
2. As an authenticated Student, I want to see Stripe as an eligible Payment Method for an enabled Academy's Course Plan Price in a Stripe-supported currency, so that I can pay online by card.
3. As an authenticated Student, I want to create a Stripe hosted Checkout Session that reuses my pending session on retry/tab refresh with the same `CheckoutSessionId` idempotency key and redirects me to Stripe's hosted URL (and handles already-completed retrieved sessions without erroring out), so that double-clicks or timeouts never charge me twice.
4. As an authenticated Student on an `Adaptive` route, I want Stripe Adaptive Pricing to present and collect payment in my local Presentment Currency (across all Stripe-supported ISO currencies) while the Platform locks my Purchase, Commission Share, and Ledger allocation to the Settlement Currency and settlement gross, so that Student FX markup never distorts Academy Payable or Platform Revenue.
5. As a Platform operator, I want a paid Stripe Checkout Session with `payment_status = unpaid` to create no Purchase until `checkout.session.async_payment_succeeded` arrives, so that unpaid async methods never grant course access.
6. As an authenticated Student whose async Stripe payment fails (`checkout.session.async_payment_failed`) or expires (`checkout.session.expired`), I want my Pending Checkout Session to transition idempotently to `Expired` with an audit record, so that I can immediately choose another Payment Method or start a fresh checkout attempt.
7. As a Platform operator, I want valid late money arriving for an already-expired Checkout Session to complete `Expired -> Completed` atomically (`VerifiedLatePayment = true`) while preserving `ExpiredAt`, so that confirmed Stripe captures never go uncredited.
8. As a Platform finance operator, I want a paid Stripe capture whose confirmed `BalanceTransaction` gross or currency mismatches the locked Price/route to expire the linked session, book to `UnappliedReceipt`, and raise a `Critical` reconciliation finding (while transient missing/null `BalanceTransaction` reads fail/retry the webhook), so that real money is never lost and malformed captures never corrupt Purchases.

### Webhook Security & Environment Isolation
9. As a Platform security engineer, I want Stripe webhooks received at `/payments/webhooks/stripe` to verify `Stripe-Signature` over the exact raw request bytes (with `IClock`-based timestamp tolerance distinguishing `Webhook.StaleSignature` vs `Webhook.InvalidSignature`, rotated-secret cache bypass, and `throwOnApiVersionMismatch: false`) before any database write, so that forged, stale, or malformed payloads are rejected with zero side effects.
10. As a Platform security engineer, I want Stripe's `livemode` flag matched against configured `ProviderAccount.Environment` so that a valid Test event can never resolve or mutate Live financial state, so that Test and Live partitions remain strictly isolated.
11. As a Platform engineer, I want duplicate Stripe webhook deliveries, unsubscribed/non-actionable Stripe events, and distinct Event IDs pointing to the same `BalanceTransaction` to converge safely without infinite sweeper retries, so that replays and webhook noise are harmless.

### Refunds & Refund Requests
12. As a Student with a Stripe Purchase inside the Academy's configured self-service `RefundWindowDays` (when `> 0`), no open Dispute, no open `RefundRequest`, no in-flight `Pending` `Refund`, and positive `Remaining Refundable`, I want to submit a `RefundRequest`, so that Platform finance can review my refund.
13. As a Student whose Academy has `RefundWindowDays` set to `null` or `0`, I want self-service `RequestRefund` rejected with `RefundRequest.SelfServiceDisabled` (distinct from `RefundRequest.WindowExpired` when `> 0` has elapsed), so that the UI shows accurate guidance.
14. As a Student with an open `RefundRequest`, I want to cancel my pending request (`CancelRefundRequest`) and view my requests (`ListStudentRefundRequests`), so that I control my request before Platform review.
15. As a Platform finance admin (`payments:IssueRefund`), I want to list, reject, or approve a `RefundRequest` with an explicit amount (checked under `Purchase` lock via `RefundabilityPolicy` Q41), reason code, and `RevokeAccess` flag so that approval atomically creates a `Pending` `Refund` and immediately dispatches the Stripe refund call (returning the committed `Pending` state cleanly if Stripe times out).
16. As a Platform finance admin (`payments:IssueRefund`), I want to issue a direct Platform refund (`IssuePlatformRefund`) without a prior Student request (blocked if an open `RefundRequest`, open `Dispute`, or in-flight `Pending` `Refund` exists) and retry an ambiguous `Pending` refund (`IssueRefund`) using the same `RefundId` idempotency key, so that retries never double-refund a Student.
17. As a Platform finance operator, I want Stripe `refund.created` / `refund.updated` / `refund.failed` (and legacy `charge.refunded` / `charge.refund.updated`) webhooks to confirm actual settlement reversal amounts and returned fees, transition `Refund` (`Pending -> Succeeded | Failed`), update `Purchase.Status`, and emit `PurchaseAccessRevocationRequestedIntegrationEvent` when fully refunded or `RevokeAccess = true`, so that Ledger, Purchase status, and course access stay synchronized.
18. As a Platform finance operator, I want provider-originated refunds created in the Stripe Dashboard (`Source = Provider`) to reserve or book as external truth under `Purchase` lock even if they raced local capacity (allowing negative `Remaining Refundable` or negative Academy Payable, blocking further local reservations, and raising a `Critical` finding), so that real Stripe outflows are never omitted.

### Disputes & Provider Payouts
19. As a Platform finance operator, I want `charge.dispute.created` to record a `Dispute` in `Open` with zero Ledger write and zero Q41 capacity deduction, so that opening paperwork does not prematurely mutate balances or `Purchase.Status`.
20. As a Platform finance operator, I want `charge.dispute.funds_withdrawn` to record an immutable `ProviderTransaction(DisputeWithdrawal)` (stamping `ProviderDisputeFee` once regardless of `Open` vs `Lost` arrival order) and post `DisputeLoss` (`Dr AcademyPayable + Dr PlatformRevenue + Dr ProviderFees / Cr ProviderAsset`), immediately reducing Q41 `Remaining Refundable` even on an already-refunded Purchase, so that withdrawn cash is always accounted for at movement time.
21. As a Platform finance operator, I want `charge.dispute.funds_reinstated` to record `ProviderTransaction(DisputeReinstatement)` and post `DisputeWon` (restoring the principal split while keeping retained dispute fees expensed unless Stripe reports a fee refund), removing the dispute's Q41 exposure, so that won disputes restore balances accurately.
22. As a Platform finance operator, I want `charge.dispute.closed` to transition the `Dispute` paperwork (`Open -> Won | Lost`) without duplicating money writes, and on `Lost` to publish `PurchaseAccessRevocationRequestedIntegrationEvent(CauseType = Dispute)` exactly once and advance `Purchase.Status` when confirmed withdrawal exists (even if `closed` arrived before `funds_withdrawn`), so that lost chargebacks revoke course access cleanly regardless of event ordering.
23. As a Platform finance operator, I want `payout.paid` to record `ProviderTransaction(Payout)` and post `ProviderPayout` (`Dr Bank / Cr ProviderAsset`) into an idempotently provisioned same-currency `Bank` Ledger account (while `payout.created` is ignored as in-transit and `payout.failed` / `payout.canceled` logs a reconciliation finding), so that Stripe Clearing balances accurately reflect bank payouts without conflating them with Academy Settlements.

### Reconciliation & Release Gates
24. As a Platform operator (`payments:RunReconciliation`), I want `RunProviderReconciliation` for Stripe (`LedgerVsProvider` and `ProviderHealth`) to fetch overlapping windows of Stripe balance transactions, payouts, refunds, disputes, and balances outside DB transactions, confirm any missed webhooks through `ApplyNormalizedProviderActions`, reconcile Stripe balance drift while accounting for in-transit payouts (never running ShamCash's zero-tolerance drift evaluator), detect immutable field disagreements, and auto-degrade/recover the account on credential or environment mismatch.
25. As a release engineer, I want deterministic signed Stripe fixture tests in PR CI plus a secret-gated Stripe Test-Mode smoke test loading `AlphaZero.API` user-secrets / environment variables at discovery time (explicitly reporting `BLOCKED` if absent), so that Stripe compatibility is continuously verified without leaking credentials.

---

## Testing Seams

1. **Application Command & Orchestrator Seam (`IPaymentsModule` / `ISender`):** Public orchestrators (`CreateCheckoutSession`, `ReceiveProviderWebhook`, `ProcessWebhookEvent`, `DecideRefundRequest`, `IssuePlatformRefund`, `IssueRefund`, `RunProviderReconciliation`) and local transactional commands (`RequestRefund`, `CancelRefundRequest`) drive all Domain policies, locks, Ledger writes, and EF outbox publications.
2. **Provider Capability Port Seam (`ICheckoutProvider`, `IRefundProvider`, `IProviderEventNormalizer`, `IProviderReconciler`):** Application unit/replay tests substitute fake capabilities for deterministic timeout/retry/concurrency verification, while `Infrastructure/Providers/Stripe` unit & contract tests verify `Stripe.net` adapter behavior against recorded/signed Stripe payloads and HTTP/SDK stubs.
3. **PostgreSQL + FastEndpoints HTTP Seam (`PaymentsApiFactory` + Testcontainers):** Exercises real HTTP endpoints, FastEndpoints validation/auth, PostgreSQL row locks (`FOR NO KEY UPDATE`), triggers (`guard_refund_transition`, `guard_dispute_transition`, `TR_Refunds_InitialState`, `TR_Purchases_References`, `post_ledger_entry`), MassTransit EF outbox durability, and Cross-Module Courses access grant/revoke parity.
4. **Live Stripe Test-Mode Smoke Seam (`[StripeTestFact]`):** Runs directly against Stripe's Test API using credentials loaded from `AlphaZero.API` user-secrets or environment variables (`Payments:Secrets:stripe/test/*` / `STRIPE_TEST_*`), skipping with an explicit `BLOCKED` message when absent.

---

## Implementation Decisions

### Domain & Accounting
- **Provider Identity & Route Policy:** `"stripe"` registers capabilities across `ICheckoutProvider`, `IRefundProvider`, `IProviderEventNormalizer`, and `IProviderReconciler`. `ProviderCurrencyRoute.Create` requires `IntegrationCurrency = SettlementCurrency` and enforces Stripe risk minimums (`ShortHoldDays >= 14`, `ReserveRate >= 0.10`, `DisputeHoldDays >= 120`) whenever `provider == "stripe"`. Separate `ProviderCurrencyRoute.Reconstitute(...)` hydrates persisted database rows without re-running creation-time risk-floor exceptions.
- **Currency Expansion (`Money` & `Currencies`):** Expand `Money.CurrencyExponents` and seed `Currencies` in PostgreSQL to cover Stripe Adaptive Pricing presentment ISO currencies (all standard 0-, 2-, and 3-decimal Stripe-supported codes) so `Purchases.PresentmentCurrency` never fails FK `23503` or `TR_Purchases_MinorUnits`.
- **Aftercare Aggregates (`RefundRequest` and `Dispute`):**
  - `RefundRequest` (`Requested -> Approved | Rejected | Cancelled`) enforces maker != checker (`DecidedByUserId != RequestedByUserId`) and preserves immutable request metadata.
  - `Refund` adds `CreateFromApprovedRequest` (`Source = Platform`, copying `DecidedByUserId` to `RequestedByUserId`) and `CreateFromProviderNotice` (`Source = Provider`). Provider-originated notices reserve under `Purchase` lock even if `Remaining Refundable` becomes negative.
  - `RefundabilityPolicy` exposes both clamped `Money` remaining refundable for callers/UI and signed raw remaining amount (`ComputeRawRemaining`) so handlers detect negative capacity (`< 0`), block new local reservations, and emit a `Critical` finding.
  - `Purchase.RecordConfirmedRefund` / `RecordLostDispute` accepts `confirmedReversalTotal > SettlementAmount.Amount` as external cash truth (transitioning `Paid | PartiallyRefunded -> Refunded` rather than throwing `Purchase.Refund` validation errors).
  - `AftercareStore` separates Q41 `WithdrawnUnreinstatedDisputeExposure` (counts `Open` and `Lost` disputes with `DisputeLoss` without `DisputeWon`) from `LostDisputeWithdrawnTotal` (counts **only** `Lost` disputes with `DisputeLoss` without `DisputeWon`) so `Open` disputes never prematurely flip `Purchase.Status` to `Refunded`.
  - `Dispute` (`Open -> Won | Lost`) separates paperwork (`OpenFromProvider`, `ResolveWon`, `ResolveLost`) from cash movements (`RecordFundsWithdrawn`, `RecordFundsReinstated`). `Purchase.RecordLostDispute` executes only when both `Dispute.Status == Lost` and a confirmed `DisputeLoss` withdrawal exist.
- **Ledger Postings (`LedgerPostingFactory`):**
  - `DisputeLoss`: pro rata `Dr AcademyPayable` + `Dr PlatformRevenue` / `Cr ProviderAsset` for the disputed principal, plus `Dr ProviderFees` / `Cr ProviderAsset` when `ProviderDisputeFee > 0`.
  - `DisputeWon`: `Dr ProviderAsset` / `Cr AcademyPayable` + `Cr PlatformRevenue` for the reinstated principal, plus optional `Dr ProviderAsset` / `Cr ProviderFees` only when Stripe explicitly reports a refunded dispute fee (`BalanceTransaction.Fee < 0`).
  - `ProviderPayout`: `Dr Bank` / `Cr ProviderAsset` using the provider-neutral same-currency `Bank` `LedgerAccount` (`ProviderAccountId = NULL, TenantId = NULL`).
  - Minor-unit rounding follows ISO 4217 exponents (`Money.Round`) with one leg computed and the other derived so debits always equal credits.

### Database & Migrations
- **Additive Slice 4 SQL Migration (`20261218000000_Slice4StripeRefinements.sql`):**
  - Seed Stripe Adaptive Pricing ISO 4217 currencies into `Currencies` (`ON CONFLICT ("Code") DO NOTHING`).
  - Update `guard_refund_transition()` to allow a one-time `ExternalRefundId` stamp while staying `Pending` (`OLD."Status" = 'Pending' AND NEW."Status" = 'Pending' AND OLD."ExternalRefundId" IS NULL AND NEW."ExternalRefundId" IS NOT NULL AND NEW."CompletedAt" IS NULL` and all other columns unchanged) so `IssueRefund` Phase 2 (`StampRefundCallResult`) works cleanly.
  - Update `guard_dispute_transition()` to allow a one-time `ProviderDisputeFee` stamp (`OLD."ProviderDisputeFee" = 0 AND NEW."ProviderDisputeFee" >= 0 AND enforce_minor_units(NEW."ProviderDisputeFee", NEW."Currency")`) either while `Status = 'Open'` (without resolving) OR when `Status` is already `'Lost'` (handling out-of-order `closed -> funds_withdrawn`) OR during `Open -> Won | Lost`, while also enforcing `enforce_minor_units` on `UPDATE`.
  - Register the new migration ID in `PaymentsSqlMigrationRunner.cs` and update `PaymentsSchemaTests.cs` migration history and currency count assertions.
  - In Persistence, `Provider`-originated already-succeeded refunds insert as `Pending`, flush (`SaveChangesAsync`), and transition to `Succeeded` via `ExecuteUpdateAsync` inside the same transaction to satisfy `TR_Refunds_InitialState`; similarly, out-of-order `charge.dispute.closed` inserts `Open`, flushes, and updates to `Won`/`Lost`.
  - Provision structural `Bank` `LedgerAccount` idempotently on route activation and before `ProviderPayout` posting (`ON CONFLICT DO NOTHING` on `UQ_LedgerAccounts_BankCash`).

### Application & Ports
- **Checkout (`StripeOptions` & `StripeCheckoutProvider`):**
  - `StripeOptions` (`Payments:Stripe`) configures `SuccessUrl` (must contain `{CHECKOUT_SESSION_ID}`), `CancelUrl`, `SupportedSettlementCurrencies` (default `["USD", "EUR", "GBP"]`, case-normalized), `WebhookToleranceSeconds` (default `300`), and reconciliation overlap/lookback windows. Startup validation enforces absolute HTTP(S) URLs and `{CHECKOUT_SESSION_ID}` when `"stripe"` is enabled in `PaymentProviders` (or inside `StripeCheckoutProvider` at call time if configured dynamically), avoiding failures in ShamCash-only test hosts.
  - `StripeCheckoutProvider` sends `Idempotency-Key = CheckoutSessionId`, `client_reference_id = CheckoutSessionId`, metadata (`tenant_id`, `user_id`, `product_id`, `price_id`, `checkout_session_id`), inline `price_data` in minor units, `adaptive_pricing.enabled` matching `PresentmentMode`. On retry with `ExistingExternalCheckoutId`, it retrieves the existing Stripe session; if `status == "expired"`, returns `IsExpiredAtProvider = true`; if `status == "complete"`, returns a clear `Conflict` (`Checkout.ProviderSessionAlreadyCompleted`) rather than a null URL. Definitive Stripe 4xx contract errors use the `"Checkout.ProviderContract.*"` error code prefix so `CreateCheckoutSessionHandler` expires the `Pending` local session.
- **Webhooks (`POST /payments/webhooks/stripe`):**
  - Single FastEndpoint at `/payments/webhooks/stripe` (`AllowAnonymous`, no `/api` alias) passes raw UTF-8 bytes and headers into `ReceiveProviderWebhook("stripe", ...)`.
  - `StripeEventNormalizer.VerifyAsync` validates the `Stripe-Signature` header `t=` timestamp against `IClock.Now` (returning `Webhook.StaleSignature` when outside tolerance) and calls `EventUtility.ConstructEvent(..., throwOnApiVersionMismatch: false)` against active/degraded Stripe accounts matching `livemode` (returning `Webhook.InvalidSignature` on mismatch, retrying once with `bypassCache: true` on signature failure for secret rotation).
  - `NormalizedWebhookAction` expands with `RefundNotice`, `DisputeOpened`, `DisputeFundsWithdrawn`, `DisputeFundsReinstated`, `DisputeClosed`, `ProviderPayoutPaid`, and `ProviderPayoutAnomaly`, plus optional `Severity` on `UnappliedReceipt`. `NormalizedActionExecutor` executes them inside `ProcessWebhookBatch` / `ApplyNormalizedProviderActions` following the global lock order (`WebhookEvents -> Aggregate -> Purchases -> AcademyPayable -> post_ledger_entry`).
  - Adaptive Pricing capture reads `session.PresentmentDetails` (falling back to session amount/currency), converts minor units to major units using currency exponents, and computes `FxRate = Round(presentmentMajor / settlementMajor, 8, AwayFromZero)` when currencies differ (`null` when equal). Transient/null `BalanceTransaction` fetches fail the webhook for outbox/sweeper retry; confirmed gross/currency mismatches emit `UnappliedReceipt(Severity = Critical, ExpireLinkedSession = true)`; late paid captures set `VerifiedLatePayment = true` so `Expired -> Completed` succeeds.
  - Non-actionable Stripe events (e.g., `payment_intent.succeeded`, `charge.succeeded`, `payout.created`, `payout.updated`, `charge.dispute.updated`) normalize to `Ignored`. Refund/dispute events targeting an unapplied capture (no `Purchase` row exists) emit a `Critical` reconciliation finding and resolve as `Skipped`/`Processed` instead of failing into an infinite sweeper retry loop.
- **Refund Orchestration & HTTP Endpoints:**
  - `IRefundProvider` gains `CreateRefundAsync`. `StripeRefundProvider` sends `Idempotency-Key = RefundId`, metadata (`refund_id`, `purchase_id`, `tenant_id`), settlement minor-unit amount (Stripe refunds the Student in local presentment currency using the original capture FX), maps `StripeException` 4xx rejections to definitive failure, and leaves timeouts/5xx/rate-limits ambiguous (`Pending`).
  - Global Lock Order: `IssueRefund` Phase 1 locks `Refund` **before** `Purchase`. `StampRefundCallResult` (Phase 2) is an idempotent no-op if a fast webhook already moved `Refund` out of `Pending`.
  - `RequestRefund` (`ITransactionalCommand`, `POST /payments/purchases/{PurchaseId}/refund-requests`) locks `Purchase`, checks `IRefundProvider`, distinguishes `RefundRequest.SelfServiceDisabled` (`RefundWindowDays is null or 0`) vs `RefundRequest.WindowExpired` (`RefundWindowDays > 0` elapsed), rejects open `Dispute`, open `RefundRequest`, in-flight `Pending` `Refund`, or zero `Remaining Refundable`.
  - `CancelRefundRequest` (`POST /payments/refund-requests/{RefundRequestId}/cancel`) and `ListStudentRefundRequests` (`GET /payments/purchases/{PurchaseId}/refund-requests` & `GET /payments/refund-requests/me`).
  - `DecideRefundRequest` (`POST /payments/refund-requests/{RefundRequestId}/decide`, `payments:IssueRefund`) is a non-transactional orchestrator: Phase 1 (`ApproveRefundRequestIntent` / `RejectRefundRequest`) locks `RefundRequest` -> `Purchase`, evaluates Q41, flushes `Refund(Pending)` before updating `RefundRequests.RefundId`, and commits; Phase 2 invokes `IssueRefund`; timeouts return the committed `Pending` state cleanly rather than failing as if rolled back.
  - `IssuePlatformRefund` (`POST /payments/purchases/{PurchaseId}/refunds`, `payments:IssueRefund`) rejects with `Error.Conflict` if an open `RefundRequest`, open `Dispute`, or in-flight `Pending` `Refund` exists, reserves via Q41, and invokes `IssueRefund`. `IssueRefund` retry exposes `POST /payments/refunds/{RefundId}/retry` (`payments:IssueRefund`). `ListRefundRequests` exposes `GET /payments/refund-requests` (`payments:IssueRefund`).
- **Stripe Balance Drift Reconciliation:**
  - `StripeReconciler` (`IProviderReconciler`) fetches overlapping windows of `BalanceTransactions`, `CheckoutSessions`, `Refunds`, `Disputes`, `Payouts`, and `Balance` outside DB transactions, subtracts in-transit (`pending` / `in_transit`) outbound payouts from expected `ProviderAsset` vs `Balance.Available + Balance.Pending` rather than calling `ShamCashHealthEvaluator`, confirms missed movements via `ApplyNormalizedProviderActions`, and flags immutable field disagreements as `Critical`.

### Infrastructure & Test Harness Alignment
- `Stripe.net` `53.3.0` is added to `Directory.Packages.props` and `Payments.Infrastructure.csproj` only. `PaymentsArchitectureTests` extends `Stripe.` forbidden checks to `Application`, `Presentation`, and `IntegrationEvents`, adds new internal phase command names (`ApproveRefundRequestIntent`, `RejectRefundRequest`, `EnsureRefundIntent`, `StampRefundCallResult`, etc.), and adds `disputeId` and `refundRequestId` to `allowedScopeNames`.
- `PaymentsApiFactory` removes only `ShamCashCheckoutProvider` (not all `ICheckoutProvider` registrations) when `RegisterFakeShamCashCheckout == true`, preserving `StripeCheckoutProvider` in HTTP E2E tests.
- `PaymentsHttpEndToEndTests` assertions that treated `"stripe"` as unadapted in Slices 1–3 are updated to assert `"stripe"` is adapter-registered and test unadapted-provider startup/checkout failure using a synthetic non-Stripe provider name.
- `StripeTestSmokeTests` (`[StripeTestFact]`) loads `AlphaZero.API` `UserSecretsId` inside the attribute constructor at discovery time plus environment variable fallback so `dotnet test` finds locally configured `Payments:Secrets:stripe/test/*` keys.

---

## Testing Decisions

- **Test external behavior only:** Assert normalized outcomes, Purchase/Refund/Dispute/CheckoutSession states, Ledger balanced entries, reconciliation findings, HTTP responses, and Courses enrollment state rather than mocking internal repositories where real PostgreSQL Testcontainers apply.
- **Unit & Architecture tests (`Payments.UnitTests`):**
  - `RefundRequest` & `Dispute` state transitions, `Reconstitute` round-trips, Q41 reservation/confirmation/negative-capacity math, `Purchase.RecordConfirmedRefund` over-gross external reversals, `LedgerPostingFactory` (`DisputeLoss`, `DisputeWon` with and without refunded fee, `ProviderPayout`, 0/2/3-decimal rounding), Adaptive Pricing major-unit `FxRate` math.
  - `StripeCheckoutProvider` (including `status == "complete"` on retry and `"Checkout.ProviderContract.*"` 4xx expiry), `StripeRefundProvider`, `StripeEventNormalizer` (`IClock` stale signature vs invalid signature, unsubscribed events, unapplied-capture refund/dispute fallback), and `StripeReconciler` (`in_transit` payout balance math) against deterministic signed Stripe fixtures.
  - `PaymentsArchitectureTests` boundary enforcement (`Stripe.*` containment across all non-Infrastructure assemblies, internal phase isolation, explicit query scoping).
- **Integration & Concurrency tests (`Payments.Tests.Integration`):**
  - Full deterministic Stripe Fixture Matrix (`stripe_payments_transaction_flows.md` §11): same-currency & Adaptive Pricing capture (including non-initial ISO currencies like `CAD`/`JPY`), `unpaid`, `expired` / `async_payment_failed`, valid late `Expired -> Completed`, duplicate delivery & distinct Event IDs sharing one `BalanceTransaction`, `BalanceTransaction` gross/currency mismatch -> `UnappliedReceipt(Critical)` + `PaymentReviewCase` vs transient null `BalanceTransaction` -> `WebhookSweeperWorker` redrive, `CancelRefundRequest` (including race with `DecideRefundRequest`), `ListStudentRefundRequests` / `ListRefundRequests`, `DecideRefundRequest` maker==checker rejection and timeout partial success, `RefundWindowDays` (`null`/`0` vs expired vs inside window), `IssuePlatformRefund` open-request/in-flight guard & `IssueRefund` retry idempotency, provider-originated refund racing local capacity, async `refund.failed`, full dispute lifecycles (`open -> withdrawn -> reinstated -> closed` and `open -> withdrawn -> lost -> closed`, out-of-order `closed` before `funds_withdrawn` with `ProviderDisputeFee > 0`, `DisputeWon` with fee refund, partial dispute, dispute on already-refunded Purchase), `payout.paid` (with/without payout fee) & `payout.failed` & reconciliation overlap with `in_transit` payouts, Test-vs-Live isolation, and missing/stale/malformed/valid signatures.
  - PostgreSQL trigger tests (`guard_refund_transition` `Pending -> Pending` `ExternalRefundId` stamp, `guard_dispute_transition` `Open`/`Lost` `ProviderDisputeFee` stamp & minor-unit checks, `TR_Refunds_InitialState`), EF outbox crash-after-ingest recovery, concurrent local refund/dispute lock races, and Cross-Module Courses revocation parity on full/flagged refund and lost dispute.
  - Secret-gated `StripeTestSmokeTests` against live Stripe Test Mode (`BLOCKED` if keys absent).

---

## Out of Scope

- Academy Settlement maker/checker UI/API, `SettlementPolicy` hold/reserve calculations, and `AcademyProviderRiskOverrides` CRUD endpoints (Slice 5).
- Five analytics projections refresh worker updates/dashboards, cold webhook payload archive/redaction worker, and runbooks (Slice 5).
- Stripe Connect, automatic Academy payouts, subscriptions/recurring billing, discounts/promo codes, tax calculation, and durable Stripe Customer/Price mirrors.
- Legal sign-off for the merchant-of-record model (tracked in `TODOS.md`).

---

## Further Notes

- API contract details, Stripe SDK/API pin (`Stripe.net` `53.3.0`), and event normalization mappings live in [`docs/payments/stripe-api-contract.md`](../payments/stripe-api-contract.md).
- Hard-to-reverse Slice 4 boundaries are recorded in [`docs/adr/0014-stripe-adaptive-pricing-disputes-and-payouts.md`](../adr/0014-stripe-adaptive-pricing-disputes-and-payouts.md).
