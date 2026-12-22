# Payments Slice 4 — Stripe Integration — Manual E2E QA Report

- **Date:** 2026-12-21 (UTC)
- **Target:** `https://localhost:7016` (AlphaZero.API, PID in final state below) + Stripe Test Mode account `acct_1SED1TGaoSboSy2g` (US/USD) + PostgreSQL `alphazerodb` on port `40489` + ngrok `https://storable-handshake-cupping.ngrok-free.dev`
- **Spec:** `docs/specs/payments-slice-4-stripe.md` (Stories 1–25)
- **Mode:** Manual only — `curl`, read-only PostgreSQL `SELECT`s, real Stripe Test API, headless browser (Playwright), ngrok, synthetic signed Stripe webhook fixtures where a real Stripe object could not be generated.
- **Report-only:** No repository source/test/config/script edits, no commits, no automated test execution. Only `.scratch/payments-slice-4/` report/artifact output. Final `git status --porcelain` shows only the requested untracked report (`?? .scratch/payments-slice-4/manual-e2e-report.md`); artifacts match `.gitignore` `artifacts/` and Playwright CLI snapshots were moved into `artifacts/playwright-cli-raw/`.
- **Secret handling:** No Stripe key, JWT, DB password, webhook secret, or bearer token is printed in this report or artifacts (redacted in raw evidence). Stripe/Test-mode only; no Live Stripe account configured.

---

## 1. Executive Summary & Verdict

### Overall Verdict: **FAIL — not release-ready**

The core Stripe slice works across the majority of the story set: provider/route configuration, catalog/checkout eligibility, hosted Checkout Session idempotency, real Stripe test-mode Checkout payment and signed webhook capture, unpaid/expired/async-failed/late-paid session handling, refunds (student request lifecycle, admin approval, direct platform refunds, provider-originated refunds, failed refunds), dispute accounting (won/lost/partial/already-refunded/fee-refund), synthetic payout accounting, and several reconciliation paths all executed substantially as specified.

However, two stories have confirmed **FAIL** outcomes and two **Critical/High** defects affect financial integrity:

1. **Real dispute-before-capture race (Critical, Defect D1):** Organic real Stripe test-card dispute events for Purchase E arrived before the capture webhook was processed. They were recorded as `Processed` but skipped with Critical `UnappliedCaptureDispute`; when capture completed moments later, the dispute was never reapplied, leaving the real Stripe dispute (`du_1Up7UQGaoSboSy2gd22olPa0`, $25 + $15 fee) untracked locally with zero Dispute rows, zero withdrawal ProviderTransaction, zero ledger, and Purchase E still `Paid`.
2. **Reconciliation initial lookback/watermark defect (High, Defect D2):** The first operator `LedgerVsProvider` run checked only 1 BalanceTransaction because `GetLastSyncedUntilAsync` fell back to the latest local `ProviderTransaction` timestamp minus a 15-minute overlap instead of using the initial lookback. It did not heal the real dispute from 14:23, and only discovered an older missed charge after a second run whose anchor moved for other reasons.
3. **Story 25 FAIL (High, Defect D3):** Deterministic signed fixture tests and a secret-gated smoke seam exist, but no PR CI workflow or pipeline configuration was found in the repository to run them as a release gate.

### Story verdict tally (25 stories)

| Verdict | Count | Stories |
|---|---:|---|
| **PASS** | **20** | 1, 2, 3, 5, 6, 7, 8, 9, 10, 11, 12, 14, 15, 16, 17, 18, 19, 20, 21, 22 |
| **FAIL** | **2** | 24, 25 |
| **BLOCKED** | **3** | 4, 13, 23 |

Passing stories can carry non-blocking defects/observations listed in §4 (for example, configuration endpoints returning raw 500s, missing `failure_reason` persistence, and unpersisted `VerifiedLatePayment`). Story 4 presentment behavior and safe mismatch handling are verified, but a clean Adaptive-route successful Purchase was blocked by route/account constraints. Story 13 disabled-path behavior is verified, but the elapsed `WindowExpired` path could not be exercised without an old purchase / DB mutation. Story 23 accounting was verified with clearly labeled synthetic signed Stripe payout events, while real Stripe payout creation was blocked by test-account external-account/restricted-key constraints.

### Evidence index

All raw evidence is in `.scratch/payments-slice-4/artifacts/`:

| Artifact | Contents |
|---|---|
| `01-provider-account-validation.txt` | Authz and provider account validation negatives |
| `02-provider-account-and-route-validation.txt` | Stripe account creation, duplicate account 500/leak, route risk-minimum validations |
| `03-routes-and-settings.txt` | Settings, route enable/disable/update behavior, duplicate/immutable 500s, 415 behavior |
| `04-catalog-and-adaptive-route.txt` | GBP Adaptive route, catalog/price validation, tenant header negative |
| `05-checkout-methods-and-session.txt` | Checkout methods, session creation/idempotent reuse, negatives |
| `06-stripe-checkout-card.png`, `07-stripe-checkout-filled.png`, `08-stripe-checkout-after-pay.png` | Hosted Stripe Checkout UI screenshots |
| `09-db-after-first-purchase.txt` | First successful capture: sessions, webhook, provider transaction, purchase, ledger, audit |
| `10-entitlement-after-capture.txt` | Enrollment/entitlement and Courses negative checks |
| `11-webhook-signature-and-isolation.txt` | Signature rejection, raw-body tamper, Test/Live isolation, redelivery |
| `12-adaptive-pricing.txt`, `12-adaptive-de-page.png` | Real Adaptive Pricing German Checkout, TRY presentment vs USD settlement mismatch handling |
| `13-usd-adaptive-route-setup.txt` | USD Exact disable, USD Adaptive create 500, USD Exact re-enable 200 |
| `14-refund-request-lifecycle.txt` | Student refund request create/duplicate/list/cancel/decide rejection/reject |
| `15-refund-settings-and-disabled.txt` | `RefundWindowDays=0` disabled rejection and restore |
| `16-refund-request-approved-and-settled.txt` | RR3 approval, Stripe refund, webhooks, DB, ledger, audit |
| `17-platform-direct-refunds-and-revoke.txt` | Direct refunds, idempotent retry, full refund, RevokeAccess, enrollment/revocation |
| `18-provider-originated-refunds.txt` | Real provider refund, synthetic over-capacity refund, critical finding, local blocks |
| `19-disputes-won-cycle.txt` | Synthetic Won dispute lifecycle and ledger |
| `20-disputes-lost-outoforder.txt` | Synthetic Lost dispute with `closed` before `withdrawn`, idempotent revocation |
| `21-real-dispute-race.txt` | Real Stripe test-card dispute race and resulting missing local tracking |
| `22-checkout-lifecycle-unpaid-expired-late.txt` | Synthetic unpaid, expired, async failed, late paid capture |
| `23-refund-failed.txt` | Synthetic pending/failed provider refund and redelivery |
| `24-payouts.txt` | Real payout blocked; synthetic created/paid/failed/canceled/disagreement |
| `25-reconciliation.txt` | Authz, run1/run2/health, missed webhook discovery, immutable disagreement, drift |
| `26-story25-static-inspection.txt` | Static test inventory, smoke seam analysis, missing PR CI |
| `27-dispute-partial-already-refunded.txt` | Synthetic partial dispute on already-refunded Purchase C + critical over-capacity |
| `28-dispute-fee-refund-won.txt` | Synthetic Won dispute with returned Stripe dispute fee |
| `29-final-state.txt` | Final environment, routes, purchases/refunds/disputes/settings/ledger/findings snapshot |
| `apphost.log`, `stripe-checkout-initial.png`, `playwright-cli-raw/` | Runtime log and raw browser evidence |

---

## 2. Exact Environment Setup & Changes Made

