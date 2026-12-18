# Checkout attempts are separate from Purchases, with non-persisted URLs and deterministic payment notes

**Status:** accepted (2026-11-29)

## Context

Combining checkout attempts and completed acquisitions into one mutable row conflates abandoned attempts with immutable revenue and creates races on retries or late payments. In addition, ShamCash invoices require an unpredictable, never-reused `payment_note` and return `409 IDEMPOTENCY_CONFLICT` if a retry with `Idempotency-Key = CheckoutSessionId` changes the note, while ShamCash `/transactions` callbacks omit both `order_id` and `invoice_id`.

## Decision

`CheckoutSession` (`Pending -> Completed | Expired`, permitting `Expired -> Completed` only for valid in-window late movements) is modeled separately from `Purchase`, which is born only upon exact confirmed payment; hosted checkout URLs are returned transiently and never persisted, and expired-at-provider pending sessions roll forward into a fresh session on retry. ShamCash `payment_note` values are derived deterministically via a versioned HMAC-SHA256 of `CheckoutSessionId` keyed by a dedicated note-HMAC secret independent of the API token, and `/transactions` correlation matches candidate ShamCash sessions in the payment occurrence window without adding a provider-specific note column to `CheckoutSessions`.

## Consequences

- Retrying invoice creation with `Idempotency-Key = CheckoutSessionId` never triggers `409 IDEMPOTENCY_CONFLICT`, even across API credential rotations.
- Correlating a `/transactions` notification that arrives before `/invoice` queries candidate ShamCash sessions near `occurredAt` and enriches from `GET /invoices/{id}` (or idempotent `POST /invoices` replay when `ExternalCheckoutId` is still null) outside any database transaction.
