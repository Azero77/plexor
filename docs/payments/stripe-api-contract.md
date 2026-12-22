# Stripe API Contract & Normalization Reference (Slice 4)

**Status:** Synchronized 2026-12-18 for Slice 4.
**SDK Pin:** `Stripe.net` `53.3.0` (targets Stripe API `2026-11-18.endive`+ in v53.x).
**Local CLI:** `stripe` CLI `1.55.10`, forwarding to `POST /payments/webhooks/stripe`.

---

## 1. Secrets & Environments

| Purpose | Secret Name Convention | Local Dev Storage | Production Storage |
|---|---|---|---|
| Stripe API Secret Key | `stripe/test/api-key` or `stripe/live/api-key` | `AlphaZero.API` `dotnet user-secrets` (`Payments:Secrets:...`) | AWS SSM Parameter Store (`WithDecryption = true`) |
| Stripe Webhook Signing Secret | `stripe/test/webhook-secret` or `stripe/live/webhook-secret` | `AlphaZero.API` `dotnet user-secrets` (`Payments:Secrets:...`) | AWS SSM Parameter Store (`WithDecryption = true`) |

- Secrets are resolved at runtime via `IPaymentSecretResolver`.
- `Stripe` `livemode` (`true` = `Live`, `false` = `Test`) is extracted during webhook signature verification and matched against `ProviderAccounts.Environment`.
- Never log, persist, or embed real keys or webhook secrets in fixtures, database rows, or error responses.

---

## 2. Hosted Checkout (`Checkout.SessionService.CreateAsync`)

- **Mode:** `"payment"` (one-time instant capture; `PaymentIntentData.CaptureMethod` default automatic).
- **Idempotency-Key:** `CheckoutSessionId.ToString("D")`.
- **`ClientReferenceId`:** `CheckoutSessionId.ToString("D")`.
- **Metadata:** `tenant_id`, `user_id`, `product_id`, `price_id`, `checkout_session_id`.
- **Inline `LineItems`:** `PriceData.Currency` = `LockedPrice.Currency.ToLowerInvariant()`, `UnitAmount` = minor units computed from `Money.Exponent`, `ProductData.Name` = `ProductTitle`, `Quantity = 1`.
- **Adaptive Pricing:** When `PresentmentMode == Adaptive`, set `AdaptivePricing = new SessionAdaptivePricingOptions { Enabled = true }`; when `Exact`, `Enabled = false`.
- **Return URLs:** Supplied by `StripeOptions` (`SuccessUrl` containing `{CHECKOUT_SESSION_ID}`, `CancelUrl`), validated at host startup as absolute HTTP(S) URIs.
- **Retry / Timeout:** If `ExistingExternalCheckoutId` is already stamped on the pending `CheckoutSession`, retrieve `SessionService.GetAsync(ExistingExternalCheckoutId)` instead of creating a new session; if expired at Stripe (`status == "expired"`), return `IsExpiredAtProvider = true` so the orchestrator expires and recreates cleanly.

---

## 3. Webhook Verification & Normalization (`POST /payments/webhooks/stripe`)

- Endpoint reads exact raw UTF-8 request body bytes and `Stripe-Signature` header, passing them to `ReceiveProviderWebhook("stripe", headers, rawBody)`.
- `StripeEventNormalizer.VerifyAsync` iterates active/degraded Stripe `ProviderAccount` records matching `livemode`, resolving each account's `WebhookSecretName` via `IPaymentSecretResolver` and calling `EventUtility.ConstructEvent(rawJson, sigHeader, secret, toleranceSeconds, throwOnApiVersionMismatch: false)`.
  - On signature failure, retry once with `bypassCache: true` in case the webhook secret recently rotated.
  - Missing header -> `Webhook.MissingSignature`; stale timestamp -> `Webhook.StaleSignature`; invalid signature -> `Webhook.InvalidSignature`.