### Running services
- App launched from repo via `./.aws-emulator/run-apphost.sh > .scratch/payments-slice-4/artifacts/apphost.log 2>&1 &`; API PID `142819` (see final snapshot). Health: `Healthy`.
- ngrok tunnel running: `https://storable-handshake-cupping.ngrok-free.dev`; Stripe webhook endpoint `we_1Up6J5GaoSboSy2gfUeWaR4b` points to `https://storable-handshake-cupping.ngrok-free.dev/payments/webhooks/stripe`, status `enabled`, `livemode=false`.
- Postgres accessed read-only via `source /tmp/qa_env.sh; qa_psql ...` (localhost:40489, database `alphazerodb`, user `postgres`; password read from running API environment, never printed).

### Data/config created or changed (left in place unless noted)
- **Stripe test provider account:** `01a298c0-efe2-72fb-ae65-9265306265b2`, provider `stripe`, environment `Test`, external account `acct_1SED1TGaoSboSy2g`, credential ref `stripe/test/api-key`, webhook ref `stripe/test/webhook-secret`. Created via admin API. Final status: `Degraded` (auto-degraded after reconciliation balance drift).
- **Provider currency routes (Stripe):**
  - USD/Exact `6bf01021-380d-4f29-8ec3-20ad177fa05e` — enabled (temporarily disabled during Adaptive attempt, then re-enabled 200).
  - GBP/Adaptive `15803c44-10cb-45c3-a5d3-87cdb80ad405` — enabled.
  - EUR/Exact `e05b9860-b898-4737-9ddc-6ebbeb5a7633` — disabled.
  - Attempt to create USD/Adaptive failed 500 due `UQ_ProviderCurrencyRoutes_Account_IntegrationCurrency` even with USD Exact disabled (unique constraint ignores disabled state); USD Exact re-enabled via configure-route POST.
- **Catalog:** Product `9f665ee1-7ff5-4bff-94c8-d2aeccc1c16d` (`ShamCash QA Course`); pre-existing USD price `73eabba5-ff02-411e-a91b-e76b0458ee05` ($25) and SYP price `9256c3a3-...`; created GBP price `467ccd44-1e01-4242-b16d-fb83e4fe3534` (GBP 20.00).
- **Academy settings:** QA tenant `9ac6bf72-f911-452e-a43a-ae9b3e26238c`; `OnlineSellingEnabled=true`, `CommissionShare=0.30`, `RefundWindowDays=14`. Temporarily set `RefundWindowDays=0` for Story 13 and restored to `14`.
- **QA students:**
  - Student A (original global user) `ae0df3bb-fd97-4ca7-a2d3-b462327b10a8` (first USD purchase).
  - Tenant-exchanged ShamCash student `f95610f9-358f-4426-9dfb-9b21421e6b7a` (partial refund RR3).
  - New tenant students created via admin principal API: B `10fd69b9-bab7-4a5b-9730-94a87d1c5842` (Adaptive checkout), C `2ed81fb9-5512-4245-baff-6a78ef86a44e`, D `945b3f1b-6e86-40b6-8be6-b6c0c5d884c3`, E `55f5d482-e6f9-4069-9fbf-1b37e060663c` (real dispute), F `b5248b52-3221-419a-8994-9d78b0f93386` (lifecycle refund/dispute tests).
  - Global Student G `928aec1c-7870-4898-97cb-9f425c298ea3` used for real USD purchase (`pi_3Up7CIGaoSboSy2g0IuWhOHu`).
  - Workaround used because documented `register-student` → `login-principal` returned 403 `Auth.ManagedPrincipal`; admin principal API created the tenant users (Defect D6).
- **Real Stripe Test-Mode objects created (Test/livemode false):**
  - Purchases: A `pi_3Up6iiGaoSboSy2g1ppUhg3a` / `txn_3Up6iiGaoSboSy2g12eAX3pi`; G `pi_3Up7CIGaoSboSy2g0IuWhOHu` / `txn_3Up7CIGaoSboSy2g0sjmHsRY`; C `pi_3Up7CvGaoSboSy2g0IzKONaq` / `txn_3Up7CvGaoSboSy2g0cChWu77`; D `pi_3Up7DbGaoSboSy2g1gqOSfbq` / `txn_3Up7DbGaoSboSy2g1BEA5mno`; E `pi_3Up7UPGaoSboSy2g1oO3kLGd` / `txn_3Up7UPGaoSboSy2g12cGixxZ` (dispute test card `4000000000000259`); F late payment PI `pi_3Up7ifGaoSboSy2g1EAV6ajr` / `ch_3Up7ifGaoSboSy2g1OQrF1MN` / `txn_3Up7ifGaoSboSy2g1NHSosBT`.
  - Adaptive session: B `cs_test_a0ncCtybPHj1Sx05maxcsNNSvTM5Cj7xgqwW8SABSkKSfWjQb3rbvobFjq`, real PI `pi_3Up6zWGaoSboSy2g1bCERdli`, charge `ch_3Up6zWGaoSboSy2g17PBn8Mp`, BT `txn_3Up6zWGaoSboSy2g1wWkymcn`; rendered German Checkout, presented TRY 1,368.34, settled USD 25.58 (mismatch vs GBP 20 lock) → expired/unapplied + Critical `StripeCaptureMismatch`.
  - Real Stripe refunds: `re_3Up7CIGaoSboSy2g0HMMZvls` ($15 on G), `re_3Up7CvGaoSboSy2g0eK3OKPD` ($10 on C), `re_3Up7CvGaoSboSy2g0HFmeVd7` ($15 on C), `re_3Up7DbGaoSboSy2g1uWMPK78` ($10 provider-originated on D).
  - Real Stripe dispute: `du_1Up7UQGaoSboSy2gd22olPa0` on Purchase E, charge `ch_3Up7UPGaoSboSy2g1tHOYXsH`, BT `txn_1Up7UQGaoSboSy2gxFchYsWf`, currently `under_review`.
  - Reconciliation probe charges: $1 PI `pi_3Up7wNGaoSboSy2g0XXNnv9Y` / `ch_3Up7wNGaoSboSy2g0XTEzX0u` / `txn_3Up7wNGaoSboSy2g0ChtSPF8`; $2 PI `pi_3Up7wSGaoSboSy2g1EBaNYQh` / `ch_3Up7wSGaoSboSy2g13bzkfCf` / `txn_3Up7wSGaoSboSy2g1YbBeg6r`.
- **Clearly labeled SYNTHETIC signed test-mode webhook events** (locally signed with test webhook secret; livemode=false; never represented as organic Stripe deliveries):
  - Checkout lifecycle events for Student F (`evt_qa_synthetic_f1_*`, `f2_*`, `f3_*`) in artifact 22.
  - Refund failure events (`evt_qa_synthetic_refund_pending_...`, `...failed...`) in artifact 23.
  - Dispute events (`du_qa_synthetic_won1`, `du_qa_synthetic_lost2`, `du_qa_synthetic_partial_refunded3`, `du_qa_synthetic_feerefund4`) in artifacts 19, 20, 27, 28; plus over-capacity refund `evt_qa_synthetic_overcap_c877d68c` in artifact 18.
  - Payout events (`evt_qa_synthetic_payout_*`, `evt_qa_synthetic_payout_recon_disagree_1797864761`) in artifacts 24/25.
- **Manual cleanup/recovery performed:** restored `OnlineSellingEnabled=true`, `CommissionShare=0.30`, `RefundWindowDays=14`; restored USD Exact route enabled; EUR disabled. One `Warning` `ProviderPayoutCanceled` finding was resolved through the admin resolve endpoint (`01a2990f-baa7-7d58-973b-14e3fcd8bd6b`, resolvedBy admin `00000000-0000-0000-0000-000000000003`). All other test DB rows, Stripe test objects, user-secret references, and synthetic events were left in place per instructions.

---

## 3. Story 1–25 Traceability Matrix

