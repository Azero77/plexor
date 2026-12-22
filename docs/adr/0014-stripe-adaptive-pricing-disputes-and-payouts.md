# Stripe Adaptive Pricing, disputes, and provider payouts stay behind the Infrastructure boundary

**Status:** accepted (2026-12-18)

## Context

Slice 4 integrates Stripe Checkout with Adaptive Pricing, ordinary and provider-originated refunds, formal chargeback disputes, and provider payouts while preserving a provider-neutral financial kernel (`Purchase`, `Refund`, `Dispute`, `ProviderTransaction`, and `LedgerPosting`) and strict Test/Live environment isolation. Several Stripe wire behaviors create subtle trade-offs: Stripe dashboard webhook endpoints can run on an account-default API snapshot that differs slightly from `Stripe.net`'s pinned version (`53.3.0`); Adaptive Pricing collects localized Student presentment amounts while settling in the route's integration currency; Stripe withdraws dispute principal plus chargeback fees while the `Dispute` row is still `Open`; and Stripe payouts move funds into an in-transit state (`payout.created`) before bank settlement completes (`payout.paid`).

## Decision

1. **SDK boundary & signature verification:** `Stripe.net` (`53.3.0`) is referenced solely inside `Payments.Infrastructure`. Webhook verification enforces Stripe's HMAC-SHA256 `Stripe-Signature` header, timestamp tolerance, and `livemode` parity against the configured `ProviderAccount.Environment`, while setting `throwOnApiVersionMismatch: false` and mapping fields defensively to provider-neutral Application contracts.
2. **Adaptive Pricing settlement truth:** `StripeCheckoutProvider` enables Adaptive Pricing on `Adaptive` routes and keeps `IntegrationCurrency = SettlementCurrency` (explicit allowlist `USD`, `EUR`, `GBP`). Capture normalization retrieves the expanded `BalanceTransaction` and `presentment_details`; Commission Share, Ledger entries, and analytics use `BalanceTransaction` settlement gross/fee, while `FxRate` is computed from major-unit `PresentmentAmount / SettlementAmount` (and `null` when currencies match). Confirmed paid `BalanceTransaction` gross/currency mismatches route to `UnappliedReceipt` with a Critical finding; transient null/API failures retry the webhook.
3. **Dispute fee & cash-vs-paperwork split:** An additive migration updates `guard_dispute_transition()` so `ProviderDisputeFee` may be stamped once while `Status = 'Open'` when `charge.dispute.funds_withdrawn` commits `DisputeLoss` (`Dr AcademyPayable + Dr PlatformRevenue + Dr ProviderFees / Cr ProviderAsset`). `Purchase.Status` transitions only when `Dispute.Status = Lost` and confirmed withdrawal exist; Q41 `RefundabilityPolicy` immediately counts `DisputeLoss` without `DisputeWon` regardless of `Open`/`Lost`.
4. **Provider payout boundary:** `ProviderPayout` (`Dr Bank / Cr ProviderAsset`) is booked only upon `payout.paid` (with `Bank` structural `LedgerAccount` provisioned idempotently per settlement currency). `payout.created` is ignored as in-transit, and `payout.failed` / `payout.canceled` emits a reconciliation finding without touching `Bank`.

## Consequences

- `Payments.Domain`, `Payments.Application`, and `Payments.Presentation` remain completely free of `Stripe.net` types, enforced by architecture tests.
- Out-of-order Stripe webhooks (`funds_withdrawn` before `created`, `closed` before `funds_withdrawn`, or `refund.created` racing local capacity) converge deterministically under the `Purchase` / `Dispute` row locks without losing external cash truth.
- Test-mode credentials (`sk_test_...`, `whsec_...`) stay strictly in local `dotnet user-secrets` / environment variables / AWS SSM and never enter source control or fixtures.