- **Supported Event Types & Normalization:**
  1. `checkout.session.completed` / `checkout.session.async_payment_succeeded`:
     - If `payment_status == "unpaid"`, emit `Ignored` (wait for async payment completion or expiry).
     - Fetch `Checkout.Session` (if needed) and `PaymentIntent` with `expand: ["latest_charge.balance_transaction"]` outside any DB transaction.
     - If `BalanceTransaction` is missing/null or Stripe API fails transiently, return an error so the outbox/sweeper retries (`WebhookProcessingOutcome.Failed`).
     - Read settlement gross (`BalanceTransaction.Amount`), settlement currency (`BalanceTransaction.Currency.ToUpperInvariant()`), fee (`BalanceTransaction.Fee`), and `OccurredAt` (`BalanceTransaction.Created`).
     - Read Student presentment from `session.PresentmentDetails` (`PresentmentAmount`, `PresentmentCurrency`), falling back to `session.AmountTotal` / `session.Currency`.
     - Convert both minor-unit totals to major-unit `decimal` via currency ISO exponent; compute `FxRate = Round(presentmentMajor / settlementMajor, 8, AwayFromZero)` when `PresentmentCurrency != SettlementCurrency` (else `null`).
     - If `BalanceTransaction` currency or gross amount mismatches the locked `Price` / route, emit `NormalizedWebhookAction.UnappliedReceipt` (with `Severity = Critical`, `ExpireLinkedSession = true`). Otherwise emit `ExactCapture` (setting `VerifiedLatePayment = true` when the session was already expired or confirmed asynchronously).
  2. `checkout.session.expired` / `checkout.session.async_payment_failed`:
     - Emit `CheckoutExpired` for `CheckoutSessionId` (`client_reference_id` / metadata fallback `ExternalCheckoutId`), recording failure reason in audit when `async_payment_failed`.
  3. `refund.created` / `refund.updated` / `refund.failed` (and legacy `charge.refunded` / `charge.refund.updated` mapped to the same normalized refund fact):
     - Fetch expanded `BalanceTransaction` when status is `succeeded` to capture actual settlement amount, currency, and any returned fee (`Fee < 0 ? -Fee : 0`).
     - Emit normalized refund fact (`Pending`, `Succeeded`, or `Failed`), resolved by `metadata["refund_id"]` first and `(ProviderAccountId, ExternalRefundId)` second.
  4. `charge.dispute.created`:
     - Resolve `Purchase` via `payment_intent` / `charge`; emit `DisputeOpened` (`Status = Open`, zero Ledger write).
  5. `charge.dispute.funds_withdrawn`:
     - Fetch `Dispute` (if needed for `Reason`/`OpenedAt` on out-of-order delivery) and extract withdrawal `BalanceTransaction` (`Amount` negated to positive disputed principal, `Fee` as `ProviderDisputeFee`); emit `DisputeFundsWithdrawn` (upsert `Open` Dispute if out-of-order, stamp `ProviderDisputeFee`, record `ProviderTransaction(DisputeWithdrawal)` + `DisputeLoss`).
  6. `charge.dispute.funds_reinstated`:
     - Extract reinstatement `BalanceTransaction` (and any negative fee indicating a returned dispute fee); emit `DisputeFundsReinstated` (`ProviderTransaction(DisputeReinstatement)` + `DisputeWon`).
  7. `charge.dispute.closed`:
     - Map Stripe status (`won` / `warning_closed` -> `Won`; `lost` -> `Lost`; ignore other non-terminal if any) -> emit `DisputeClosed` (paperwork transition + conditional revocation on `Lost`, zero Ledger write).
  8. `payout.paid`:
     - Fetch payout's `balance_transaction` (or payout object fields); emit `ProviderPayoutPaid` (`ProviderTransaction(Payout)` + `ProviderPayout` posting `Dr Bank / Cr ProviderAsset`).
  9. `payout.failed` / `payout.canceled`:
     - Emit `ProviderPayoutAnomaly` (reconciliation Warning/Critical finding, zero Ledger write).
  10. Unsubscribed / non-actionable events (`payment_intent.succeeded`, `charge.succeeded`, `charge.dispute.updated`, `payout.created`, `payout.updated`):
      - Map cleanly to `NormalizedWebhookAction.Ignored` so the sweeper never loops on them.

---

## 4. Refunds (`RefundService.CreateAsync`)

- **Idempotency-Key:** `RefundId.ToString("D")`.
- **Metadata:** `refund_id`, `purchase_id`, `tenant_id`.
- **Amount:** Minor units in `Purchase.SettlementCurrency` (converted via `Money.Exponent`).
- **Reason mapping:** `RequestedByCustomer` -> `"requested_by_customer"`, `Duplicate` -> `"duplicate"`, `Fraudulent` -> `"fraudulent"`, `Other` -> omit/`null`.
- **Ambiguous timeout / 5xx / rate limit:** Leave local `Refund` in `Pending`; retry via `IssueRefund(RefundId)` using the same `RefundId` idempotency key or wait for `refund.created`/`refund.updated`.
- **Definitive Stripe rejection (`StripeException` 4xx such as `charge_already_refunded`, `charge_disputed`, `invalid_request_error`):** Transition `Refund` to `Failed`, releasing Q41 capacity.