| # | Story (short) | Verdict | Evidence & key notes |
|---:|---|---|---|
| 1 | Configure Stripe account + enabled route with risk minimums | **PASS** | `01`, `02`, `03`, `04`. Authz 401/403 and validation negatives 400/409 pass. Defects: duplicate account/route 500 + stack trace/bearer header exposure, immutable update 500, disable empty body 415. |
| 2 | Student sees Stripe eligible for enabled price/currency | **PASS** | `04`, `05`. Methods returned USD Exact and GBP Adaptive; SYP no route 409; anonymous/tampered token 401; no tenant header 403. |
| 3 | Create hosted Checkout Session reusing Pending session; already-completed handling | **PASS** | `05`, `09`. Retry returned same local session `44ee937d-...` and same Stripe `cs_test_a0asos0...`; already-enrolled/completed method path returns controlled 409 per `10`. |
| 4 | Adaptive presents local currency, locks Purchase/Ledger to settlement gross | **BLOCKED** | `12`, `13`, `12-adaptive-de-page.png`. German hosted Checkout presented TRY 1,368.34; UK/US account settled USD 25.58 vs locked GBP 20 → safely failed with Critical `StripeCaptureMismatch`, zero Purchase. Clean Adaptive success blocked: USD Exact owns unique USD route; PresentmentMode immutable; USD Adaptive create 500. Route/account currency validation gap is Defect D5. |
| 5 | Unpaid `checkout.session.completed` creates no Purchase | **PASS** | `22`. Synthetic `evt_qa_synthetic_f1_unpaid_1797863534` → Skipped, session Pending, 0 Purchases. |
| 6 | `async_payment_failed` / `expired` idempotent → Expired + audit; fresh checkout | **PASS** | `22`. f1 expired ExpiredAt 14:32:14, redelivery DeliveryCount 2 no duplicate; f2 async failed ExpiredAt 14:32:58 failureReason `async_payment_failed`; f3 created. |
| 7 | Late money Expired → Completed atomically, preserved ExpiredAt | **PASS** | `22`. Real PI/BT + synthetic late paid event → Completed 14:37:45, ExpiredAt preserved 14:36:28, Purchase F Paid $25, balanced capture ledger. Observation: boolean `VerifiedLatePayment` not persisted (D7). |
| 8 | Capture mismatch → Expire/UnappliedReceipt + Critical; transient null BT retry | **PASS** | `12`. Real Adaptive mismatch produced UnappliedReceipt Dr ProviderAsset 25.58 / Cr UnappliedFunds 25.58, Expired session, Critical `StripeCaptureMismatch`, 0 Purchases. Null-BT retry branch verified statically/in fixture tests, not injected manually. |
| 9 | Webhook exact raw bytes, timestamp tolerance, rotated cache, API version mismatch off | **PASS** | `11`. Missing/forged/stale/tampered body/signature all 401 with `Webhook.MissingSignature`/`InvalidSignature`/`StaleSignature`; valid ignored event 200. Rotated-secret cache bypass and API version mismatch branch covered by static tests (not manually rotated). |
| 10 | `livemode` vs ProviderAccount.Environment isolation | **PASS** | `11`. Validly signed synthetic `livemode=true` event with only Test account → 401 `Webhook.InvalidSignature`, no DB row. |
| 11 | Duplicate deliveries, non-actionable events, distinct Event IDs sharing BT converge | **PASS** | `11`, `16`, `20`, `23`, `24`. Duplicate/ignored outcomes observed (`refund.updated`/`charge.refund.updated` Duplicate; `charge.refunded` Skipped; payout redelivery new event Duplicate; same BT disagreement flagged). |
| 12 | Student refund request eligibility/guards | **PASS** | `14`, `15`, `18`. RR1/RR2/RR3 created; duplicate open 409 `RefundRequest.AlreadyOpen`; open request blocks direct refund 409; over-capacity request 409 `RefundRequest.NoRefundCapacity`; full-disabled 409. |
| 13 | `RefundWindowDays` null/0 → `SelfServiceDisabled` distinct from `WindowExpired` | **BLOCKED** | `15`. `RefundWindowDays=0` → 409 `RefundRequest.SelfServiceDisabled`, restored 14. `WindowExpired` branch exists in code and tests (`RequestRefund.cs:69`, `StripeRefundsAndRequestsTests.cs:69`) but elapsed-time live test blocked (no sufficiently old Stripe purchase; read-only DB). |
| 14 | Student cancel/list refund requests | **PASS** | `14`. Own cancel 200, cancel again 409 `RefundRequest.InvalidTransition`; list 200; other student access denied/not visible. |
| 15 | Admin list/reject/approve request with amount/reason/RevokeAccess, dispatch Stripe refund | **PASS** | `14`, `16`. Student decide 403; admin reject 200; RR3 approved $15 → Pending Refund `01a298ee-a298-...`, Stripe `re_3Up7CIGaoSboSy2g0HMMZvls`, webhook `evt_3Up7CIGaoSboSy2g0Ng3YbVZ` Processed, Refund Succeeded, Purchase PartiallyRefunded, balanced RefundReversal. Timeout branch covered statically only. |
| 16 | Direct platform refund blocked by open request/dispute/pending; retry Pending idempotently; RevokeAccess | **PASS** | `16`, `17`. Direct refund blocked 409 `Refund.OpenRefundRequestExists`; direct $10 `re_3Up7CvGaoSboSy2g0eK3OKPD` Succeeded; retry same RefundId no duplicate; second $15 `re_3Up7CvGaoSboSy2g0HFmeVd7` with RevokeAccess=true → Purchase Refunded, enrollment Inactive, CourseRevocationState `9bc39612-...`. Pending ambiguous retry proven statically/in tests; live test covered Succeeded retry. |
| 17 | Refund webhooks created/updated/failed + legacy charge.refunded/updated; ledger/status/access sync | **PASS** | `16`, `23`. Real `refund.created` Processed, legacy `charge.refunded` Skipped, `refund.updated`/`charge.refund.updated` Duplicate; synthetic pending→failed → Failed, no ledger, Purchase remains Paid; redelivery duplicate no extra audit. Observation: failure_reason not persisted (D8). |
| 18 | Provider-originated refunds as external truth; over-capacity negative remaining + Critical; block local | **PASS** | `18`. Real Stripe refund $10 → Source Provider Succeeded; synthetic over-capacity $20 → Refund `01a298f5-...` Succeeded, Purchase Refunded, Critical `ProviderRefundOverCapacity` remaining -5.00 USD; subsequent local refund 409 `Refundability.ExceedsRemaining`, student request 409 `RefundRequest.NoRefundCapacity`. |
| 19 | `charge.dispute.created` records Open, zero ledger/Q41 deduction | **PASS** | `19`, `27`, `28`. Synthetic created events recorded Dispute Open with no ledger until withdrawal; real created event also hit race in D1. |
| 20 | `charge.dispute.funds_withdrawn` immutable withdrawal + fee once; DisputeLoss; reduce Q41 even already-refunded | **PASS** | `19`, `20`, `27`. Won/Lost cycles stamped withdrawal fee once; already-refunded Purchase C partial $10 withdrawal posted DisputeLoss pro rata + fee $15 and Critical `DisputeOverCapacity` (-10.00). |
| 21 | `charge.dispute.funds_reinstated` → DisputeWon restores split, retains or refunds fee; removes exposure | **PASS** | `19`, `28`. Won cycle retained $15 fee expense and restored $25 principal; Purchase F fee-refund case (`Fee=-1500`) posted DisputeWon with Dr ProviderAsset 10 + 15 / Cr AcademyPayable 7 / Cr PlatformRevenue 3 / Cr ProviderFees 15. |
| 22 | `charge.dispute.closed` paperwork only; Lost revokes access exactly once; status advances if withdrawal confirmed even closed first | **PASS** | `20`, `27`. Out-of-order closed-lost before withdrawn produced 1 DisputeLoss, 1 revocation, Purchase Refunded; redelivery Duplicate; C already-refunded dispute added exactly one Dispute revocation (in addition to earlier Refund revocation from prior refund), no duplicate on closed. |
| 23 | `payout.paid` records Payout + Dr Bank/Cr ProviderAsset; created ignored; failed/canceled findings | **BLOCKED** (real payout) — synthetic path PASS | `24`. Real `POST /v1/payouts` blocked: no external accounts in USD; restricted key cannot add/read; account payouts_enabled=false. Clearly labeled synthetic signed events verified: payout.created Skipped; payout.paid Processed Dr Bank 10 / Cr ProviderAsset 10, redelivery Duplicate; disagreement Critical; failed/canceled findings zero Bank writes. |
| 24 | Stripe reconciliation both kinds, overlapping fetch, missed webhooks, drift with in-transit payouts, immutable disagreement, degrade/recover | **FAIL** | `25`. Authz 401/403; run2 discovered $1 unlinked charge as UnappliedReceipt; detected Critical immutable-field disagreement ($5 local payout vs $2/0.36 Stripe charge); drift → Degraded. **Fail:** initial run lookback defect D2 missed the real dispute; recovery to Active not demonstrable while persistent historical Stripe balance drift remains. |
| 25 | Deterministic signed Stripe fixtures in PR CI + discovery-time secret-gated Test smoke with BLOCKED skip | **FAIL** | `26`. Signed fixture integration/unit suites and `StripeTestSmokeTests` seam exist and load user-secrets/env with explicit BLOCKED skip, no secret logging. **Fail:** no `.github/workflows` or other PR CI pipeline configuration in repo invokes them; `Makefile` has no test target. Tests not executed by manual-only constraint. |

---

## 4. Detailed Per-Scenario Results

> Raw request/response bodies, headers (redacted), DB SELECT outputs, full IDs, and event payloads are in the linked artifacts. Local webhook processing IDs shown below are DB `WebhookEvents.Id` correlation IDs where available.

### Stories 1–4 — Account, catalog, checkout, Adaptive pricing

**Story 1 — Provider account & route configuration — PASS (with Major error-handling/security defects)**
- Authz: unauthenticated `GET /payments/providers` → 401; student `GET /payments/providers` → 403; student `POST /payments/provider-accounts` → 403 (`artifacts/01-...`).
- Validation: invalid environment/status/provider name/missing external account → 400 with structured `ErrorOr` titles (`ProviderAccount.Environment`, `.Status`, `Provider.Name`, `NotEmptyValidator`). Route risk minimums: ShortHoldDays 13, ReserveRate 0.09, DisputeHoldDays 119 → 400 `ProviderCurrencyRoute.StripeRisk`; integration/settlement mismatch → 400 `SettlementCurrency`; unsupported SYP → 409 `Capability`; invalid presentment mode → 400.
- Create Stripe test account: `POST /payments/provider-accounts` → 201, id `01a298c0-efe2-72fb-ae65-9265306265b2`, external `acct_1SED1TGaoSboSy2g`.
- Observed defects: duplicate account → 500 EF `DbUpdateException`/Postgres 23505 `UQ_ProviderAccounts_Identity` with stack trace incl. `Authorization: Bearer [REDACTED]` header echo; duplicate/invisible route → 500 `UQ_ProviderCurrencyRoutes_Account_IntegrationCurrency`; re-enable vs configure route behavior; update `PresentmentMode` → 500 Postgres 55000 `Provider currency route identity is immutable`; disable endpoint with empty body → 415; disable with JSON → 204 (`POST .../disable` requires body). See `02`, `03`, `13`.
- Settings: `PUT /payments/academy-payment-settings` `{onlineSellingEnabled:true, commissionShare:0.30, refundWindowDays:14}` → 200; final restored values verified.

**Story 2 — Checkout method eligibility — PASS**
- `GET /payments/products` with tenant header → 200 product/prices; without tenant header → 403.
- Created GBP price `467ccd44-1e01-4242-b16d-fb83e4fe3534` → 201; duplicate active USD price → 409 `Price.ActiveExists`; invalid currency `XXX` → 400 `Money.Currency`; negative amount → 400 validation.
- `GET /payments/checkout/methods`:
  - student USD price → 200 method USD Exact route `6bf01021-...`;
  - student GBP price → 200 method GBP Adaptive route `15803c44-...`;
  - SYP price no Stripe route → 409;
  - anonymous → 401; tampered token → 401.

**Story 3 — Hosted checkout session idempotency — PASS**
- `POST /payments/checkout/sessions` Student A USD Exact → 200 session `44ee937d-bb2a-4e09-a621-8aba799c9bad`, Stripe `cs_test_a0asos0VTPlZV5qtenknJnRWx49Z7SruPePH2LpVkpUvXkLBun6B7FCo3r`, hosted URL returned, expires 2026-12-22T13:24:00Z.
- Retry same student/product/price/route → 200 same `CheckoutSessionId` and same `ExternalCheckoutId` (single Stripe Session, no duplicate charge).
- Mismatched GBP route on USD price → 409; unknown product → 404; anonymous → 401. Completed session handling code returns controlled conflict `Checkout.ProviderSessionAlreadyCompleted` rather than 500; after entitlement active methods checks reflect enrollment.
- Real browser checkout screenshots `06`, `07`, `08`; real payment captured Purchase A `61dfb885-...` (`artifacts/09`), enrollment Active (`10`).

**Story 4 — Adaptive Pricing — BLOCKED (presentment + safe mismatch PASS; clean settlement branch blocked)**
- Enabled GBP Adaptive route. Created real Stripe hosted Checkout Session `9d6679c4-e7a7-4262-837c-02dd13ec3dd1` / `cs_test_a0nc...` with DE locale; headless browser screenshot `12-adaptive-de-page.png` showed German UI and presented TRY 1,368.34.
- Locked Price/route remained GBP 20.00. Stripe US/USD account settled charge in USD 25.58 (BT `txn_3Up6zWGaoSboSy2g1wWkymcn`, fee 1.30); signed webhook `evt_1Up6zYGaoSboSy2gFh6GBII2` processed; session expired with audit `CheckoutSessionExpiredFromNonExactReceipt`; ProviderTransaction `01a298de-d89c-772c-8423-d4394b2c0211` UnappliedReceipt capture 25.58 USD; ledger Dr ProviderAsset 25.58 / Cr UnappliedFunds 25.58; zero Purchases; Critical `StripeCaptureMismatch` “expected 20.0000 GBP, observed 25.58 USD”.
- Attempted to create USD Adaptive route: disabled USD Exact → 204, POST USD Adaptive → 500 unique constraint even though disabled; re-enabled USD Exact → 200 (`13`). Because `PresentmentMode` identity is immutable and USD route unique constraint blocks replacement, no clean Adaptive successful Purchase can be demonstrated on this account. Route configuration also fails to reject/route-separate an Adaptive route whose settlement differs from account settlement currency (Defect D5).

### Stories 5–8 — Checkout lifecycle & capture mismatch

**Story 5 — Unpaid checkout completed — PASS**
- Student F session f1 `ae7112fe-6385-4f06-bcf9-137ea7a24e41` / Stripe `cs_test_a05lj...`.
- Synthetic signed `checkout.session.completed` `payment_status=unpaid`, event `evt_qa_synthetic_f1_unpaid_1797863534` → HTTP 200, local WebhookEvents ProcessingOutcome `Skipped`, session stays `Pending`, zero Purchases (`artifacts/22`).

**Story 6 — Expired / async failed idempotent + fresh checkout — PASS**
- f1 synthetic `checkout.session.expired` `evt_qa_synthetic_f1_expired_1797863534` → Expired, ExpiredAt 14:32:14; audit `CheckoutSessionExpired` payload `failureReason:null`. Redelivery same event HTTP 200 with local eventId `01a29904-77b3-7f19-b3d8-69e0d70790cb`, `isNew:false`, DB DeliveryCount=2, no duplicate state/audit.
- Fresh session f2 `1206254a-...` created → 200. Synthetic `checkout.session.async_payment_failed` `evt_qa_synthetic_f2_async_failed_1797863578` → Expired ExpiredAt 14:32:58, audit `failureReason:"async_payment_failed"`. Fresh f3 created afterward.

**Story 7 — Late money on Expired session — PASS (observation D7)**
- f3 `1f46dd5d-dc8b-46de-bd4c-3bb188e63d94` first expired via `evt_qa_synthetic_f3_expired_1797863788` (ExpiredAt 14:36:28).
- Real standalone Stripe test PI `pi_3Up7ifGaoSboSy2g1EAV6ajr` / charge `ch_3Up7ifGaoSboSy2g1OQrF1MN` / BT `txn_3Up7ifGaoSboSy2g1NHSosBT` ($25, fee $1.03).
- Synthetic late `checkout.session.completed` `evt_qa_synthetic_f3_late_paid_1797863884` → normalizer fetched real BT, exact match; session `Completed` CompletedAt 14:37:45, ExpiredAt preserved 14:36:28; Purchase F `52e44fb6-ca11-4670-83fc-d0a6bd9d94d8` Paid $25 USD; ProviderTransaction `01a29909-d31b-7d20-af64-365eef2dc1e5`; balanced Capture ledger Dr ProviderAsset 25 / Cr AcademyPayable 17.50 / Cr PlatformRevenue 7.50 + fee Dr ProviderFees 1.03 / Cr ProviderAsset 1.03.
- Observation: `VerifiedLatePayment` is enforced as the Expired→Completed guard in `CapturePurchase`, but no column/audit payload persists the boolean itself (D7).

**Story 8 — Capture mismatch & null BT — PASS (real mismatch branch; null-BT retry not manually injected)**
- Real Adaptive mismatch detailed in Story 4/artifact `12`; session expired, UnappliedReceipt, Critical mismatch, zero Purchase, ProviderTransaction marked unapplied. Static inspection/tests cover missing/null BT fetch failure and retry/sweeper path (`StripeEventNormalizer` / integration tests in `26`); manual live injection of a transient null BT was not performed.

### Stories 9–11 — Webhook security & convergence

**Story 9 — Signature verification — PASS**
- Missing signature → 401 `Webhook.MissingSignature`; forged signature → 401 `Webhook.InvalidSignature`; stale valid timestamp t=now-3600 (tolerance 300s) → 401 `Webhook.StaleSignature`; valid signature with one trailing-space body tamper → 401 `Webhook.InvalidSignature`; valid signed synthetic ignored event (`payment_intent.succeeded`, livemode=false) → 200 local event `01a298d5-77ac-70b7-ad92-f90c0a9a04ba` Skipped (`artifacts/11`).
- Rotated-secret cache bypass and `throwOnApiVersionMismatch:false` are implemented/covered by static fixture tests (`26`) but not manually reproduced with a rotated secret.

**Story 10 — Test/Live isolation — PASS**
- Validly signed synthetic event with `livemode=true` against only Test provider account → 401 `Webhook.InvalidSignature` “No matching active or degraded Stripe Provider Account is configured for this webhook.” No WebhookEvents row inserted. Real Stripe event metadata fetched confirms `livemode:false`, API version `2025-09-30.clover`.

**Story 11 — Duplicate/ignored/non-actionable convergence — PASS**
- Organic event `evt_1Up6ijGaoSboSy2g4B9E56YO` redelivered with fresh valid signature → HTTP 200 `{"eventId":"01a298ce-eddd-716f-a78e-8777f768470c","isNew":false}`, DeliveryCount=2, no duplicate financial entries.
- Unsubscribed/ignored synthetic event stored once with `Skipped` (no infinite retry); refund duplicate/related events `refund.updated` and `charge.refund.updated` stored `Duplicate`; payout redelivery with new event ID `Duplicate`; distinct event ID carrying same BT detected as immutable disagreement rather than bad duplicate write.

### Stories 12–18 — Refund requests, approvals, direct/provider refunds

**Story 12 — Refund request eligibility/guards — PASS**
- RR1 on Purchase G created `Requested`; duplicate open request → 409 `RefundRequest.AlreadyOpen` (artifact `14`).
- Open request blocks direct platform refund → 409 `Refund.OpenRefundRequestExists` (artifact `17`).
- Over-capacity Purchase D subsequent student request → 409 `RefundRequest.NoRefundCapacity` (artifact `18`). Full-disabled request 409 (`15`). Negative remaining blocks local refunds.

**Story 13 — Refund window disabled vs expired — BLOCKED**
- Set `refundWindowDays=0` via `PUT` → 200; student request on paid purchase → 409 `RefundRequest.SelfServiceDisabled`; restored `14` → 200 (`15`).
- `RefundRequest.WindowExpired` exists in `RequestRefund.cs:69` and integration fixture (`StripeRefundsAndRequestsTests.cs:69`), but no sufficiently old Stripe purchase existed and DB is read-only for QA, so elapsed-time live branch could not be exercised. Distinct error code mapping statically confirmed.

**Story 14 — Student cancel/list — PASS**
- RR1 cancel → 200; cancel again → 409 `RefundRequest.InvalidTransition`; `ListStudentRefundRequests` → 200. Student C attempting to cancel/list G's request denied/not exposed; audit logs `RefundRequestCreated`, `RefundRequestCancelled`, `RefundRequestRejected` present.

**Story 15 — Admin approve/reject/list — PASS**
- RR2 admin reject → 200; student decide attempt → 403.
- RR3 admin approval partial $15 (Platform, ReasonCode `RequestedByCustomer`, RevokeAccess=false) → 200 `refundRequestStatus: Approved`, `refundId: 01a298ee-a298-716e-b91f-7db54482471c`, `refundStatus: Pending`, `externalRefundId: re_3Up7CIGaoSboSy2g0HMMZvls`; Response body has null failure fields. Stripe API refund `re_3Up7CIGaoSboSy2g0HMMZvls` $15 `succeeded`, BT `txn_3Up7CIGaoSboSy2g04ICcqP2` amount -1500 fee 0; local `Refund` Pending initially then webhook `evt_3Up7CIGaoSboSy2g0Ng3YbVZ` `refund.created` Processed → Succeeded; Purchase G `PartiallyRefunded`; ProviderTransaction Refund Outgoing `01a298ee-b246-...`; RefundReversal Dr AcademyPayable 10.50 / Dr PlatformRevenue 4.50 / Cr ProviderAsset 15.00; audit `RefundRequestApproved`, `RefundReserved`, `RefundProviderAccepted`, `RefundSucceeded` (`16`). Stripe timeout/committed Pending-return branch not injected live; covered in static fixture suite.

**Story 16 — Direct platform refunds and retry — PASS**
- Direct refund on C with open RR blocked 409 `Refund.OpenRefundRequestExists`.
- Direct partial $10 approved via admin → Refund `01a298ef-96fa-...` Succeeded, Stripe `re_3Up7CvGaoSboSy2g0eK3OKPD`, BT etc.; retry same RefundId → 200 same result, Stripe refunds list shows no duplicate (real Stripe list had exactly 10+15 refunds).
- Second direct $15 with `revokeAccess=true` → Refund `01a298f0-ca4b-...` Pending then Succeeded via real webhook, Stripe `re_3Up7CvGaoSboSy2g0HFmeVd7`; Purchase C Refunded at 14:10:49; enrollment Inactive; CourseRevocationStates CorrelationId `9bc39612-3382-4489-8db0-5944f22e6bda`, CauseType Refund. Ledger reversals pro rata for both refunds (`17`).

**Story 17 — Refund webhooks and failed refund — PASS (observation D8)**
- Real refund webhooks for RR3: `evt_3Up7CIGaoSboSy2g0Ng3YbVZ` `refund.created` Processed; `evt_3Up7CIGaoSboSy2g03CHt1F3` `charge.refunded` Skipped; `evt_3Up7CIGaoSboSy2g0OJzgMUY` `refund.updated` Duplicate; `evt_3Up7CIGaoSboSy2g0Q8mUcnf` `charge.refund.updated` Duplicate (`16`).
- Failed path on Purchase F: synthetic `evt_qa_synthetic_refund_pending_1797864013` `refund.created` pending → Refund `01a2990b-be76-7ad2-b76d-65012b250795` Source Provider, `re_qa_synthetic_pending_fail_1`, Pending $5; synthetic `evt_qa_synthetic_refund_failed_1797864013` `refund.failed` → Pending→Failed, no ledger reversal, Purchase F remains Paid. Redelivery with distinct event `evt_qa_synthetic_refund_failed_again_1797864013` → Duplicate; one `RefundFailed` audit (`23`). Stripe failure reason was not persisted (schema/audit lack failure reason column); D8.

**Story 18 — Provider-originated refunds & over-capacity — PASS**
- Real Stripe API refund $10 `re_3Up7DbGaoSboSy2g1uWMPK78` on D → Refund `01a298f2-470d-741d-abae-ab5134ef2adb` Source Provider Succeeded; Purchase D Refunded.
- Clearly labeled synthetic over-capacity signed `refund.created` `evt_qa_synthetic_overcap_c877d68c` / `re_qa_synthetic_overcap_c877d68c` $20 on same PI → Refund `01a298f5-5b92-77d7-b67f-6316025f79c4` Source Provider Succeeded; Purchase D remained Refunded; Critical finding `ProviderRefundOverCapacity` remaining -5.0000 USD; subsequent local refund 409 `Refundability.ExceedsRemaining`; student request 409 `RefundRequest.NoRefundCapacity`; audit logs retained (`18`).

### Stories 19–22 — Disputes

**Story 19 — Dispute created — PASS**
- Synthetic `charge.dispute.created` on Purchase A/C/F created `Disputes` rows `Open` and posted zero ledger entries until withdrawal (`19`, `27`, `28`). Real Stripe test-card dispute also created event rows but hit the capture race defect D1 (`21`).

**Story 20 — Dispute withdrawn & loss accounting — PASS**
- Won cycle on A (`du_qa_synthetic_won1`): events `evt_qa_synthetic_d1_created_1797863340`, `...withdrawn_1797863368`, `...reinstated_1797863393`, `...closed_won_1797863393`; ProviderTransactions `txn_qa_synthetic_d1_withdrawn` Outgoing 25 fee 15 and `txn_qa_synthetic_d1_reinstated` Incoming 25 fee 0; DisputeLoss Dr AcademyPayable 17.50 + Dr PlatformRevenue 7.50 + Dr ProviderFees 15 / Cr ProviderAsset 25+15; DisputeWon restores 25 principal (fee retained expensed) (`19`).
- Lost out-of-order cycle on A (`du_qa_synthetic_lost2`): `evt_qa_synthetic_d2_closed_lost_1797863425` delivered before `...withdrawn...`; withdrawal booked once (25 + fee 15; ProviderTransaction `txn_qa_synthetic_d2_withdrawn` 25 fee 15); redelivery closed-lost different event `...closed_lost_again...` → Duplicate (`20`).
- Already-refunded Purchase C partial $10 synthetic `du_qa_synthetic_partial_refunded3`: events `evt_qa_synthetic_created_1797865271`, `...funds_withdrawn_1797865272`, `...closed_1797865273`; Dispute `01a2991e-efa0-704f-ade3-96b80b036769` Lost amount 10, fee 15; Purchase remains Refunded; DisputeLoss pro rata (AcademyPayable 7, PlatformRevenue 3, ProviderFees 15, ProviderAsset 10+15); Critical `DisputeOverCapacity` “...pushed Remaining Refundable / Academy Payable negative (-10.0000 USD)” (`27`).

**Story 21 — Dispute reinstated / Won fee refund — PASS**
- `du_qa_synthetic_won1` reinstatement posted DisputeWon restoring 25 principal, retained 15 dispute fee expensed (`19`).
- Fee-refund case `du_qa_synthetic_feerefund4` on F: synthetic events `evt_qa_synthetic_feerefund_created_1797865312`, `...withdrawn_1797865313`, `...reinstated_1797865314`, `...closed_1797865315`; BT withdrawal fee 1500, reinstatement fee -1500; ProviderTransactions `txn_qa_synthetic_feerefund4_withdrawn` / `...reinstated` 10 USD fee 15; DisputeWon Dr ProviderAsset 10 + 15 / Cr AcademyPayable 7 / Cr PlatformRevenue 3 / Cr ProviderFees 15; Purchase F remains Paid; Dispute `01a2991f-90e8-7c2a-b54c-fa6b288b0609` Won (`28`).

**Story 22 — Dispute closed / Lost revocation/status — PASS**
- Out-of-order Lost on A: closed delivered before withdrawal, then withdrawal → Purchase A Refunded at 14:30:25, enrollment Inactive, exactly one `DisputeLoss` entry and one CourseRevocationState (CorrelationId `9c8c81ec-d714-46d5-a6f5-671005c00493`, CauseType Dispute); closed redelivery Duplicate (`20`).
- Partial already-refunded C dispute added exactly one new Dispute revocation at 15:01:15.413347 SourceId Purchase C in addition to prior Refund revocation from full refund; no extra revocation/ledger from closed event (`27`). Purchase status advancement and idempotent revocation verified.

### Stories 23–25 — Payouts, reconciliation, release gates

**Story 23 — Payouts — BLOCKED (real) / PASS (synthetic signed path)**
- Real Stripe payout blocked by environment: account `acct_1SED1TGaoSboSy2g` has `payouts_enabled:false`, `charges_enabled:false`, `capabilities:{}`; `POST /v1/payouts` returns invalid_request_error “Sorry, you don't have any external accounts in that currency (usd).”; external accounts API returns `more_permissions_required` (restricted key); adding test bank account fails “You cannot use this method on your own account.” (`24`).
- Clearly labeled synthetic signed Stripe webhook results:
  - `evt_qa_synthetic_payout_created_1797864264` (`payout.created`) → Skipped, zero writes.
  - `evt_qa_synthetic_payout_paid_1797864264` (`payout.paid`, `po_qa_synthetic_paid_1`, BT `txn_qa_synthetic_payout_paid_1` $10) → Processed; ProviderTransaction `01a2990f-9a78-7b47-b1db-e4b317e89643` Type Payout Outgoing $10 fee 0; ledger entry `01a2990f-9a88-7a8d-a452-f002feaea69d` Dr Bank 10 / Cr ProviderAsset 10; audit `ProviderPayoutRecorded`. Redelivery new event `evt_qa_synthetic_payout_paid_again_1797864264` → Duplicate, no new ledger.
  - `evt_qa_synthetic_payout_disagree_1797864264` reuses same BT with different payout amount → Processed + Critical `ProviderPayoutFieldDisagreement`, zero extra ledger.
  - `evt_qa_synthetic_payout_failed_1797864264` → Critical `ProviderPayoutFailed` (failure `account_closed`), zero Bank write.
  - `evt_qa_synthetic_payout_canceled_1797864264` → Warning `ProviderPayoutCanceled`, zero Bank write.
- Synthetic labels and payload IDs are in `artifacts/24-payouts.txt`. Final state includes one resolved Warning finding from this path and remaining Critical payout findings.

**Story 24 — Reconciliation — FAIL (defect D2; partial paths pass)**
- Authz negatives: unauthenticated run 401; student run/list runs/list findings/refund-requests direct refund 403/401 as applicable; admin resolve nonexistent 404; invalid run kind 400; nonexistent provider account 404 (`25`).
- First `LedgerVsProvider` run `01a29913-b164-7ed8-a8a0-0b0e84172265` (14:48:54–14:48:59Z): counts `syncedUntil: 2026-12-21T14:48:54.3789070Z`, `appliedCount:0`, `findingsCount:1`, `transactionsChecked:1`, `balancesChecked:true`; Critical `BalanceDrift` expected ProviderAsset 34.40 vs observed Stripe available 1654.37 + pending 197.95 = 1852.32 (delta 1817.92); ProviderAccount auto-degraded to `Degraded`. It checked only 1 BT and missed the real 14:23 dispute.
- Real Stripe probes $1/$2 + synthetic payout `evt_qa_synthetic_payout_recon_disagree_1797864761` reusing $2 BT with local payout $5 fee 0.
- Second run `01a29917-3230-725e-8771-a96672cf3851` (14:52:43–14:52:50Z): counts `syncedUntil: 2026-12-21T14:52:43.9680250Z`, `appliedCount:1`, `findingsCount:2`, `transactionsChecked:3`, `unappliedPayments:1`; discovered $1 Stripe BT as local ProviderTransaction `01a29917-4d13-713d-9461-fe8da96e3267` Capture $1 fee 0.33, posted UnappliedReceipt Dr ProviderAsset 1 / Cr UnappliedFunds 1 + Warning `StripeBalanceTransactionUnlinked`; detected Critical `ImmutableFieldDisagreement` AggregateId `01a29917-2a70-71cd-9789-48c9f2370ed0` DB=(5 USD, fee 0) vs Stripe=(2 USD, fee 0.36); Critical BalanceDrift expected 30.40 vs observed 1854.63 (delta 1824.23).
- `ProviderHealth` run `01a29917-b347-7dcf-9bd6-4d51203d52ea` (14:53:16–14:53:19Z): `accountHealthy:false`, Critical BalanceDrift persists, account stays `Degraded`. Admin runs list 200; unresolved findings list 200; resolve Warning `01a2990f-baa7-7d58-973b-14e3fcd8bd6b` → 200 resolved at 14:53:19.832679Z. Clean recovery to `Active` was not reachable while historical Stripe test-account balance drift remains (104 all-time BTs from 2025-10-05 to 2026-12-21 net $1854.63 vs local initialized-from-zero ledger + synthetic flows).
- **FAIL cause:** Initial lookback/watermark defect D2 caused first run `transactionsChecked=1` and failed to heal missed events; furthermore recovery path untested/blocked by persistent drift.

**Story 25 — Release gates — FAIL (static only; tests not run)**
- Static inventory (`26-story25-static-inspection.txt`): deterministic signed fixture integration tests exist (`StripeCheckoutAndCaptureTests`, `StripeRefundsAndRequestsTests`, `StripeDisputesTests`, `StripePayoutsAndReconciliationTests`) plus Stripe unit tests and HMAC helper in `Abstractions/StripeTestFactory.cs`. `StripeTestSmokeTests` uses `[StripeTestFact]` discovery-time credential check loading `AlphaZero.API` user-secrets with env fallback (`STRIPE_TEST_*`), sets explicit `Skip = "BLOCKED..."` when absent, never logs secrets, exercises real Stripe test Checkout/PI/Refund/Balance/webhook/recon health.
- **FAIL:** No `.github/workflows` (only `.github/copilot-instructions.md`), no GitLab/Azure/Buildspec/Jenkins/CircleCI pipeline, and `Makefile` has no test target; deterministic signed Stripe tests are not wired into PR CI in this repository. Manual-only constraint also prohibited running these tests; smoke seam exists but was not executed.

---

## 5. Defects & Observations

| ID | Severity | Area / Story | Defect / Observation | Evidence / Reproduction |
|---|---|---|---|---|
| **D1** | **Critical** | Stripe webhooks / Dispute lifecycle (Stories 19, 20, 22, 24) | Real dispute events delivered before the capture webhook is processed are marked Processed with Critical `UnappliedCaptureDispute` and never reapplied after Purchase creation. No retry/sweeper heals them; local Dispute, withdrawal transaction, ledger, and revocation are missing while Stripe has an active dispute/withdrawal. | Card `4000000000000259` on Student E. Stripe `du_1Up7UQGaoSboSy2gd22olPa0` / BT `txn_1Up7UQGaoSboSy2gxFchYsWf` (-$25 + $15 fee). Webhook order (artifact `21`): `charge.dispute.created` `evt_1Up7URGaoSboSy2g7SdEGJ9c` received 14:23:03.804888, `charge.dispute.funds_withdrawn` `evt_1Up7URGaoSboSy2ggKIgiU48` 14:23:04.085323, `checkout.session.completed` `evt_1Up7URGaoSboSy2gQjMP1lj1` 14:23:04.811097. Findings: Critical `UnappliedCaptureDispute`; DB Disputes for real id = 0, movement rows = 0; Purchase E `61c25012-...` remains Paid. Expected eventual convergence after Purchase exists; observed silent permanent skip. |
| **D2** | **High** | Reconciliation lookback / watermark (Story 24) | Initial `LedgerVsProvider` fallback uses latest local `ProviderTransaction.OccurredAt` minus 15m overlap instead of null/initial lookback when no persisted `syncedUntil` exists; anomaly/health runs without watermark can also obscure earlier watermark. Missed real dispute/older unapplied events are not discovered. | Artifact `25`. First operator run checked only `transactionsChecked=1`, start ~14:29:24 from latest synthetic payout at 14:44:24 minus 15m, missing real 14:23 dispute. Code: `ReconciliationStore.GetLastSyncedUntilAsync` + `StripeReconciler`. Successful second run only discovered $1 charge because anchor moved; real dispute remained missing. |
| **D3** | **High** | Release gate / Story 25 | Deterministic signed Stripe fixture tests and secret-gated Test smoke seam exist, but no PR CI configuration exists in repo to execute them; no test target in Makefile. Release-gate requirement unmet. | Artifact `26`; `.github` has only `copilot-instructions.md`; no `.github/workflows` or other pipeline files; `git ls-files` and `Makefile` inspect. |
| **D4** | **High** | Provider/route configuration error handling & info disclosure (Story 1) | Duplicate provider account/route and immutable route update produce HTTP 500 EF/Postgres exceptions with stack traces instead of 4xx domain errors. `DeveloperExceptionPage` echoes request headers including `Authorization: Bearer ...` (redacted in evidence) in 500 responses. Disable route endpoint with empty body returns 415 rather than handling/validating; route presentment mode cannot be updated without immutable-trigger 500. Unique constraint also sees disabled routes, preventing replacing USD Exact with USD Adaptive. | Artifacts `02`, `03`, `13`: duplicate account → 500 `UQ_ProviderAccounts_Identity`; duplicate/USD Adaptive route → 500 `UQ_ProviderCurrencyRoutes_Account_IntegrationCurrency`; update EUR mode → 500 55000 `Provider currency route identity is immutable`; headers band `Authorization: Bearer [REDACTED]` in 500 stack output; `POST .../disable` empty body → 415. Repro with admin POST duplicate payload / update presentment mode / empty body. |
| **D5** | **High** | Adaptive route capability/settlement validation (Story 4) | Route configuration permits GBP Adaptive route on a US/USD Stripe account without validating that the connected account can settle the locked settlement currency, causing real Adaptive charges to settle USD and always trigger Critical `StripeCaptureMismatch`; cannot configure USD Adaptive because USD Exact holds unique `(ProviderAccount, IntegrationCurrency)` key and `PresentmentMode` identity is immutable. | Artifacts `12`, `13`: German Checkout presented TRY 1,368.34, settled USD 25.58 vs locked GBP 20; `StripeCaptureMismatch`; USD Exact disabled 204, USD Adaptive create 500 unique constraint, USD Exact re-enabled 200. Expected either account-settlement-compatible routing or explicit capability/account validation; clean Adaptive successful Purchase not possible. |
| **D6** | **Medium** | QA setup / Registration flow | Documented student registration flow failed: `register-student` followed by `login-principal` returned 403 `Auth.ManagedPrincipal`. Worked around using admin principal API to create tenant students; documentation/flow needs fix or clarification. | Observed during student setup this session; no separate raw artifact captured before workaround. Workaround script `/tmp/qa_new_student.sh` used admin principal + `tenantId`; resulting student IDs in §2. |
| **D7** | **Low** | Late payment observability (Story 7) | `VerifiedLatePayment` is a transient normalized/capture flag; late Expired→Completed is enforced, but boolean is not persisted in CheckoutSessions/Purchases/audit payload, reducing post-hoc audit observability. | Artifact `22`: f3 Completed with ExpiredAt preserved and late event Processed; no persisted boolean column/payload. |
| **D8** | **Low** | Refund failure observability (Story 17) | Stripe refund `failure_reason` is not persisted in Refund schema/audit payload; `RefundFailed` audit records only refundId/purchaseId/externalRefundId. Failure state transition itself works. | Artifact `23`: synthetic `refund.failed` with `failure_reason=expired_or_canceled_card` → Failed, no ledger, audit lacks reason. |
| **D9** | **Info / Low** | Unapplied receipt ledger (Story 8) | Observed UnappliedReceipt ledger posts gross ProviderAsset debit (e.g., 25.58 USD) without posting Stripe fee (1.30) to ProviderAsset/ProviderFees; may contribute to future drift when receipt is later applied/resolved. Spec does not explicitly state net treatment; verify intended accounting. | Artifact `12`: ProviderTransaction fee 1.30, ledger Dr ProviderAsset 25.58 / Cr UnappliedFunds 25.58. |

---

## 6. Blocked Items & Environment Limitations

1. **Story 4 clean Adaptive successful purchase (BLOCKED):** USD/USD test account + unique USD route + immutable PresentmentMode prevented a clean Adaptive USD-successful capture; GBP Adaptive produced TRY presentment but USD settlement mismatch (safely caught). See D5.
2. **Story 13 elapsed `WindowExpired` (BLOCKED):** no sufficiently old Stripe purchase on QA tenant and DB read-only; disabled `RefundWindowDays=0` path verified; `WindowExpired` static code/test reference confirmed.
3. **Story 23 real Stripe payout object (BLOCKED):** account `acct_1SED1TGaoSboSy2g` has no external bank account and `payouts_enabled:false`; restricted test key cannot manage external accounts; Stripe rejects adding external account to own account. Product payout webhook/accounting path verified via clearly labeled synthetic signed events.
4. **Story 24 clean account auto-recovery (BLOCKED):** Stripe test account contains 104 historical BalanceTransactions from 2025-10-05 to 2026-12-21 net $1854.63, while local ledger initialized from $0 plus deliberately synthetic flows; drift remains Critical so `ProviderHealth` keeps account Degraded and cannot demonstrate transition back to Active without mutating/balancing historical data.
5. **Story 24 real dispute closure (BLOCKED):** Stripe real test dispute `du_1Up7UQGaoSboSy2gd22olPa0` remains `under_review` (Stripe test helper close 404; close attempt rejected “Disputes can't be updated once evidence has been submitted”), so organic Won/Lost closure of that real dispute could not be observed; synthetic signed dispute events exercised the lifecycle.
6. **Story 25 test execution (BLOCKED by manual-only rule):** integration/smoke tests were inspected statically only and not run; additionally no PR CI pipeline exists to run them (D3).
7. **Transient null BalanceTransaction retry, rotated-secret cache bypass, Stripe timeout partial-success branches:** statically/fixture covered but not manually injected live; called out under respective stories as residual manual gaps.

---

## 7. Final Environment State

Detailed raw snapshot: `artifacts/29-final-state.txt`.

- **API process:** PID `142819`, `Healthy` at `https://localhost:7016/health`; log `.scratch/payments-slice-4/artifacts/apphost.log`.
- **ngrok:** `https://storable-handshake-cupping.ngrok-free.dev`; Stripe webhook endpoint `we_1Up6J5GaoSboSy2gfUeWaR4b` status `enabled`, URL `.../payments/webhooks/stripe`, `livemode:false`.
- **Stripe provider account:** `01a298c0-efe2-72fb-ae65-9265306265b2`, Status **`Degraded`**, UpdatedAt `2026-12-21 14:48:59.29708+00`.
- **Routes:** USD Exact `6bf01021-380d-4f29-8ec3-20ad177fa05e` enabled; GBP Adaptive `15803c44-10cb-45c3-a5d3-87cdb80ad405` enabled; EUR Exact `e05b9860-b898-4737-9ddc-6ebbeb5a7633` disabled.
- **Settings restored:** `onlineSellingEnabled=true`, `commissionShare=0.3000`, `refundWindowDays=14` for tenant `9ac6bf72-f911-452e-a43a-ae9b3e26238c`.
- **QA Stripe purchases:**
  - A `61dfb885-9c1e-424c-94cb-8e0223265e24` — Refunded (via synthetic Lost dispute D2 after Won cycle); Student A enrollment Inactive, one Dispute revocation.
  - G `928aec1c-7870-4898-97cb-9f425c298ea3` — PartiallyRefunded ($15 RR3); Student ShamCash `f95610f9-...` enrollment Active.
  - C `43786df4-bb37-47b7-a1ab-11d6a0ce9fca` — Refunded; enrollment Inactive; two revocation states (Refund + Dispute from synthetic partial already-refunded test).
  - D `8edc46d2-005f-41ad-9063-7e829cf49985` — Refunded; enrollment Inactive; one Refund revocation.
  - E `61c25012-1921-4b32-bb16-84b816d90be6` — Paid; enrollment Active; real dispute `du_1Up7UQGaoSboSy2gd22olPa0` remains `under_review` and **untracked locally** (D1).
  - F `52e44fb6-ca11-4670-83fc-d0a6bd9d94d8` — Paid; enrollment Active; failed synthetic pending refund left Failed with no ledger; synthetic fee-refund Won dispute left Won; Paid.
- **QA refunds:** 5 Succeeded (RR3 $15 on G; direct $10 + $15 on C; provider $10 real + $20 synthetic on D) + 1 Failed synthetic $5 on F (`01a2990b-be76-...`).
- **QA disputes:** synthetic Won `du_qa_synthetic_won1` (A), Lost `du_qa_synthetic_lost2` (A), Lost `du_qa_synthetic_partial_refunded3` (C, 10 USD), Won `du_qa_synthetic_feerefund4` (F, 10 USD with returned fee). Real dispute `du_1Up7UQGaoSboSy2gd22olPa0` has 0 local rows.
- **Reconciliation/findings:** QA-relevant unresolved findings include Critical `BalanceDrift` 3, `DisputeOverCapacity` 1, `ImmutableFieldDisagreement` 1, `ProviderPayoutFailed` 1, `ProviderPayoutFieldDisagreement` 1, `ProviderRefundOverCapacity` 1, `StripeCaptureMismatch` 1, `UnappliedCaptureDispute` 3 (includes default final-state count; real + historical failed refund dispute path), Warning `StripeBalanceTransactionUnlinked` 1. One Warning payout-canceled finding resolved. Preexisting unrelated findings noise remains (e.g., StaleInvoiceLookupFailed 978, ProviderAccountProbeFailed 652, TransactionsSyncFailed 326, plus ShamCash historical rows) and was not caused by this QA.
- **Stripe balance:** available 1,654.37 USD + pending 200.26 USD = 1,854.63 USD. Local USD `ProviderAsset` ledger net debit = **5.40 USD** (historical all-time account balance vs local ledger + synthetic movements), hence drift Critical/Degraded expected in this test state; this is not presented as real customer money loss.
- **Webhook outcome counts (Stripe account):** Processed 38, Duplicate 11, Skipped 7.
- **Repository:** no source/test/config/script edits or commits; `git status --porcelain` shows only the requested untracked `.scratch/payments-slice-4/manual-e2e-report.md` (artifacts directory is ignored by `.gitignore` `artifacts/` pattern; Playwright raw directory moved to `artifacts/playwright-cli-raw/`). User secrets untouched; all test rows/Stripe test objects left as requested.

---

## 8. Orchestrator Handoff Summary

- **Report path:** `.scratch/payments-slice-4/manual-e2e-report.md`
- **Verdict:** **FAIL** — 20 PASS / 2 FAIL (Stories 24, 25) / 3 BLOCKED (Stories 4, 13, 23).
- **Notable defects:** Critical real dispute-before-capture race leaving real Stripe dispute untracked (D1); High reconciliation initial lookback/watermark defect missing older events (D2); High missing PR CI wiring for Stripe fixture/smoke tests (D3); High config 500 stack traces + Authorization bearer header echo, unique/immutability route issues, empty-body disable 415 (D4); High Adaptive route/account settlement validation gap + USD route immutability blocking Adaptive reconfigure (D5); Medium registration/login 403 (D6); Low unpersisted `VerifiedLatePayment`/refund failure reason and unapplied gross-fee observation (D7–D9).
- **Left running/changed:** API PID `142819` Healthy on `https://localhost:7016`; ngrok tunnel `https://storable-handshake-cupping.ngrok-free.dev`; Stripe webhook endpoint enabled test-mode; Stripe provider account left `Degraded`; routes/settings restored; all QA test purchases/refunds/disputes/refund requests, synthetic events, ledger entries, reconciliation runs/findings, probe charges, and test Stripe objects left in place; no repo code/test/config/secret changes.
